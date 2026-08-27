using BATTLEOVERRIDE;
using System;
using System.Collections;
using System.Collections.Generic;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.PerformanceTests
{
    /// <summary>
    /// Movement pattern for benchmark entities.
    /// </summary>
    public enum MovementPattern
    {
        BouncingCube,
        Static
    }

    /// <summary>
    /// Test harness that programmatically creates a NetShiftServer, N simulated peers,
    /// and M entities — no scenes, no prefabs, no serialized fields.
    /// Designed to benchmark NetShift, not Unity.
    ///
    /// <b>What this used to measure, and why it measured nothing.</b> Five defects each
    /// independently reduced the whole suite to an empty tick reporting ~29 bytes over 3600 ticks:
    ///
    /// <list type="number">
    /// <item>No <c>NetShiftPredictedBehaviour</c> was ever attached, so every entity's
    ///   <c>EntityPrediction</c> was null and the broadcaster registered a null serializer function
    ///   pointer — nothing to serialize, nothing sent. Fixed by <see cref="BenchmarkReplicatedBehaviour"/>
    ///   and the attach order in <see cref="SpawnEntities"/>.</item>
    /// <item><c>ObserverEntityIds</c> was populated only when AOI was on, so every AOI-off scenario
    ///   queried visibility around observer id 0 — a peer that observes nothing. Now every peer gets
    ///   an observer regardless.</item>
    /// <item>Connections were registered twice: the harness ticked the connect (which the server
    ///   already turns into AddConnection + Authenticate) and then called AddConnection again, which
    ///   is a duplicate id and tears the first peer down. That discarded the peer's visibility set
    ///   and delta baseline immediately before measurement. Now the harness only ever LOOKS UP the
    ///   peer the server created.</item>
    /// <item><c>Time.unscaledTime</c> never advanced across a synchronous loop, so pings fired once
    ///   in 3600 ticks and per-second stats never rolled over. Ticks are now driven in REAL TIME,
    ///   one per frame and at least one tick-duration apart — see <see cref="PumpTicks"/>.</item>
    /// <item><c>WithEncryption</c> was assigned and never read. There is no encryption path in the
    ///   library at all — no managed hook, no export in the Rust core, and <c>NetShiftPeer</c>
    ///   records that the security pipeline was removed in favour of native encryption that does not
    ///   exist yet. The builder option and its two "Encrypted" scenarios (byte-identical reruns
    ///   published under <c>"encryption": true</c>) are deleted rather than left lying.</item>
    /// </list>
    ///
    /// Separately, the peers now acknowledge snapshots the way a real idle client does
    /// (<c>NetShiftClient</c> sends a bare Ack every tick it has no input). Without that every peer's
    /// baseline stays pinned at 0, so every snapshot it receives is a full keyframe and the delta
    /// path — the thing most of these scenarios exist to measure — is never exercised.
    ///
    /// <b>The Runtime seam this harness does not have.</b> Paying real wall-clock time
    /// (<see cref="PumpTicks"/>) is the only lever a test has over the server's second-scheduled
    /// work, and it costs the suite several minutes of pure waiting. It would not be needed if the
    /// three reads of <c>UnityEngine.Time.unscaledTime</c> inside the peer went through an
    /// injectable clock, exactly as <c>NetworkConditionSimulatorTransport</c> already does for
    /// <c>Time.realtimeSinceStartup</c> — it takes a <c>Func&lt;float&gt;</c> defaulting to
    /// wall-clock, so nothing changes for a running game and a test can drive it. The equivalent
    /// here would be one <c>Func&lt;float&gt; NetShiftPeer.Clock</c>, defaulting to
    /// <c>() =&gt; UnityEngine.Time.unscaledTime</c>, read by <c>SendPings</c>,
    /// <c>ExecuteTick</c>'s <c>Stats.UpdatePerSecondStats</c> call, <c>HandlePong</c>'s
    /// <c>RttMonitor.RecordPongReceived</c>, and <c>NetShiftServer.UpdateNetworkStats</c>. That is a
    /// Runtime change and is not made here.
    /// </summary>
    public class NetShiftBenchmarkHarness : IDisposable
    {
        public NetShiftServer Server { get; private set; }
        public SimulatedPeer[] Peers { get; private set; }
        public NetShiftEntity[] Entities { get; private set; }
        public BenchmarkReplicatedBehaviour[] Behaviours { get; private set; }

        public int EntityCount => _entityCount;
        public int ClientCount => _clientCount;
        public bool AoiEnabled => _enableAoi;
        public bool HitboxesEnabled => _enableHitboxes;

        /// <summary>Peers the server accepted and authenticated, in the same order as <see cref="Peers"/>.</summary>
        public PeerConnection[] ServerPeers { get; private set; }

        /// <summary>Ticks executed since <see cref="Initialize"/>, warmup included.</summary>
        public int TicksExecuted { get; private set; }

        // Movement state
        private Vector3[] _velocities;
        private Vector3[] _angularVelocities;
        private readonly Vector3 _worldBounds;

        private readonly int _entityCount;
        private readonly int _clientCount;
        private readonly NetShiftServerConfig _serverConfig;
        private readonly MovementPattern _movementPattern;
        private readonly bool _enableAoi;
        private readonly bool _enableHitboxes;

        private GameObject _serverGo;
        private MemoryTransport _serverTransport;
        private readonly List<GameObject> _transportGos = new List<GameObject>();

        private bool _disposed;
        private bool _initialized;

        // Deterministic RNG for reproducible benchmarks
        private readonly System.Random _rng;

        /// <summary>
        /// AOI range used when a scenario runs with AOI "off". Every entity in the benchmark world
        /// is inside it, so nothing is filtered.
        ///
        /// NOT <c>float.MaxValue</c>, which is what this used to be: the native AOI squares the
        /// range (<c>close_range * close_range</c> overflows to +inf) and builds its query AABB as
        /// <c>observer +/- far_range</c> (+/-inf). Whether that behaves is an accident of the
        /// spatial tree's comparison order rather than anything the code promises, and an
        /// AOI-off scenario should not be exercising a numerically degenerate path it never meant
        /// to test. 100 km comfortably contains the default +/-10 km world bounds and squares to
        /// 1e10, nowhere near the float ceiling.
        /// </summary>
        public const float AoiDisabledRange = 100_000f;

        private NetShiftBenchmarkHarness(Builder builder)
        {
            _entityCount = builder._entityCount;
            _clientCount = builder._clientCount;
            _serverConfig = builder._serverConfig;
            _movementPattern = builder._movementPattern;
            _enableAoi = builder._enableAoi;
            _enableHitboxes = builder._enableHitboxes;
            _worldBounds = builder._worldBounds;
            _rng = new System.Random(builder._seed);
        }

        /// <summary>
        /// Initializes the server, connects all simulated peers, and spawns entities.
        /// Call this once before running ticks.
        /// </summary>
        public void Initialize()
        {
            if (_initialized) return;
            _initialized = true;

            // The generated codecs normally register from [RuntimeInitializeOnLoadMethod]. Calling
            // it here as well is idempotent and removes any dependency on that having already run
            // for THIS assembly's state structs - a null SerializeKeyframeRaw is exactly the
            // failure this harness exists to have stopped producing.
            BATTLEOVERRIDE.NetShift.Generated.BATTLEOVERRIDENetShiftPerformanceTests.NetShiftStateGenerated.Register();

            SetupServer();
            ConnectPeers();
            SpawnEntities();
        }

        private void SetupServer()
        {
            _serverGo = new GameObject("BenchmarkServer");
            Server = _serverGo.AddComponent<NetShiftServer>();
            _serverTransport = _serverGo.AddComponent<MemoryTransport>();

            _serverConfig.TimeoutTicks = 999999; // Don't timeout during benchmarks
            _serverConfig.HandshakeTimeoutTicks = 999999;
            _serverConfig.MaxConnections = Math.Max(_serverConfig.MaxConnections, _clientCount + 10);
            _serverConfig.MaxEntities = Math.Max(_serverConfig.MaxEntities, _entityCount + 100);

            if (!_enableAoi)
            {
                _serverConfig.AoiCloseRange = AoiDisabledRange;
                _serverConfig.AoiFarRange = AoiDisabledRange;
            }

            // The security filters keep their shipped configuration. They were briefly relaxed here
            // because the native edge filter's rate window is Instant::now() while the harness
            // clock was not real time, so a fast loop looked like a flood and earned a kick plus an
            // IP ban. PumpTicks now paces ticks against the real clock, which puts each peer at one
            // ack per tick per ~17 ms - about 60 packets/second against a 1000/second limit - so the
            // relaxation no longer has a reason, and a threshold widened for a reason that has
            // stopped being true is worse than no threshold.
            Server.Initialize(_serverTransport, _serverConfig);
            Server.StartServer();

            // Ticks are driven by the harness, one per frame. NetShiftPeer.FixedUpdate drives a
            // tick too, and with frames now elapsing it would fire - so every measured tick would
            // silently be two ticks, one of them unsampled. Disabling the behaviour stops
            // FixedUpdate without affecting PlaybackTick, which is a plain public method.
            Server.enabled = false;
        }

        private void ConnectPeers()
        {
            Peers = new SimulatedPeer[_clientCount];
            ServerPeers = new PeerConnection[_clientCount];

            for (int i = 0; i < _clientCount; i++)
            {
                var (unusedServerSide, clientTransport) = MemoryTransport.CreatePair();
                // CreatePair always builds both ends; this harness only wants the client end,
                // because every peer shares the one server transport. Destroying the spare
                // immediately keeps a 1000-client scenario from leaking 1000 GameObjects.
                UnityEngine.Object.DestroyImmediate(unusedServerSide.gameObject);

                clientTransport.SetRemote(_serverTransport);
                _transportGos.Add(clientTransport.gameObject);

                Peers[i] = new SimulatedPeer(clientTransport);

                // Queues a Connected event on the server transport and assigns this client the
                // next connection id, so ids come out 1..N in creation order.
                clientTransport.ConnectClient();
            }

            // Two ticks, not one per peer. The server drains every queued Connected event in a
            // single poll, and NetShiftServer.OnPeerConnected does the AddConnection AND the
            // Authenticate itself - the harness must do neither. A second AddConnection with the
            // same id is a duplicate, and ConnectionManager answers that by removing the peer it
            // just built, discarding its visibility set and its delta baseline immediately before
            // measurement. Look the peer up; do not create it.
            //
            // The second tick drains the welcome traffic the first one queued.
            Server.PlaybackTick();
            TicksExecuted++;
            PollAllPeers();

            Server.PlaybackTick();
            TicksExecuted++;
            PollAllPeers();

            for (int i = 0; i < _clientCount; i++)
            {
                uint connId = (uint)(i + 1);
                var serverPeer = Server.Connections.GetByConnectionId(connId);
                if (serverPeer == null)
                {
                    throw new InvalidOperationException(
                        $"[NetShiftBenchmarkHarness] The server never registered connection {connId}. " +
                        $"{Server.Connections.Count} of {_clientCount} peers connected; every scenario " +
                        "built on this harness would measure a server with no peers to broadcast to.");
                }
                Peers[i].ConnectionId = connId;
                ServerPeers[i] = serverPeer;
            }
        }

        private void SpawnEntities()
        {
            Entities = new NetShiftEntity[_entityCount];
            Behaviours = new BenchmarkReplicatedBehaviour[_entityCount];
            _velocities = new Vector3[_entityCount];
            _angularVelocities = new Vector3[_entityCount];

            for (int i = 0; i < _entityCount; i++)
            {
                Vector3 startPos = new Vector3(
                    (float)(_rng.NextDouble() * _worldBounds.x - _worldBounds.x / 2),
                    (float)(_rng.NextDouble() * _worldBounds.y - _worldBounds.y / 2),
                    (float)(_rng.NextDouble() * _worldBounds.z - _worldBounds.z / 2)
                );

                var go = new GameObject($"Entity_{i}");
                go.transform.position = startPos;

                // Order is load-bearing: NetShiftEntity first, then ServerInitialize, then the
                // predicted behaviour. NetShiftPredictedBehaviour.Awake resolves Identity from the
                // NetShiftEntity on its own GameObject and AddComponent runs Awake synchronously,
                // so attaching the behaviour first leaves it with a null Identity and no state
                // buffer - and GetStateHistoryInfo then hands the broadcaster nothing to serialize.
                // ReplicatedScenarioTests carries the same comment for the same reason.
                var identity = go.AddComponent<NetShiftEntity>();
                identity.PrefabId = 0;
                identity.ServerInitialize(Server);

                var behaviour = go.AddComponent<BenchmarkReplicatedBehaviour>();

                Entities[i] = identity;
                Behaviours[i] = behaviour;

                if (_enableHitboxes)
                {
                    AttachHitbox(go, identity);
                }

                if (_movementPattern == MovementPattern.BouncingCube)
                {
                    _velocities[i] = RandomOnUnitSphere() * 4f;
                    _angularVelocities[i] = RandomOnUnitSphere() * 30f;
                }
            }

            // Every peer needs somewhere to look FROM, whether or not AOI ranges are restrictive.
            // The AOI query is always run - "AOI off" only means the ranges are wide enough that
            // nothing is culled - and it queries around the positions of a peer's observers. A peer
            // with no observers falls back to observer id 0, which is not an entity, so its visible
            // set is a zero-size box at the world origin and it receives nothing at all. That alone
            // produced zero bytes in every AOI-off scenario.
            if (Entities.Length > 0)
            {
                for (int i = 0; i < _clientCount; i++)
                {
                    var peer = ServerPeers[i];
                    if (peer == null) continue;
                    int observerIdx = i % _entityCount;
                    peer.ObserverEntityIds.Add(Entities[observerIdx].NetShiftEntityId);
                }
            }

            // Tick to broadcast the spawns
            Server.PlaybackTick();
            TicksExecuted++;
            PollAllPeers();
        }

        /// <summary>
        /// Gives an entity one box hitbox so <c>HitboxRewinder.RecordTick</c> has something to
        /// record. Without it <c>registeredTimelines</c> is empty and
        /// <c>LagCompensationBenchmarks</c> times a zero-iteration loop, which is why its
        /// 1000-entity and 5000-entity cases reported identical numbers.
        ///
        /// The collider is created but DISABLED. <c>RecordTick</c> only reads its size/centre to
        /// build the native hitbox; it never queries physics. Leaving thousands of moving colliders
        /// enabled would make Unity rebuild its static collider BVH every frame, and the benchmark
        /// would be reporting PhysX bookkeeping under the name of lag compensation.
        /// </summary>
        private static void AttachHitbox(GameObject entityGo, NetShiftEntity identity)
        {
            var partGo = new GameObject("Hitbox_Torso");
            partGo.transform.SetParent(entityGo.transform, false);
            partGo.transform.localPosition = Vector3.zero;

            var box = partGo.AddComponent<BoxCollider>();
            box.size = Vector3.one;
            box.enabled = false;

            // HitboxPart.Awake caches GetComponent<Collider>(), so the collider must already be
            // there; HitboxTimeline.Awake caches GetComponentsInChildren<HitboxPart>(), so the
            // part must already be there. AddComponent runs Awake synchronously, so this order is
            // the whole contract.
            var part = partGo.AddComponent<HitboxPart>();
            part.Type = HitboxType.Torso;

            var timeline = entityGo.AddComponent<HitboxTimeline>();
            timeline.EntityId = identity.NetShiftEntityId;

            // HitboxTimeline registers itself from Start(), which is a frame away and would leave
            // the first frames of warmup recording nothing. Register is idempotent, so the later
            // Start() is harmless.
            var server = identity.Peer as NetShiftServer;
            server?.Rewinder?.Register(timeline);
        }

        /// <summary>
        /// Advances the simulation by one tick: moves entities, ticks the server, polls all peers,
        /// and has each peer acknowledge the snapshot it just received.
        ///
        /// Synchronous - it does NOT let a frame elapse. Use <see cref="PumpTicks"/> for anything
        /// being measured; see the note there.
        /// </summary>
        public void Tick()
        {
            if (_movementPattern == MovementPattern.BouncingCube)
            {
                float dt = Time.fixedDeltaTime;
                for (int i = 0; i < _entityCount; i++)
                {
                    if (Entities[i] == null) continue;

                    Transform t = Entities[i].transform;
                    t.position += _velocities[i] * dt;
                    t.rotation *= Quaternion.Euler(_angularVelocities[i] * dt);

                    Vector3 pos = t.position;
                    Vector3 vel = _velocities[i];

                    if (pos.x > _worldBounds.x / 2 || pos.x < -_worldBounds.x / 2) vel.x = -vel.x;
                    if (pos.y > _worldBounds.y / 2 || pos.y < -_worldBounds.y / 2) vel.y = -vel.y;
                    if (pos.z > _worldBounds.z / 2 || pos.z < -_worldBounds.z / 2) vel.z = -vel.z;

                    _velocities[i] = vel;
                }
            }

            Server.PlaybackTick();
            TicksExecuted++;
            PollAllPeers();
            AckAllPeers();
        }

        /// <summary>
        /// Runs <paramref name="ticks"/> ticks in REAL TIME — at least one frame and at least one
        /// tick-duration of wall clock per tick — invoking <paramref name="afterEachTick"/> with the
        /// tick index once the tick has completed.
        ///
        /// <b>The wall clock is the point, and it cannot be faked.</b> The server reads
        /// <c>UnityEngine.Time.unscaledTime</c> directly in three places — <c>NetShiftPeer.SendPings</c>
        /// (ping cadence, one second per peer), <c>NetShiftPeer.ExecuteTick</c>
        /// (<c>Stats.UpdatePerSecondStats</c>) and <c>NetShiftServer.UpdateNetworkStats</c> — and none
        /// of them takes a clock, a delegate or an overridable. There is no seam to inject through
        /// from a test, so the only way to make seconds-scheduled work run at its intended rate is to
        /// let the seconds actually pass. See the class remarks for what a Runtime seam would need.
        ///
        /// Driving ticks synchronously froze that clock completely: pings fired once in 3,600 ticks
        /// and per-second stats never rolled over. <c>Time.captureDeltaTime</c> was tried first and
        /// does NOT drive <c>Time.unscaledTime</c> on 6000.3.19f1 — 40 ticks advanced it 0.0165 s
        /// against 0.668 s expected, i.e. it was still just real frame time. That approach is gone
        /// rather than left in place doing nothing.
        ///
        /// The cost is that a scenario takes at least <c>ticks * fixedDeltaTime</c> of real time. A
        /// tick that is itself slower than that (the large scenarios all are) simply paces itself
        /// and pays nothing extra.
        ///
        /// <c>ReplicatedScenarioTests.PumpFrames</c> is the same construct for the same reason.
        /// </summary>
        public IEnumerator PumpTicks(int ticks, Action<int> afterEachTick = null)
        {
            float tickSeconds = Time.fixedDeltaTime;

            for (int i = 0; i < ticks; i++)
            {
                // Deadline recomputed from now rather than accumulated: a tick that overruns must
                // not leave a backlog the loop then tries to burn through without yielding, which
                // is the frozen-clock bug again by another route. do/while, so a frame always
                // elapses even when the previous tick already overran the budget.
                float deadline = Time.unscaledTime + tickSeconds;
                do
                {
                    yield return null;
                } while (Time.unscaledTime < deadline);

                Tick();
                afterEachTick?.Invoke(i);
            }
        }

        /// <summary>
        /// Runs N warmup ticks (results discarded by the caller).
        ///
        /// StatShift is drained on every one of them, not just at the end: its queue is a fixed
        /// 10,000 entries that silently DROPS on overflow, and a warmup that never drains would
        /// leave the first measured tick reading whatever survived rather than what it measured.
        /// </summary>
        public IEnumerator RunWarmup(int ticks)
        {
            yield return PumpTicks(ticks, _ => StatShift.Tick());
        }

        /// <summary>
        /// Settles the system after warmup: forces GC collection, flushes StatShift metrics,
        /// and runs a few extra ticks to ensure Burst JIT, ArrayPool buckets, internal data
        /// structure resizing, and all lazy initialization paths are fully exercised.
        /// Call this AFTER RunWarmup() and BEFORE starting measurement.
        /// </summary>
        public IEnumerator Settle()
        {
            // Run a few extra ticks to ensure Burst async compilation has completed
            // and all code paths are hot
            yield return PumpTicks(30, _ => StatShift.Tick());

            System.GC.Collect();
            System.GC.WaitForPendingFinalizers();
            System.GC.Collect();

            // Flush any stale StatShift metrics from warmup
            StatShift.Tick();

            // Note: peer stats and server stats are per-tick values that reset each tick,
            // so no explicit reset is needed — the first measurement tick overwrites them.
        }

        /// <summary>
        /// Polls all simulated peers to drain received data.
        /// </summary>
        public void PollAllPeers()
        {
            for (int i = 0; i < _clientCount; i++)
            {
                Peers[i].Poll();
            }
        }

        /// <summary>
        /// Has every peer acknowledge the snapshot the server just broadcast, which is what
        /// <c>NetShiftClient</c> does on every tick it has no input to send.
        ///
        /// Without this the server's <c>LastAcknowledgedSnapshotTick</c> stays 0 for every peer, so
        /// <c>peer.base_tick</c> is 0, every snapshot is a full keyframe, and the delta encoder -
        /// which is what most of these scenarios claim to measure - never runs once.
        ///
        /// The tick acknowledged is the one <c>PostTick</c> just broadcast:
        /// <c>ExecuteTick</c> advances the counter before <c>PostTick</c> broadcasts, so after
        /// <c>PlaybackTick</c> returns, <c>Tick.CurrentTick</c> IS the tick of the newest snapshot.
        /// </summary>
        private void AckAllPeers()
        {
            uint newestSnapshotTick = Server.Tick.CurrentTick;
            for (int i = 0; i < _clientCount; i++)
            {
                Peers[i].SendSnapshotAck(newestSnapshotTick);
            }
        }

        private Vector3 RandomOnUnitSphere()
        {
            float u = (float)_rng.NextDouble();
            float v = (float)_rng.NextDouble();
            float theta = 2f * Mathf.PI * u;
            float phi = Mathf.Acos(2f * v - 1f);
            return new Vector3(
                Mathf.Sin(phi) * Mathf.Cos(theta),
                Mathf.Sin(phi) * Mathf.Sin(theta),
                Mathf.Cos(phi)
            );
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (Peers != null)
            {
                for (int i = 0; i < Peers.Length; i++)
                {
                    Peers[i]?.Dispose();
                }
            }

            if (Entities != null)
            {
                for (int i = 0; i < Entities.Length; i++)
                {
                    if (Entities[i] != null && Entities[i].gameObject != null)
                    {
                        UnityEngine.Object.DestroyImmediate(Entities[i].gameObject);
                    }
                }
            }

            if (Server != null)
            {
                Server.Shutdown();
            }

            for (int i = 0; i < _transportGos.Count; i++)
            {
                if (_transportGos[i] != null) UnityEngine.Object.DestroyImmediate(_transportGos[i]);
            }
            _transportGos.Clear();

            if (_serverGo != null)
            {
                UnityEngine.Object.DestroyImmediate(_serverGo);
            }

            // The native side's per-connection send history and cached spatial trees went with the
            // server's context when DestroyImmediate ran its Shutdown, so the next scenario in this
            // process starts clean by construction rather than because this reset it.
        }

        // ─────────────────────────── Builder ───────────────────────────

        public class Builder
        {
            internal int _entityCount = 1000;
            internal int _clientCount = 1;
            internal NetShiftServerConfig _serverConfig = new NetShiftServerConfig();
            internal MovementPattern _movementPattern = MovementPattern.BouncingCube;
            internal Vector3 _worldBounds = new Vector3(250f, 250f, 250f);
            internal bool _enableAoi = false;
            internal bool _enableHitboxes = false;
            internal int _seed = 42;

            public Builder WithEntityCount(int count)
            {
                _entityCount = count;
                return this;
            }

            public Builder WithClientCount(int count)
            {
                _clientCount = count;
                return this;
            }

            public Builder WithServerConfig(Action<NetShiftServerConfig> configure)
            {
                configure?.Invoke(_serverConfig);
                return this;
            }

            public Builder WithMovementPattern(MovementPattern pattern)
            {
                _movementPattern = pattern;
                return this;
            }

            public Builder WithWorldBounds(Vector3 bounds)
            {
                _worldBounds = bounds;
                return this;
            }

            public Builder WithAoi(bool enabled)
            {
                _enableAoi = enabled;
                return this;
            }

            /// <summary>
            /// Gives every entity a <c>HitboxTimeline</c> with one part, so
            /// <c>HitboxRewinder.RecordTick</c> has work to do. Off by default: the other suites
            /// measure the broadcast path and should not pay for hitbox capture they never claimed
            /// to be measuring.
            /// </summary>
            public Builder WithHitboxes(bool enabled)
            {
                _enableHitboxes = enabled;
                return this;
            }

            public Builder WithSeed(int seed)
            {
                _seed = seed;
                return this;
            }

            public NetShiftBenchmarkHarness Build()
            {
                return new NetShiftBenchmarkHarness(this);
            }
        }
    }
}
