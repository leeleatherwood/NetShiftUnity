// [NetShift LLAPI]
using BATTLEOVERRIDE;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Entities
{

    public sealed class NetShiftEntity : MonoBehaviour, INetShiftEntity
    {
        [HideInInspector]
        [SerializeField]
        private string netShiftEntityType = "";

        /// <summary>
        /// This prefab's index in the GUID-sorted manifest, stamped by the editor scan. See
        /// <see cref="Core.NetShiftPrefabManifest"/>. 0 means "not a registered network prefab" and
        /// is what any NetShiftEntity created at runtime, rather than instantiated from a scanned
        /// prefab, carries - which is why real indices start at 1.
        /// </summary>
        [HideInInspector]
        [SerializeField]
        private uint prefabId;

        [Header("Object Pooling Configuration")]
        [Tooltip("The number of instances to pre-warm in the pool during client/server initialization to prevent runtime spikes.")]
        [SerializeField]
        private int prewarmCount = 0;

        [Tooltip("When true, if the pool is exhausted and the max capacity (10x pre-warm) is reached, the oldest active instance in the world will be forcefully evicted and recycled.")]
        [SerializeField]
        private bool evictOldestWhenFull = true;

        public int PrewarmCount => prewarmCount;
        public bool EvictOldestWhenFull => evictOldestWhenFull;

        public uint NetShiftEntityId { get; set; }

        public string NetShiftEntityType
        {
            get => netShiftEntityType;
            set => netShiftEntityType = value;
        }

        public uint PrefabId
        {
            get => prefabId;
            set => prefabId = value;
        }

        /// <summary>
        /// The persistent ID (ulong) of the Player that has Input Authority over this entity.
        /// This determines who is allowed to send input commands to steer it.
        /// </summary>
        public ulong ControllerId { get; set; }

        public bool IsSpawned { get; set; }

        public bool HasController => ControllerId != 0;

        public byte[] SpawnData { get; set; }

        public object UserData { get; set; }

        /// <summary>
        /// The durable ID (ulong) of the Server or Shard that has State Authority.
        /// 0 = Main Server. Non-zero = specific Shard.
        /// </summary>
        public ulong OwnerId { get; set; }

        /// <summary>
        /// The replication domain this entity belongs to. Entities are only visible
        /// to peers observing this domain. Default is 0 (global domain).
        /// </summary>
        public uint DomainId { get; set; }

        /// <summary>
        /// Cached prediction component. Lazily resolved on first access via GetComponent
        /// to handle cases where the prediction MonoBehaviour is added after initialization.
        /// Once resolved, subsequent accesses are a simple field read with zero overhead.
        /// </summary>
        private INetShiftEntityPrediction _entityPrediction;
        private bool _predictionResolved;
        public INetShiftEntityPrediction EntityPrediction
        {
            get
            {
                if (!_predictionResolved)
                {
                    _entityPrediction = GetComponent<INetShiftEntityPrediction>();
                    _predictionResolved = true;
                }
                return _entityPrediction;
            }
        }

        public NetShiftPeer Peer { get; set; }

        public bool IsOwner
        {
            get
            {
                if (Peer is NetShiftServer && OwnerId == 0)
                {
                    return true;
                }
                if (Peer is NetShiftClient client && OwnerId != 0)
                {
                    return OwnerId == client.ClientConfig.PlayerId;
                }
                return false;
            }
        }

        public bool IsServerMainOwner => Peer is NetShiftServer;

        public bool IsShardOwner
        {
            get
            {
                if (Peer is NetShiftShard shard && OwnerId != 0)
                {
                    return OwnerId == shard.ClientConfig.PlayerId;
                }
                return false;
            }
        }

        private bool? _isControllerOverride = null;

        public bool IsController
        {
            get
            {
                if (_isControllerOverride.HasValue) return _isControllerOverride.Value;

                if (ControllerId == 0) return false;
                
                if (Peer is NetShiftClient client)
                {
                    return ControllerId == client.ClientConfig.PlayerId;
                }
                return false;
            }
            set => _isControllerOverride = value;
        }

        public bool IsOwnerOrController => IsOwner || IsController;

        public event System.Action OnControlGained;

        public event System.Action OnControlLost;

        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public void ServerInitialize(NetShiftServer server, ulong controllerId = 0)
        {
            Peer = server;
            NetShiftEntityId = server.NetShiftEntities.AllocateId();
            this.ControllerId = controllerId;
            server.NetShiftEntities.Register(this);
            // Also runs on pool reuse, which is the point: a recycled entity would otherwise stay
            // in whatever scene it was last in.
            server.MoveIntoSimulationScene(gameObject);
            IsSpawned = true;
            UpdateController(controllerId);
            EvaluateControlState();

            // Host-mode visual culling used to be attached here by reaching into
            // NetShiftRunner.Instance. That is a facade concern - it only applies when one process
            // runs both peers, which is a thing the HLAPI runner knows about and LLAPI does not -
            // so it now happens in NetShiftRunner's own spawn callback instead.
        }

        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public void ClientInitialize(NetShiftPeer peer, uint entityId, ulong controllerId)
        {
            Peer = peer;
            NetShiftEntityId = entityId;
            this.ControllerId = 0;
            peer.NetShiftEntities.Register(this);
            // Also runs on pool reuse, which is the point: a recycled entity would otherwise stay
            // in whatever scene it was last in.
            peer.MoveIntoSimulationScene(gameObject);
            IsSpawned = true;
            UpdateController(controllerId);
            EvaluateControlState();
        }

        public void AssignControl(ulong controllerId)
        {
            if (!IsServerMainOwner)
            {
                LogShift.LogError("[NetShift] Only the Main Server can AssignControl.");
                return;
            }

            if (this.ControllerId != controllerId)
            {
                this.ControllerId = controllerId;
                if (Peer is NetShiftServer server)
                {
                    server.BroadcastControllerChange(this);
                }
            }
            EvaluateControlState();
        }

        public void UpdateController(ulong controllerId)
        {
            if (this.ControllerId != controllerId)
            {
                this.ControllerId = controllerId;
                if (Peer is NetShiftServer server)
                {
                    server.BroadcastControllerChange(this);
                }
            }
        }

        public void RevokeControl()
        {
            AssignControl(0);
        }

        private bool _lastControlState = false;

        public void InternalSetController(ulong newControllerId)
        {
            ControllerId = newControllerId;
            EvaluateControlState();
        }

        public void EvaluateControlState()
        {
            bool isControllerNow = IsController;

            if (!_lastControlState && isControllerNow)
            {
                _lastControlState = true;
                OnControlGained?.Invoke();
            }
            else if (_lastControlState && !isControllerNow)
            {
                _lastControlState = false;
                OnControlLost?.Invoke();
            }
        }

        /// <summary>
        /// HLAPI static spawner. Instantiates (or pulls from pool) a network entity from a Prefab reference.
        /// </summary>
        public static NetShiftEntity Instantiate(GameObject prefab, Vector3 position, Quaternion rotation, ulong ownerId = 0, ulong controllerId = 0)
        {
            if (NetShiftPrefabRegistry.TryGetPrefabId(prefab, out uint prefabId))
            {
                return Instantiate(prefabId, position, rotation, ownerId, controllerId);
            }
            LogShift.LogError($"[NetShift] Cannot Instantiate GameObject '{prefab?.name}'. It is not registered in the NetShiftPrefabDatabase.");
            return null;
        }

        /// <summary>
        /// HLAPI static spawner. Instantiates (or pulls from pool) a network entity from a string name.
        /// </summary>
        public static NetShiftEntity Instantiate(string prefabName, Vector3 position, Quaternion rotation, ulong ownerId = 0, ulong controllerId = 0)
        {
            if (NetShiftPrefabRegistry.TryGetPrefabId(prefabName, out uint prefabId))
            {
                return Instantiate(prefabId, position, rotation, ownerId, controllerId);
            }
            LogShift.LogError($"[NetShift] Cannot Instantiate string name '{prefabName}'. It is not registered in the NetShiftPrefabDatabase.");
            return null;
        }

        /// <summary>
        /// HLAPI static spawner. Instantiates (or pulls from pool) a network entity and immediately registers it to the server.
        /// </summary>
        public static NetShiftEntity Instantiate(uint prefabId, Vector3 position, Quaternion rotation, ulong ownerId = 0, ulong controllerId = 0)
        {
            if (NetShiftServer.Instance == null || !NetShiftServer.Instance.IsRunning)
            {
                LogShift.LogError("[NetShift] Cannot Instantiate network entity when server is not running.");
                return null;
            }

            var pooled = NetShiftServer.Instance.Prefabs.GetPooled(prefabId);
            if (pooled == null)
            {
                LogShift.LogError($"[NetShift] Failed to instantiate prefab ID 0x{prefabId:X8}");
                return null;
            }

            var entity = (NetShiftEntity)pooled;
            entity.transform.position = position;
            entity.transform.rotation = rotation;
            entity.OwnerId = ownerId;
            entity.ControllerId = controllerId;

            // 1. Automatically register the entity with the Server state replicator
            entity.ServerInitialize(NetShiftServer.Instance, controllerId);

            // 2. Automatically locate the network connection for this player
            var connection = NetShiftServer.Instance.Connections.GetByConnectionId((uint)controllerId);
            if (connection == null)
            {
                // Fallback: search by PlayerId (if controllerId represents a steam/account ID instead of transport ID)
                foreach (var conn in NetShiftServer.Instance.Connections.Authenticated)
                {
                    if (conn.PlayerId == controllerId)
                    {
                        connection = conn;
                        break;
                    }
                }
            }

            // 3. Automatically set up the player's Area of Interest (AOI) ranges and assign observer status
            if (connection != null)
            {
                var serverConfig = NetShiftServer.Instance.ServerConfig;
                if (connection.AoiCloseRange == 0) connection.AoiCloseRange = serverConfig.DefaultAoiCloseRange;
                if (connection.AoiFarRange == 0) connection.AoiFarRange = serverConfig.DefaultAoiFarRange;
                
                if (!connection.ObserverEntityIds.Contains(entity.NetShiftEntityId))
                {
                    connection.ObserverEntityIds.Add(entity.NetShiftEntityId);
                }
            }

            // 4. Force capture of the initial state at the current server tick
            var prediction = entity.GetComponent<INetShiftEntityPrediction>();
            if (prediction != null)
            {
                prediction.ServerCaptureState(NetShiftServer.Instance.Tick.CurrentTick);
            }

            return entity;
        }

        private bool _isDespawnedViaHLAPI = false;

        /// <summary>
        /// Instantly deactivates the entity and returns it to the client's Zero-GC pool.
        /// Called automatically by StateReplicator when an UpdateType == 2 (Despawn) header is received.
        /// </summary>
        public void ClientDespawn()
        {
            // Both of the corrections below are the ones OnDestroy already carries, for the same
            // reasons. This is the live replication path - StateReplicator calls it for every
            // update_type 2 record - so neither defect was a corner case.

            // Resolve the peer through this entity's own Peer, the way every other ownership path
            // here (IsController, IsOwner, IsShardOwner) already does. The static singletons hold
            // whichever peer initialized last - NetShiftClient.Instance is reassigned by every new
            // client - so with two peers live in one process (host+client, or a multi-client test)
            // they name the wrong peer for an entity belonging to the other one. The unregister
            // then ran against a registry that does not hold the entity, which is a silent no-op,
            // and the pool return replenished a pool the entity never came from: the despawn the
            // server asked for never happened and the replica stayed registered as a ghost. Peer is
            // null only for an entity that never went through Server/ClientInitialize, which is the
            // one case that still has to fall back to the singleton.
            NetShiftPeer peer = Peer;
            if (peer == null) peer = NetShiftClient.Instance;
            if (peer == null || !peer.IsRunning) return;

            peer.NetShiftEntities.Unregister(NetShiftEntityId);
            // Prefabs is optional by contract - NetShiftClient.Initialize only WARNS when it is null
            // ("Replicated spawn requests will fail") - so it must not be dereferenced
            // unconditionally. StateReplicator's spawn branch was hardened to honour that same
            // contract and says why: an NRE raised here leaves HandleStateSnapshot through
            // MessageRouter, which suppresses repeat exceptions per message type, so one missing
            // registry silently discarded the remainder of every snapshot packet and said so
            // exactly once. Unregistering without returning to a pool is correct when there is no
            // pool.
            peer.Prefabs?.ReturnPooled(PrefabId, this);
        }

        /// <summary>
        /// Authoritatively despawns the entity on the server and returns it to the server's Zero-GC pool.
        /// Schedules a despawn broadcast to all observing clients on the next tick.
        /// </summary>
        public void Despawn()
        {
            _isDespawnedViaHLAPI = true;

            if (NetShiftServer.Instance != null && NetShiftServer.Instance.IsRunning)
            {
                NetShiftServer.Instance.NetShiftEntities.Unregister(NetShiftEntityId);
                NetShiftServer.Instance.Prefabs.ReturnPooled(PrefabId, this);
            }
            else if (NetShiftClient.Instance != null && NetShiftClient.Instance.IsRunning)
            {
                ClientDespawn();
            }
        }

        private void OnDestroy()
        {
            if (_isDespawnedViaHLAPI) return;

            // Resolve the peer through this entity's own Peer, the way every other ownership path
            // here (IsController, IsOwner, IsShardOwner) already does. The static singletons hold
            // whichever peer initialized last - NetShiftClient.Instance is reassigned by every new
            // client - so with two peers live in one process (host+client, or a multi-client test)
            // they name the wrong peer for an entity belonging to the other one, which unregistered
            // it from the wrong registry and replenished the wrong pool. Peer is null only for an
            // entity that never went through Server/ClientInitialize, which is the one case that
            // still has to fall back to the singletons.
            NetShiftPeer peer = Peer;
            if (peer == null)
            {
                if (NetShiftServer.Instance != null && NetShiftServer.Instance.IsRunning) peer = NetShiftServer.Instance;
                else if (NetShiftClient.Instance != null && NetShiftClient.Instance.IsRunning) peer = NetShiftClient.Instance;
            }

            if (peer == null || !peer.IsRunning) return;

            if (peer is NetShiftServer)
            {
                LogShift.LogWarning($"[NetShift] NetShiftEntity '{gameObject.name}' (ID: {NetShiftEntityId}) was destroyed directly using Unity's Destroy() instead of entity.Despawn(). This bypasses the Zero-GC pool and causes performance overhead.");
            }
            else
            {
                LogShift.LogWarning($"[NetShift] NetShiftEntity '{gameObject.name}' (ID: {NetShiftEntityId}) was destroyed directly using Unity's Destroy() instead of ClientDespawn().");
            }

            peer.NetShiftEntities.Unregister(NetShiftEntityId);
            // Prefabs is optional by contract - both peers only WARN when started without a
            // registry ("replicated spawn requests will fail") - so it must not be dereferenced
            // unconditionally here. It was, and the resulting NullReferenceException fired from
            // inside OnDestroy, which Unity swallows into the log: the Unregister above had
            // already run, so the entity left the registry, the pool was never replenished, and
            // nothing downstream of the throw executed. A silent half-teardown on every direct
            // Destroy() of a networked entity.
            peer.Prefabs?.RecreateInPool(PrefabId);
        }
    }
}

