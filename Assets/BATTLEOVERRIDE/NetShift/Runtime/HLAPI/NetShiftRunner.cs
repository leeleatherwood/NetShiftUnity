// [NetShift HLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.HLAPI
{
    /// <summary>
    /// The primary High-Level API (HLAPI) bootstrapper for NetShift.
    /// This component completely hides the underlying complexity of initializing the low-level 
    /// NetShiftServer and NetShiftClient MonoBehaviours, providing a clean, developer-friendly 
    /// interface in the Unity Inspector. 
    /// 
    /// It automatically locates a NetShiftTransport on the same GameObject and configures 
    /// the low-level system based on a curated set of common parameters.
    /// </summary>
    public class NetShiftRunner : MonoBehaviour, INetShiftCoroutineHost
    {
        [Header("Basic Settings")]
        
        /// <summary>
        /// The absolute maximum number of simultaneous clients the server will allow to connect.
        /// Once this limit is reached, new incoming connection requests are rejected.
        /// </summary>
        [Tooltip("Maximum players allowed on the server.")]
        public int MaxConnections = 64;
        
        /// <summary>
        /// The frequency (in Hertz) at which the server builds and broadcasts the world state to all connected clients.
        /// This must divide evenly into the Unity FixedUpdate rate (e.g., if FixedUpdate is 60Hz, SnapshotRate can be 20Hz or 30Hz).
        /// </summary>
        [Tooltip("How many times per second the server broadcasts state to clients.")]
        public int SnapshotRate = 20;

        [Header("Spatial Partitioning")]
        
        /// <summary>
        /// Defines the underlying data structure used for Area of Interest (AOI) spatial hashing.
        /// Octree3D is recommended for full 3D games, while QuadTree2D is highly optimized for top-down or 2D games.
        /// </summary>
        [Tooltip("The spatial hashing structure used for Area of Interest calculations.")]
        public AoiDimensionMode DimensionMode = AoiDimensionMode.Octree3D;
        
        /// <summary>
        /// The world-space center point of the spatial partitioning grid. 
        /// Combined with WorldBoundsSize, this defines the absolute bounding volume for the server's root Octree node.
        /// </summary>
        [Tooltip("The center point of the server's spatial grid in world space.")]
        public Vector3 WorldBoundsCenter = Vector3.zero;
        
        /// <summary>
        /// The total dimensions of the spatial partitioning grid. 
        /// Ensures the spatial hashing structures pre-allocate correctly. Most games require a wide horizontal area, hence a default of 20,000 x 2,000 x 20,000.
        /// </summary>
        [Tooltip("The total size of the server's spatial grid. Ensure your playable area fits inside this.")]
        public Vector3 WorldBoundsSize = new Vector3(20000f, 2000f, 20000f);

        /// <summary>
        /// The default close-range tracking distance for spatial hashing queries (higher frequency updates).
        /// </summary>
        [Tooltip("Default close-range distance in meters.")]
        public float DefaultAoiCloseRange = 1000f;

        /// <summary>
        /// The default far-range tracking distance for spatial hashing queries (lower frequency updates).
        /// </summary>
        [Tooltip("Default far-range distance in meters.")]
        public float DefaultAoiFarRange = 2000f;

        [Header("Buffer Tuning")]
        
        /// <summary>
        /// The size of the sliding window buffer on the Server for receiving client inputs. 
        /// A slightly larger buffer handles varied network ping gracefully, at the cost of slight input delay.
        /// </summary>
        [Tooltip("Size of the sliding window used to process incoming client inputs on the server.")]
        public int ServerInputBufferTicks = 3;

        /// <summary>
        /// The number of historical, redundant inputs bundled into every outgoing client input packet. 
        /// This ensures zero dropped inputs during sudden packet loss events without requiring expensive retransmissions.
        /// </summary>
        [Tooltip("How many previous inputs are bundled into the current input packet.")]
        public int RedundantInputCount = 3;

        [Header("Physics Settings")]
        
        /// <summary>
        /// If true, the server and the client's prediction replay each run in their own isolated
        /// physics scene, and networked entities are moved into it as they spawn. Required for
        /// Rigidbody-driven prediction, which needs a scene that is actually stepped per replayed
        /// tick.
        ///
        /// If false (the default), everything shares the default Unity physics scene. That is
        /// correct and cheaper for immediate-mode movement, because CharacterController.Move
        /// sweeps the default scene itself and needs no separate simulation step.
        /// </summary>
        [Tooltip("Run the server and client prediction replay in isolated physics scenes. Required for Rigidbody-based prediction; leave off for CharacterController movement.")]
        public bool UseIsolatedPhysicsScene = false;

        [Header("Network Settings")]
        
        /// <summary>
        /// Reference to the underlying transport layer (e.g., RustNativeTransport or MemoryTransport).
        /// Automatically retrieved via GetComponent during Awake.
        /// </summary>
        [SerializeField, HideInInspector]
        private NetShiftTransport _transport;

        // References to the dynamically added core NetShift MonoBehaviours.
        private NetShiftServer _server;
        private NetShiftClient _client;

        /// <summary>
        /// A delegate filter function that allows the developer to easily restrict Area of Interest (AOI) visibility
        /// for any specific observer player. Return false to filter out the target entity.
        /// </summary>
        public System.Func<ulong, INetShiftEntity, bool> AoiFilter { get; set; }

        /// <summary>
        /// Gets the active Server instance running on this node. Returns null if the server is not started.
        /// </summary>
        public static NetShiftRunner Instance { get; private set; }

        /// <summary>
        /// <see cref="INetShiftCoroutineHost"/>. Lets LLAPI types that need to spread work across
        /// frames run it on this runner's lifetime. The prefab registry used to reach for
        /// <see cref="Instance"/> directly to do this, which meant the low layer could not warm a
        /// pool without the facade in the scene.
        /// </summary>
        public void StartRoutine(System.Collections.IEnumerator routine)
        {
            if (routine == null) return;
            StartCoroutine(routine);
        }

        [Header("Player Management")]
        [Tooltip("The Player prefab to automatically spawn when a client authenticates.")]
        public GameObject PlayerPrefab;

        public event System.Action<ulong, NetShiftEntity> OnPlayerSpawned;

        /// <summary>
        /// Gets or sets the local player's controlled NetShiftEntity on the client. 
        /// Set this to dynamically route input to a specific possessed character.
        /// </summary>
        public NetShiftEntity ControlledEntity { get; set; }
        /// <summary>
        /// Gets all NetShiftEntities currently controlled by the local client.
        /// WARNING: This property allocates a new list every time it is called. Avoid calling it in hot paths
        /// (e.g. Update, FixedUpdate). For zero-allocation scenarios, use GetControlledEntities(List<NetShiftEntity>).
        /// </summary>
        [System.Obsolete("Allocates a List on every call and will break the zero-GC guarantee if used on a per-tick path. Use GetControlledEntities(List<NetShiftEntity>) instead.")]
        public System.Collections.Generic.IEnumerable<NetShiftEntity> ControlledEntities
        {
            get
            {
                var list = new System.Collections.Generic.List<NetShiftEntity>();
                GetControlledEntities(list);
                return list;
            }
        }
        /// <summary>
        /// Populates the provided list with all NetShiftEntities currently controlled by the local client.
        /// This is a zero-allocation operation if the list has sufficient capacity.
        /// </summary>
        public void GetControlledEntities(System.Collections.Generic.List<NetShiftEntity> results)
        {
            if (results == null) return;
            results.Clear();

            if (_client != null && _client.IsRunning && _client.NetShiftEntities != null)
            {
                foreach (var entity in _client.NetShiftEntities.All)
                {
                    var nsEntity = entity as NetShiftEntity;
                    if (nsEntity != null && nsEntity.IsController)
                    {
                        results.Add(nsEntity);
                    }
                }
            }
        }

        /// <summary>
        /// Fires on the client to poll inputs. Use builder.AddInput(entityId, input) to batch input data.
        /// </summary>
        public event System.Action<NetShiftInputBuilder> OnProvideInput;

        /// <summary>
        /// The current network tick of the client.
        /// </summary>
        public uint CurrentTick => _client != null ? _client.Tick.CurrentTick : 0;

        /// <summary>
        /// Seconds per simulation tick — the sibling of <see cref="CurrentTick"/>, and the value
        /// gameplay code needs to convert per-tick quantities (velocities, cooldowns, projectile
        /// steps) into per-second ones, or to work out how far through the current tick a render
        /// frame is.
        ///
        /// Falls back to Time.fixedDeltaTime when no peer is live, so it is safe to read before
        /// connecting and in edit mode rather than silently returning 0 and producing a division by
        /// zero at the call site.
        /// </summary>
        public float TickDeltaTime
        {
            get
            {
                var tick = _client != null ? _client.Tick : (_server != null ? _server.Tick : null);
                return tick != null ? tick.TickDeltaTime : UnityEngine.Time.fixedDeltaTime;
            }
        }

        // High-Level Developer Callbacks
        public event System.Action OnServerStarted;
        public event System.Action OnServerStopped;
        
        /// <summary>
        /// Fires on the server when a client connects and is authenticated/ready.
        /// Passes the client's ConnectionId.
        /// </summary>
        public event System.Action<uint> OnClientConnected;
        
        /// <summary>
        /// Fires on the server when a client disconnects.
        /// Passes the client's ConnectionId.
        /// </summary>
        public event System.Action<uint> OnClientDisconnected;

        /// <summary>
        /// Fires on the client when successfully connected to the server.
        /// </summary>
        public event System.Action OnClientConnectedToServer;

        /// <summary>
        /// Fires on the client when disconnected from the server.
        /// Passes the disconnect reason.
        /// </summary>
        public event System.Action<string> OnClientDisconnectedFromServer;

        /// <summary>
        /// Returns true if this runner is simultaneously running both a server and a client locally.
        /// </summary>
        public bool IsHost => (_server != null && _server.IsRunning) && (_client != null && _client.IsRunning);

        /// <summary>
        /// Returns true if this runner is currently running a server.
        /// </summary>
        public bool IsServer => _server != null && _server.IsRunning;

        /// <summary>
        /// Returns true if this runner is currently running a client.
        /// </summary>
        public bool IsClient => _client != null && _client.IsRunning;

        public NetShiftServer Server => _server;
        
        /// <summary>
        /// Gets the active Client instance running on this node. Returns null if the client is not connected.
        /// </summary>
        public NetShiftClient Client => _client;

        /// <summary>
        /// Unity lifecycle method. Validates the existence of a required NetShiftTransport component.
        /// </summary>
        private void Awake()
        {
            Instance = this;
            _transport = GetComponent<NetShiftTransport>();
            if (_transport == null)
            {
                LogShift.LogError("[NetShiftRunner] No NetShiftTransport found on this GameObject. Please attach a transport (e.g. MemoryTransport or RustNativeTransport). Networking will fail.");
            }

            // Sync the static quantization bounds in LLAPI to this runner's WorldBoundsSize.
            UnityEngine.Vector3 halfSize = WorldBoundsSize / 2f;
            NetShiftCompressionUtils.WorldMinX.Data = WorldBoundsCenter.x - halfSize.x;
            NetShiftCompressionUtils.WorldMaxX.Data = WorldBoundsCenter.x + halfSize.x;
            NetShiftCompressionUtils.WorldMinY.Data = WorldBoundsCenter.y - halfSize.y;
            NetShiftCompressionUtils.WorldMaxY.Data = WorldBoundsCenter.y + halfSize.y;
            NetShiftCompressionUtils.WorldMinZ.Data = WorldBoundsCenter.z - halfSize.z;
            NetShiftCompressionUtils.WorldMaxZ.Data = WorldBoundsCenter.z + halfSize.z;
        }

        /// <summary>
        /// Boots up the NetShift Server locally. 
        /// This translates the exposed HLAPI inspector fields into the highly-technical NetShiftServerConfig 
        /// struct before injecting it into the low-level server instance.
        /// </summary>
        public void StartServer()
        {
            if (_server != null && _server.IsRunning)
            {
                LogShift.LogWarning("[NetShiftRunner] Server is already running. Ignoring StartServer request.");
                return;
            }

            // Calculate the absolute AABB bounds required by the Octree/QuadTree logic.
            Vector3 minBounds = this.WorldBoundsCenter - (this.WorldBoundsSize / 2f);
            Vector3 maxBounds = this.WorldBoundsCenter + (this.WorldBoundsSize / 2f);

            // Construct the low-level configuration object with our curated overrides.
            var serverConfig = new NetShiftServerConfig 
            { 
                MaxConnections = this.MaxConnections,
                SnapshotRate = this.SnapshotRate,
                DimensionMode = this.DimensionMode,
                WorldBoundsMin = minBounds,
                WorldBoundsMax = maxBounds,
                ServerInputBufferTicks = this.ServerInputBufferTicks,
                UseIsolatedPhysicsScene = this.UseIsolatedPhysicsScene,
                DefaultAoiCloseRange = this.DefaultAoiCloseRange,
                DefaultAoiFarRange = this.DefaultAoiFarRange
            };

            // Dynamically add the core NetShiftServer MonoBehaviour to prevent the developer from needing to manually manage it.
            _server = gameObject.AddComponent<NetShiftServer>();
            // Passing `this` as the coroutine host keeps pool prewarm/decay on the runner's own
            // lifetime, which is what it used to reach for the singleton to do. LLAPI falls back to
            // its own shared host when nobody supplies one.
            _server.Prefabs = new NetShiftPrefabRegistry(this);

            // Netcode allocates its connection slots at startup, so MaxConnections has to reach the
            // native transport before StartServer. Without this it stayed at its hardcoded 64 and
            // a server configured for more silently refused everyone past the 65th, below the
            // level any C# log would report.
            if (_transport is RustNativeTransport rustServerTransport)
            {
                rustServerTransport.MaxClients = (uint)Mathf.Max(1, this.MaxConnections);
            }

            ITransport serverTransport = _transport;
            var sim = GetComponent<BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics.NetworkConditionSimulator>();
            if (sim != null && sim.IsEnabled)
            {
                serverTransport = sim.WrapTransport(serverTransport);
            }

            _server.Initialize(serverTransport, serverConfig);
            _server.OnClientReady += (conn) => OnClientConnected?.Invoke(conn.ConnectionId);
            _server.OnClientLeft += (conn) => OnClientDisconnected?.Invoke(conn.ConnectionId);
            
            // Register high-level AOI filter bridge
            _server.AoiLogicFilter = new RunnerAoiLogicFilter(this);

            _server.StartServer();

            _server.Players.OnPlayerAuthenticated += HandlePlayerAuthenticated;
            
            OnServerStarted?.Invoke();
            LogShift.Log($"[NetShiftRunner] Server started.");
        }

        /// <summary>
        /// Boots up the NetShift Client and initiates a connection to the configured remote address.
        /// Translates the HLAPI buffer settings into the NetShiftClientConfig struct.
        /// </summary>
        public void StartClient()
        {
            if (_client != null && _client.IsRunning)
            {
                LogShift.LogWarning("[NetShiftRunner] Client is already connected or running. Ignoring StartClient request.");
                return;
            }

            // Construct the low-level configuration object with our curated overrides.
            var clientConfig = new NetShiftClientConfig
            {
                RedundantInputCount = this.RedundantInputCount,
                UseIsolatedPhysicsScene = this.UseIsolatedPhysicsScene
            };

            // In Host Mode, the Client needs its own dedicated Transport component!
            ITransport clientTransport = _transport;
            if (_server != null && _server.IsRunning)
            {
                if (_transport is MonoBehaviour monoTransport)
                {
                    var newTransportGo = new GameObject(monoTransport.GetType().Name + "_Client");
                    newTransportGo.transform.SetParent(this.transform);
                    clientTransport = newTransportGo.AddComponent(monoTransport.GetType()) as ITransport;
                    
                    // Copy core network settings
                    if (clientTransport is RustNativeTransport newRust && monoTransport is RustNativeTransport oldRust)
                    {
                        newRust.Address = "127.0.0.1";
                        newRust.Port = oldRust.Port;
                        newRust.ProtocolId = oldRust.ProtocolId;

                        // Self-issue a ConnectToken for the local client - see
                        // StartHost's doc comment for why this is only safe in Host
                        // mode. Returns null (leaving ConnectToken unset, so
                        // ConnectClient will refuse with its normal error) if the
                        // server transport was never given a real private key - e.g.
                        // StartClient() called on its own, outside Host mode.
                        byte[] token = GenerateLocalConnectToken(oldRust, clientId: 1);
                        if (token != null)
                        {
                            newRust.ConnectToken = token;
                        }
                    }
                }
            }

            // Dynamically add the core NetShiftClient MonoBehaviour.
            _client = gameObject.AddComponent<NetShiftClient>();
            _client.Prefabs = new NetShiftPrefabRegistry(this);

            var sim = GetComponent<BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics.NetworkConditionSimulator>();
            if (sim != null && sim.IsEnabled)
            {
                clientTransport = sim.WrapTransport(clientTransport);
            }

            _client.Initialize(clientTransport, clientConfig);
            _client.OnConnectedToServer += () => {
                _client.Authenticate(_client.ServerConnectionId, null);
                OnClientConnectedToServer?.Invoke();
            };
            _client.OnDisconnected += (reason) => OnClientDisconnectedFromServer?.Invoke(reason);
            _client.OnProvideInput += (builder) => OnProvideInput?.Invoke(builder);
            _client.ConnectToServer();
            
            LogShift.Log($"[NetShiftRunner] Client connecting.");
        }

        /// <summary>
        /// Convenience method to start both the Server and the Client locally.
        /// Useful for local testing, provided the attached Transport layer supports multiplexing (like MemoryTransport).
        /// </summary>
        public void StartHost()
        {
            // RustNativeTransport correctly refuses to start at all if NetcodePrivateKey
            // isn't a real 32-byte key, rather than silently falling back to an
            // unauthenticated connection. Host mode runs the server and its own client in
            // the same trusted process, so it's safe to self-issue a key (and, below, a
            // matching ConnectToken) here - a real dedicated-server deployment
            // (StartServer/StartClient called independently, not through StartHost) must
            // never do this: the key has to come from the game's own secure
            // configuration and tokens from a real login/matchmaker service, or every
            // token minted against a previous run's key becomes worthless.
            if (_transport is RustNativeTransport rustTransport &&
                (rustTransport.NetcodePrivateKey == null || rustTransport.NetcodePrivateKey.Length != 32))
            {
                rustTransport.NetcodePrivateKey = GenerateRandomKey(32);
            }

            StartServer();
            StartClient();
        }

        private static byte[] GenerateRandomKey(int length)
        {
            byte[] key = new byte[length];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                rng.GetBytes(key);
            }
            return key;
        }

        /// <summary>
        /// Mints a ConnectToken locally for the Host-mode client, using the key StartHost
        /// just generated for the local server. Only safe because this single process
        /// holds both ends of the handshake - see StartHost's doc comment.
        /// </summary>
        private static unsafe byte[] GenerateLocalConnectToken(RustNativeTransport serverTransport, ulong clientId)
        {
            if (!NetShiftCoreNative.IsBound) return null;
            if (serverTransport.NetcodePrivateKey == null || serverTransport.NetcodePrivateKey.Length != 32) return null;

            byte[] addrBytes = System.Text.Encoding.UTF8.GetBytes($"127.0.0.1:{serverTransport.Port}");
            byte[] outBuf = new byte[2048];
            fixed (byte* keyPtr = serverTransport.NetcodePrivateKey)
            fixed (byte* addrPtr = addrBytes)
            fixed (byte* outPtr = outBuf)
            {
                int outLen;
                int result = NetShiftCoreNative.netshift_generate_connect_token(
                    keyPtr, serverTransport.ProtocolId, clientId, 300,
                    addrPtr, addrBytes.Length,
                    outPtr, outBuf.Length, &outLen);
                if (result != 1) return null;
                var token = new byte[outLen];
                System.Array.Copy(outBuf, token, outLen);
                return token;
            }
        }

        /// <summary>
        /// Gracefully tears down any active network sessions, disconnects peers, and completely removes
        /// the underlying NetShiftServer and NetShiftClient components from this GameObject to free memory.
        /// </summary>
        public void Shutdown()
        {
            if (_client != null)
            {
                _client.Shutdown();
                Destroy(_client);
                _client = null;
            }
            if (_server != null)
            {
                _server.Players.OnPlayerAuthenticated -= HandlePlayerAuthenticated;
                bool wasRunning = _server.IsRunning;
                _server.Shutdown();
                Destroy(_server);
                _server = null;
                if (wasRunning)
                {
                    OnServerStopped?.Invoke();
                }
            }
            LogShift.Log("[NetShiftRunner] Shutdown complete. Core components destroyed.");
        }

        /// <summary>
        /// Unity lifecycle method. Ensures we don't leave orphaned sockets open if the GameObject is destroyed.
        /// </summary>
        private void OnDestroy()
        {
            Shutdown();
            if (Instance == this) Instance = null;
        }

        private void HandlePlayerAuthenticated(uint connectionId, BATTLEOVERRIDE.NetShift.LLAPI.Messages.System.AuthMessage authMsg)
        {
            if (PlayerPrefab == null) return;
            var controller = NetShiftEntity.Instantiate(PlayerPrefab, Vector3.zero, Quaternion.identity, 0, authMsg.PlayerId);
            if (controller != null)
            {
                // Host mode runs both peers in one process, so the server's instance of the local
                // player would render and sound on top of the client's. Culling it is a facade
                // concern - "am I a host" is something this runner knows and LLAPI does not - which
                // is why it happens here rather than inside NetShiftEntity.ServerInitialize.
                if (IsHost && _client != null && authMsg.PlayerId == _client.ClientConfig.PlayerId)
                {
                    controller.gameObject.AddComponent<NetShiftHostVisualCuller>();
                }

                OnPlayerSpawned?.Invoke(authMsg.PlayerId, controller);
            }
        }

        /// <summary>
        /// Sets the Area of Interest (AOI) tracking ranges for a specific player connection.
        /// </summary>
        /// <param name="playerId">The network Platform ID of the player.</param>
        /// <param name="closeRange">Close range in meters (for higher frequency updates).</param>
        /// <param name="farRange">Far range in meters (for lower frequency updates).</param>
        public void SetPlayerAoiRange(ulong playerId, float closeRange, float farRange)
        {
            if (_server != null)
            {
                if (_server.Players.TryGetPlayerByPlayerId(playerId, out var player))
                {
                    var conn = _server.Connections.GetByConnectionId(player.ConnectionId);
                    if (conn != null)
                    {
                        conn.AoiCloseRange = closeRange;
                        conn.AoiFarRange = farRange;
                    }
                }
                else
                {
                    LogShift.LogWarning($"[NetShiftRunner] Cannot set AOI range: Player {playerId} connection not found.");
                }
            }
        }

        private class RunnerAoiLogicFilter : IAoiLogicFilter
        {
            private readonly NetShiftRunner _runner;
            public RunnerAoiLogicFilter(NetShiftRunner runner) => _runner = runner;

            public Unity.Jobs.JobHandle ScheduleAoiFilterJob(
                uint tick, 
                int peerCount, 
                int maxEntitiesPerPeer, 
                Unity.Collections.NativeArray<uint> peerVisibleEntities, 
                Unity.Collections.NativeArray<int> peerVisibleCounts, 
                Unity.Jobs.JobHandle dependency)
            {
                dependency.Complete();
                if (_runner.AoiFilter == null) return dependency;

                var connections = _runner._server.Connections.All as System.Collections.Generic.List<BATTLEOVERRIDE.NetShift.LLAPI.Connection.PeerConnection>;
                if (connections == null) return dependency;

                for (int p = 0; p < peerCount; p++)
                {
                    if (p >= connections.Count) continue;
                    var peer = connections[p];
                    ulong playerId = peer.PlayerId;

                    int count = peerVisibleCounts[p];
                    int offset = p * maxEntitiesPerPeer;

                    for (int i = 0; i < count; i++)
                    {
                        // Decode through LLAPI rather than re-deriving the encoding here. This loop
                        // used to read the raw word as an id and test uint.MaxValue for the empty
                        // slot, which is wrong twice: bit 31 is the far-range LOD flag, so every
                        // LOD-flagged entry failed the registry lookup and the game's filter was
                        // never consulted for it, and the empty slot is 0x7FFFFFFF, not uint.MaxValue.
                        if (!AoiVisibility.TryGetEntityId(peerVisibleEntities[offset + i], out uint entityId, out _))
                            continue;

                        if (_runner._server.NetShiftEntities.TryGet(entityId, out var entity))
                        {
                            if (!_runner.AoiFilter(playerId, entity))
                            {
                                peerVisibleEntities[offset + i] = 0; // Filter out!
                            }
                        }
                    }
                }

                return dependency;
            }
        }
    }
}
