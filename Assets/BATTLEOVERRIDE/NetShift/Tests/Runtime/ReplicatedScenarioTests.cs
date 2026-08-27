using NUnit.Framework;
using System.Collections;
using UnityEngine.TestTools;
using System;
using System.Collections.Generic;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.Generated.BATTLEOVERRIDENetShiftTests;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>Input for the replicated scenario entity. Nothing drives it; it exists because
    /// NetShiftPredictedBehaviour is generic over one.</summary>
    public struct ReplicatedScenarioInput : IInputData
    {
        public uint Tick { get; set; }

        [field: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        public bool IsExtrapolated { get; set; }
    }

    /// <summary>
    /// Replicated state with an interpolated position, so the remote-interpolation path has
    /// something to blend. Position is deliberately NOT quantized: these tests assert on decoded
    /// values, and a quantization step would put a floor on every comparison for reasons unrelated
    /// to what is under test.
    /// </summary>
    public struct ReplicatedScenarioState : IStateData
    {
        public uint Tick { get; set; }

        [NetShiftInterpolate]
        public Vector3 Position;

        public float Health;
    }

    public class ReplicatedScenarioBehaviour : NetShiftPredictedBehaviour<ReplicatedScenarioInput, ReplicatedScenarioState>
    {
        /// <summary>What the server-side instance reports; the test drives this directly.</summary>
        public Vector3 AuthoritativePosition;

        /// <summary>
        /// Optional authoritative trajectory expressed as a pure function of the SERVER tick the
        /// state is captured at, overriding <see cref="AuthoritativePosition"/>.
        ///
        /// This exists so a test can convert between a tick and a world coordinate analytically.
        /// Driving the position from the harness loop instead couples it to how many ticks happened
        /// to elapse per frame, which is exactly the kind of harness artefact that has previously
        /// been mistaken for a networking defect here. A trajectory keyed off the capture tick has
        /// no such coupling: whatever tick the snapshot is stamped with, its position is that tick's
        /// position by construction.
        /// </summary>
        public System.Func<uint, Vector3> AuthoritativeTrajectory;

        /// <summary>
        /// A field that STOPS changing, which is the only kind that can witness a bad delta
        /// baseline.
        ///
        /// The generated delta codec writes a change mask and only the fields that changed, and the
        /// decoder starts from <c>typed = baseline</c>. A field that keeps changing is therefore
        /// carried in every record and reads correctly whatever it was decoded against; a field
        /// that has settled is carried in none of them and silently takes the baseline's value. So
        /// a scenario asserting only on a moving position cannot tell a correct baseline from a
        /// wrong one — which is part of why the reversion defect survived this long.
        /// </summary>
        public float AuthoritativeHealth = 100f;

        /// <summary>Newest state the client-side instance was told to restore.</summary>
        public ReplicatedScenarioState LastRestored;
        public int RestoreCount;

        public override void ExecuteInput(ReplicatedScenarioInput input, bool isResimulation) { }

        public override ReplicatedScenarioState CaptureState()
        {
            uint tick = Identity != null && Identity.Peer != null ? Identity.Peer.Tick.CurrentTick : 0;
            return new ReplicatedScenarioState
            {
                Tick = tick,
                Position = AuthoritativeTrajectory != null ? AuthoritativeTrajectory(tick) : AuthoritativePosition,
                Health = AuthoritativeHealth
            };
        }

        public override void RestoreState(ReplicatedScenarioState state)
        {
            LastRestored = state;
            RestoreCount++;
            transform.position = state.Position;
        }
    }

    /// <summary>
    /// Stands in for NetShiftPrefabRegistry so the client can spawn replicated entities without a
    /// prefab asset in Resources. StateReplicator only ever asks for GetPooled(prefabId), and the
    /// real registry's job - pooling - is not what any of these scenarios are about.
    /// </summary>
    public sealed class ScenarioPrefabRegistry : INetShiftPrefabRegistry
    {
        public readonly List<GameObject> Spawned = new List<GameObject>();
        public int RecreateCount;

        /// <summary>
        /// Optional id-to-prefab-name catalogue. Left empty this registry fabricates a replica for
        /// whatever id arrives, which is all most scenarios here need. Populated, it behaves like
        /// the real one: an id resolves to ONE named prefab and an id that is not in it resolves to
        /// nothing - which is what makes "the client spawned the prefab the server meant" an
        /// assertion rather than a tautology.
        /// </summary>
        public readonly Dictionary<uint, string> Catalogue = new Dictionary<uint, string>();

        /// <summary>Every id StateReplicator asked for, in arrival order.</summary>
        public readonly List<uint> RequestedIds = new List<uint>();

        /// <summary>
        /// Every id handed BACK to the pool, in arrival order. Which registry receives the return
        /// is the whole question when two clients are live in one process: deactivating the
        /// GameObject looks identical whichever pool it was charged to.
        /// </summary>
        public readonly List<uint> ReturnedIds = new List<uint>();

        public void Initialize() { }

        /// <summary>
        /// 0 = "no prefab database", so the server's manifest gate stays out of the way of these
        /// scenarios. Honest even with a catalogue: this is not a database built by the scanner.
        /// </summary>
        public uint ManifestHash => 0u;

        public INetShiftEntity GetPooled(uint prefabId)
        {
            RequestedIds.Add(prefabId);

            string label;
            if (Catalogue.Count > 0)
            {
                if (!Catalogue.TryGetValue(prefabId, out label)) return null;
            }
            else
            {
                label = prefabId.ToString();
            }

            var go = new GameObject($"ClientReplica_{label}_{Spawned.Count}");
            Spawned.Add(go);
            var identity = go.AddComponent<NetShiftEntity>();
            // The real registry hands back a pooled instance of the prefab, which carries the id
            // the scanner stamped on it. Mirror that, so the id the client ended up holding is
            // observable rather than implied.
            identity.PrefabId = prefabId;
            go.AddComponent<ReplicatedScenarioBehaviour>();
            return identity;
        }

        public void ReturnPooled(uint prefabId, INetShiftEntity entity)
        {
            ReturnedIds.Add(prefabId);
            if (entity is NetShiftEntity ne && ne != null) ne.gameObject.SetActive(false);
        }

        public void RecreateInPool(uint prefabId) { RecreateCount++; }

        public void Clear()
        {
            foreach (var go in Spawned) if (go != null) GameObject.DestroyImmediate(go);
            Spawned.Clear();
        }
    }

    /// <summary>
    /// The scenarios that need a real replicated entity end to end: ack-gated despawn under loss,
    /// remote interpolation under jitter, the snapshot-rate throttle paired with interpolation, and
    /// the shard state round trip.
    ///
    /// None of these were reachable before. Snapshots are written and sent by native code through
    /// SERVER_TRANSPORT, and that was only ever installed on the tokio path - so a server on any
    /// managed ITransport broadcast into nothing. NetShiftServer.StartServer now dispatches
    /// InitializeUnityTransport for non-Rust transports and forwards the native sends;
    /// <see cref="Replication_ActuallyReachesTheClient"/> is the guard that says so.
    /// </summary>
    public class ReplicatedScenarioTests
    {
        /// <summary>
        /// Seconds of real time one tick occupies.
        ///
        /// This has to BE Time.fixedDeltaTime and not a hand-picked constant that looks like it.
        /// Everything on the interpolation path measures the tick in fixedDeltaTime — the render
        /// clock advances Time.deltaTime/fixedDeltaTime per frame, the peer's TickDeltaTime is
        /// fixedDeltaTime, and the server derives ticksPerSnapshot from it. Pumping ticks at 0.02s
        /// against a project configured for 0.0167 ran the render clock 20% fast: it outran the
        /// snapshots it had, held on its newest evidence, then resynced — stepping motion that
        /// reads exactly like the interpolator failing, and is entirely the harness lying about the
        /// tick rate. That artefact is what made "interpolation is smoother" measure false.
        /// </summary>
        private static float TickSeconds => Time.fixedDeltaTime;

        private GameObject _serverGo, _clientGo, _simulatorGo, _serverEntityGo, _observerGo, _secondEntityGo;
        private GameObject _secondClientGo, _handRegisteredReplicaGo;
        private NetShiftServer _server;
        private NetShiftClient _client;
        private NetShiftClient _secondClient;
        private NetworkConditionSimulator _simulator;
        private MemoryTransport _serverInner, _clientInner;
        private MemoryTransport _secondClientInner, _secondClientPeerInner;
        private ScenarioPrefabRegistry _clientPrefabs;
        private ScenarioPrefabRegistry _secondClientPrefabs;
        private NetShiftEntity _serverEntity;
        private ReplicatedScenarioBehaviour _serverBehaviour;
        private NetShiftEntity _secondEntity;
        private ReplicatedScenarioBehaviour _secondBehaviour;
        private float _now;

        [SetUp]
        public void Setup()
        {
            NetShiftStateGenerated.Register();
            _now = 0f;
        }

        [TearDown]
        public void Teardown()
        {
            TearDownScenario();
        }

        private void TearDownScenario()
        {
            if (_secondClient != null) _secondClient.Shutdown();
            if (_client != null) _client.Shutdown();
            // Shutdown destroys each peer's native context, which takes its replication table,
            // spatial trees and transport with it - so the process-wide reset this used to do
            // afterwards has nothing left to reset.
            if (_server != null) _server.Shutdown();

            _clientPrefabs?.Clear();
            _secondClientPrefabs?.Clear();
            foreach (var go in new[] { _clientGo, _serverGo, _simulatorGo, _serverEntityGo, _observerGo,
                                       _secondEntityGo, _secondClientGo, _handRegisteredReplicaGo })
                if (go != null) GameObject.DestroyImmediate(go);
            if (_clientInner != null) GameObject.DestroyImmediate(_clientInner.gameObject);
            if (_serverInner != null) GameObject.DestroyImmediate(_serverInner.gameObject);
            if (_secondClientInner != null) GameObject.DestroyImmediate(_secondClientInner.gameObject);
            if (_secondClientPeerInner != null) GameObject.DestroyImmediate(_secondClientPeerInner.gameObject);

            _client = null; _server = null; _serverEntity = null; _serverBehaviour = null;
            _secondEntity = null; _secondBehaviour = null; _secondClient = null;
            _clientGo = _serverGo = _simulatorGo = _serverEntityGo = _observerGo = _secondEntityGo = null;
            _secondClientGo = _handRegisteredReplicaGo = null;
            _clientInner = _serverInner = null;
            _secondClientInner = _secondClientPeerInner = null;
            _clientPrefabs = null;
            _secondClientPrefabs = null;
            _now = 0f;
        }

        /// <summary>
        /// Brings up a server and client over the simulator, registers one server-side replicated
        /// entity, and makes the client's peer observe it so the AOI includes it.
        /// </summary>
        private void ConnectWithEntity(
            float latencyMs = 0f,
            float lossPercent = 0f,
            float jitterMs = 0f,
            int seed = 5,
            bool interpolate = false,
            bool throttle = false,
            uint prefabId = 0,
            System.Func<uint, Vector3> trajectory = null,
            bool nullClientPrefabs = false,
            bool secondClient = false)
        {
            _serverGo = new GameObject("Server");
            _clientGo = new GameObject("Client");
            _simulatorGo = new GameObject("Simulator");

            _server = _serverGo.AddComponent<NetShiftServer>();
            _client = _clientGo.AddComponent<NetShiftClient>();
            _simulator = _simulatorGo.AddComponent<NetworkConditionSimulator>();

            _simulator.IsEnabled = true;
            _simulator.LatencyMs = latencyMs;
            _simulator.PacketLossPercent = lossPercent;
            _simulator.JitterMs = jitterMs;
            _simulator.ApplyOutbound = true;
            _simulator.ApplyInbound = false;   // once per packet, on send - see NetworkConditionScenarioTests

            var (sInner, cInner) = MemoryTransport.CreatePair();
            _serverInner = sInner;
            _clientInner = cInner;
            _clientInner.SetRemote(_serverInner);

            float rtt = (latencyMs * 2f) / 1000f;
            _serverInner.SimulatedRoundTripTime = rtt;
            _clientInner.SimulatedRoundTripTime = rtt;

            var serverTransport = new NetworkConditionSimulatorTransport(
                _serverInner, _simulator, () => _now, new System.Random(seed));
            var clientTransport = new NetworkConditionSimulatorTransport(
                _clientInner, _simulator, () => _now, new System.Random(seed + 7919));

            var serverConfig = new NetShiftServerConfig
            {
                EdgeFilter = null,
                AoiCloseRange = 500f,
                AoiFarRange = 1000f,
                ThrottleSendsToSnapshotRate = throttle,
            };
            var clientConfig = new NetShiftClientConfig { EdgeFilter = null, PlayerId = 4242UL };

            _server.Initialize(serverTransport, serverConfig);
            _server.StartServer();

            // A test that needs the registry to behave like a real one (a catalogue of ids, and
            // nothing spawned for an id outside it) builds it before calling in; otherwise the
            // default fabricate-anything registry is fine. nullClientPrefabs leaves it genuinely
            // null - a configuration NetShiftClient.Initialize explicitly tolerates, warning rather
            // than failing - so the paths that must honour that contract can be exercised.
            _clientPrefabs = nullClientPrefabs ? null : (_clientPrefabs ?? new ScenarioPrefabRegistry());
            _client.Prefabs = _clientPrefabs;
            _client.Initialize(clientTransport, clientConfig);

            // Between Initialize and ConnectToServer, deliberately - see BringUpSecondClient.
            if (secondClient) BringUpSecondClient();

            _client.ConnectToServer();

            Pump(40);
            Assert.IsTrue(_client.IsAuthenticated, "Client failed to authenticate; the scenario never started.");

            var peer = _server.Connections.GetByConnectionId(1);
            Assert.IsNotNull(peer, "Expected the authenticated client to be connection 1.");
            peer.AoiCloseRange = 500f;
            peer.AoiFarRange = 1000f;

            // The peer's eyes. The AOI queries around its observers' positions, so without one the
            // visible set is a zero-size box at the world origin and nothing ever replicates.
            _observerGo = new GameObject("Observer");
            _observerGo.transform.position = Vector3.zero;
            var observerIdentity = _observerGo.AddComponent<NetShiftEntity>();
            observerIdentity.ServerInitialize(_server);
            peer.ObserverEntityIds.Add(observerIdentity.NetShiftEntityId);

            // The replicated target. NetShiftEntity goes on FIRST and ServerInitialize runs before
            // the behaviour is attached: NetShiftPredictedBehaviour.Awake resolves Identity from the
            // NetShiftEntity on its own GameObject, and AddComponent runs Awake synchronously, so
            // attaching the behaviour first leaves it with a null Identity and no state buffer -
            // GetStateHistoryInfo then hands the broadcaster nothing to serialize.
            _serverEntityGo = new GameObject("ServerEntity");
            _serverEntityGo.transform.position = Vector3.zero;
            _serverEntity = _serverEntityGo.AddComponent<NetShiftEntity>();
            // Before ServerInitialize, so no snapshot ever carries the placeholder 0.
            _serverEntity.PrefabId = prefabId;
            _serverEntity.ServerInitialize(_server);
            _serverBehaviour = _serverEntityGo.AddComponent<ReplicatedScenarioBehaviour>();
            _serverBehaviour.InterpolateRemoteEntities = interpolate;
            // Set BEFORE the settling pump below, for scenarios that need the entity to have been
            // in motion from its very first capture. Since "unchanged -> emit nothing" landed, an
            // entity that sits still after spawning is genuinely silent on the wire, and a client
            // measuring its send cadence from the gaps it observes records that silence as a wide
            // cadence. That is the right answer to the question it is asking - but it means a test
            // about a STEADY sender has to have a steady sender from the start, not from twenty
            // ticks in.
            _serverBehaviour.AuthoritativeTrajectory = trajectory;

            Pump(20);
        }

        /// <summary>
        /// A second live NetShiftClient in this process, initialized AFTER the scenario's own so
        /// that it, and not the scenario's client, owns the NetShiftClient.Instance static.
        ///
        /// <para>It is deliberately inert. Its transport pair has nothing on the far end, it is
        /// never pumped, and no entity is ever registered against it - so the only thing it
        /// contributes to a scenario is ownership of the static that a singleton-resolved lookup
        /// would consult. It does have to be RUNNING, because that is what those lookups gate on:
        /// a client that was merely constructed fails the guard and never reaches a registry at
        /// all, which would hide the defect rather than expose it.</para>
        ///
        /// <para><b>Why it is brought up here specifically</b>, between the scenario client's
        /// Initialize and its ConnectToServer: NetShiftPeer.Initialize calls
        /// netshift_reset_replication_state, which drops every piece of per-session state. Doing
        /// this at any later point would wipe the state the scenario is built on. Here it lands in
        /// the same phase as the scenario client's own reset - which already runs after
        /// StartServer - and so costs nothing.</para>
        /// </summary>
        private void BringUpSecondClient()
        {
            var (peerInner, ownInner) = MemoryTransport.CreatePair();
            _secondClientPeerInner = peerInner;
            _secondClientInner = ownInner;
            _secondClientInner.SetRemote(_secondClientPeerInner);

            _secondClientGo = new GameObject("SecondClient");
            _secondClient = _secondClientGo.AddComponent<NetShiftClient>();
            _secondClientPrefabs = new ScenarioPrefabRegistry();
            _secondClient.Prefabs = _secondClientPrefabs;
            _secondClient.Initialize(
                _secondClientInner,
                new NetShiftClientConfig { EdgeFilter = null, PlayerId = 8484UL });
            _secondClient.ConnectToServer();
        }

        private void Pump(int ticks)
        {
            for (int i = 0; i < ticks; i++)
            {
                _now += TickSeconds;
                _server.PlaybackTick();
                _client.PlaybackTick();
            }
        }

        /// <summary>
        /// Waits until the server has advanced <paramref name="ticks"/> ticks, letting frames elapse
        /// and letting Unity's OWN FixedUpdate drive the tick clock.
        ///
        /// Two things force this. Remote interpolation is driven from
        /// NetShiftPredictedBehaviour.Update(), so a synchronous PlaybackTick loop never runs it at
        /// all. And the interpolator advances its render clock by Time.deltaTime against a tick
        /// measured in Time.fixedDeltaTime - so ticks have to arrive at the rate fixedDeltaTime
        /// claims they do, exactly as they do in a real game.
        ///
        /// Which is why this must NOT call PlaybackTick. NetShiftPeer is a MonoBehaviour and its
        /// FixedUpdate is already ticking in play mode; calling PlaybackTick on top of it ran the
        /// peers at TWICE the fixed rate. The render clock advanced one tick per fixedDeltaTime
        /// while the server advanced two, so it fell a tick behind per tick, and no rate correction
        /// bounded by ±5% can close a 100% deficit: it slid until it tripped the hard-snap escape
        /// hatch, jumped ~38 ticks, and did it again. THAT is where "interpolation measures worse
        /// than no interpolation" came from - a harness running the world at double speed, not the
        /// interpolator.
        ///
        /// The simulator's clock is moved onto real time here for the same reason: its latency is in
        /// seconds, and a hand-advanced clock ticking at a different rate from the one delivering
        /// packets models a link that does not exist.
        ///
        /// The cost is that these tests take ticks * TickSeconds of real time.
        /// </summary>
        private IEnumerator PumpFrames(int ticks)
        {
            uint start = _server.Tick.CurrentTick;
            float last = Time.unscaledTime;
            float deadline = last + (ticks * TickSeconds * 20f) + 5f;

            while (_server.Tick.CurrentTick - start < (uint)ticks)
            {
                yield return null;

                float t = Time.unscaledTime;
                _now += Mathf.Max(0f, t - last);
                last = t;

                if (t > deadline)
                {
                    Assert.Fail(
                        $"PumpFrames waited for {ticks} ticks and the server advanced " +
                        $"{_server.Tick.CurrentTick - start}. FixedUpdate is not driving the peers, so " +
                        "nothing in this scenario is stepping.");
                }
            }
        }

        /// <summary>Client-side replica of the server entity, or null if it never spawned.</summary>
        private ReplicatedScenarioBehaviour ClientReplica()
        {
            if (!_client.NetShiftEntities.TryGet(_serverEntity.NetShiftEntityId, out var e)) return null;
            return (e as NetShiftEntity)?.GetComponent<ReplicatedScenarioBehaviour>();
        }

        // ------------------------------------------------------------------
        // Guard
        // ------------------------------------------------------------------

        /// <summary>
        /// Guards every scenario in this file, and is the reason the file can exist at all.
        ///
        /// If replication does not reach the client, each test below still runs green while
        /// asserting on an entity that was never there - the exact shape that let
        /// SnapshotBroadcastBenchmarks report 29 bytes over 3600 ticks and still pass.
        /// </summary>
        [Test]
        public void Replication_ActuallyReachesTheClient()
        {
            ConnectWithEntity();

            _serverBehaviour.AuthoritativePosition = new Vector3(7f, 0f, 3f);
            Pump(30);

            // Split the two failure modes apart. "Nothing replicated" is true both when the AOI
            // never produced a visible set and when it did but the snapshot never left the server,
            // and those need completely different fixes.
            var peer = _server.Connections.GetByConnectionId(1);
            Assert.IsTrue(peer.WasEntityVisible(_serverEntity.NetShiftEntityId),
                $"Precondition: the target is inside AoiCloseRange and must be visible to the peer. " +
                $"Peer sees {peer.VisibleEntityCount} entities - the AOI, not the transport, is the problem.");

            var replica = ClientReplica();
            Assert.IsNotNull(replica,
                "The client never spawned the replicated entity. Native snapshots are not reaching the " +
                "managed transport - every scenario in this file would pass while testing nothing.");
            Assert.Greater(replica.RestoreCount, 0,
                "The replica spawned but never received state.");
            Assert.AreEqual(7f, replica.LastRestored.Position.x, 0.05f,
                "Replicated position did not match what the server captured.");
        }

        // ------------------------------------------------------------------
        // Per-entity delta baselines
        // ------------------------------------------------------------------

        /// <summary>
        /// The keyframe cadence the broadcaster used before per-entity baselines: 60 Hz /
        /// SnapshotRate 20. Nothing computes it any more — it is here only to place this test's
        /// far-LOD sends on each of its residues in turn.
        /// </summary>
        private const int FormerKeyframeCadenceTicks = 3;

        /// <summary>
        /// "Far entities at 10 Hz on a 60 Hz server" — and, not coincidentally, a multiple of
        /// <see cref="FormerKeyframeCadenceTicks"/>. That divisibility is the whole repro.
        /// </summary>
        private const int FarLodRate = 6;

        /// <summary>
        /// A far-range LOD entity must keep its settled fields no matter which tick it starts being
        /// throttled on.
        ///
        /// <para><b>The defect.</b> The server carried ONE <c>base_tick</c> per peer and one
        /// <c>is_keyframe</c> bool per packet, so a peer was all-delta or all-keyframe, the keyframe
        /// falling on every tick divisible by the snapshot cadence. A far-range entity is sent every
        /// <see cref="FarLodRate"/> ticks starting from whenever throttling began, so all of its
        /// sends share one residue mod that cadence — and when the LOD rate is a multiple of the
        /// cadence (3, 6, 9: the natural way to say "far entities at 20 or 10 Hz"), two residues out
        /// of three never coincide with a keyframe. Those entities were sent as deltas ONLY, always
        /// against a frame they had not been in, and since the generated decoder starts from
        /// <c>typed = baseline</c>, every field the delta did not carry reverted to whatever the
        /// client's sparse ring held at that slot. Permanently: nothing in the scheme could notice.
        /// </para>
        ///
        /// <para><b>Why one case is not enough.</b> On residue 0 the old code was correct. A single
        /// case would therefore pass or fail depending on which tick the harness happened to reach,
        /// which is the shape of a test that looks green and proves nothing. All three run.</para>
        ///
        /// <para><b>What is asserted.</b> Health, which settles at 42 and is then carried by no
        /// delta at all — that is the field a wrong baseline reverts, and asserting on the moving
        /// position alone would not see it. Position too, against the trajectory evaluated at the
        /// tick the replica actually decoded, because a correct Health with a nonsense Position
        /// would mean the record found the right state and then read it wrong. And the update count,
        /// because an entity that is not actually being throttled would pass both while exercising
        /// the close-range path.</para>
        /// </summary>
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void FarLodEntity_KeepsItsSettledFields_OnEveryResidueOfTheOldKeyframeCadence(int residue)
        {
            ConnectWithEntity();
            _server.ServerConfig.AoiFarRangeLodRate = (uint)FarLodRate;

            var peer = _server.Connections.GetByConnectionId(1);
            uint entityId = _serverEntity.NetShiftEntityId;

            // Close range first, so the entity spawns on the client and the peer holds a baseline
            // for it before throttling starts.
            _serverBehaviour.AuthoritativePosition = new Vector3(3f, 0f, 0f);
            Pump(12);

            var replica = ClientReplica();
            Assert.IsNotNull(replica,
                "The client never spawned the replicated entity, so nothing below is under test.");

            // Cross into far range on a tick of the chosen residue. Sends then land on
            // tick + FarLodRate, tick + 2*FarLodRate, ... and FarLodRate is a multiple of the
            // cadence, so every one of them shares this residue.
            while (_server.Tick.CurrentTick % FormerKeyframeCadenceTicks != (uint)residue) Pump(1);

            // 700 is outside the peer's 500-unit close range and inside its 1000-unit far range at
            // every point of the trajectory below.
            System.Func<uint, Vector3> trajectory = t => new Vector3(700f, 0f, (t % 40) * 2f);
            _serverEntityGo.transform.position = new Vector3(700f, 0f, 0f);
            _serverBehaviour.AuthoritativeTrajectory = trajectory;
            _serverBehaviour.AuthoritativeHealth = 42f;

            // Let the change to Health reach the client, then stop touching it. From here on no
            // delta carries Health, and its value on the client is decided purely by which state
            // each delta was decoded against.
            Pump(FarLodRate * 3);

            int updatesBefore = replica.RestoreCount;
            const int MeasuredTicks = FarLodRate * 10;
            Pump(MeasuredTicks);
            int updates = replica.RestoreCount - updatesBefore;

            Assert.IsTrue(peer.WasEntityVisible(entityId),
                "Precondition: the target must still be visible to the peer at far range. " +
                $"Peer sees {peer.VisibleEntityCount} entities.");

            // Throttling has to be real, or this scenario is just the close-range one.
            Assert.Greater(updates, 0,
                "The far-range entity stopped updating altogether; that is a different bug.");
            Assert.Less(updates, MeasuredTicks / 2,
                $"The entity received {updates} updates in {MeasuredTicks} ticks, i.e. roughly one " +
                "per tick. It is not being LOD-throttled, so this is not exercising the far-range " +
                "baseline path at all.");

            Assert.AreEqual(42f, replica.LastRestored.Health, 0.001f,
                $"residue {residue}: the replica's Health read back as {replica.LastRestored.Health}. " +
                "Health has not changed for many intervals, so no delta carries it — it takes " +
                "whatever the record was decoded against. Reading the spawn value back means the " +
                "delta was encoded against a frame this entity was not in.");

            Vector3 expected = trajectory(replica.LastRestored.Tick);
            Assert.AreEqual(expected.z, replica.LastRestored.Position.z, 0.05f,
                $"residue {residue}: the replica decoded position {replica.LastRestored.Position} " +
                $"for server tick {replica.LastRestored.Tick}, where the server captured {expected}.");
        }

        // ------------------------------------------------------------------
        // The prefab index on the wire is a varint, on both sides of it
        // ------------------------------------------------------------------

        /// <summary>
        /// Two manifest indices that encode to DIFFERENT varint lengths: 1 is a single byte, 200 is
        /// two (0xC8 0x01). That is what gives this test teeth. A reader that assumed any fixed
        /// width is wrong about at least one of them - a fixed byte mis-sizes Barrel's header, a
        /// fixed u16 or u32 mis-sizes Crate's - so no single wrong guess can pass both records.
        ///
        /// 200 rather than 128 so the low byte (0xC8) is not itself a plausible continuation-free
        /// encoding of something smaller, and so a reader that dropped the continuation bit would
        /// come back with 72, not with 200 by luck.
        /// </summary>
        private const uint CrateIndex = 1;
        private const uint BarrelIndex = 200;

        /// <summary>
        /// The keyframe record's prefab id is the prefab's manifest index, written as a LEB128
        /// varint by <c>NetShiftCore/src/core/broadcaster.rs</c> and read back through
        /// <c>MessageHeader.TryReadVarInt</c> by <c>StateReplicator</c>. This is the test that says
        /// the two agree.
        ///
        /// <para>It has to be end to end. The writer is native code and the reader is managed, so
        /// nothing short of a real snapshot crossing the transport exercises the pair - and a
        /// disagreement here is not a localised bug: <c>payload_length</c> covers the spawn header,
        /// so consuming one byte fewer than were written slides the owner id, the controller id and
        /// the START OF THE STATE PAYLOAD for that record, and does it for every keyframe record in
        /// the packet.</para>
        ///
        /// <para>Three things are asserted, and each fails differently:</para>
        /// <list type="bullet">
        /// <item>Both replicas exist. The client registry here is a catalogue, so an index that
        /// arrives mangled misses it and NOTHING spawns - a fixed-u16 read of Crate's 1 asks for
        /// 1 plus the low byte of the owner id.</item>
        /// <item>Each replica carries the index the server stamped.</item>
        /// <item>Each replica decoded ITS OWN position. Both entities are visible to the peer in the
        /// same tick, so their records are consecutive in one packet: the second one decoding to the
        /// right coordinate is what says the first record's length was honoured. Distinct positions
        /// matter - two replicas both reading the first record's state would otherwise agree with
        /// each other and look correct.</item>
        /// </list>
        ///
        /// <para>The last of those is the one a mis-sized header cannot escape. Framing resynchronises
        /// on <c>payload_length</c> at every record boundary, so a wrong header width does NOT
        /// corrupt the next record's start - it corrupts that record's own state window, and only a
        /// per-replica position assertion sees it.</para>
        ///
        /// <para>N = 2 entities, deliberately. A framing disagreement between writer and reader is
        /// visible at the second record; a hundred of them would prove nothing further and cost
        /// wall-clock.</para>
        /// </summary>
        [Test]
        public void Keyframe_CarriesAVarintPrefabIndex_AndTheNextRecordInThePacketStillDecodes()
        {
            uint crateId = CrateIndex;
            uint barrelId = BarrelIndex;

            Assert.Less(crateId, 128u,
                "the first fixture must encode as ONE varint byte, or a fixed-width reader would size both records the same and this test would stop separating them");
            Assert.GreaterOrEqual(barrelId, 128u, "and the second must take TWO");
            Assert.Less(barrelId, 16384u, "two bytes, not three - the assertion above is about the boundary at 128");

            // A catalogue registry, so an index that arrives mangled resolves to no prefab at all
            // rather than being fabricated on demand.
            _clientPrefabs = new ScenarioPrefabRegistry();
            _clientPrefabs.Catalogue[crateId] = "Crate";
            _clientPrefabs.Catalogue[barrelId] = "Barrel";

            ConnectWithEntity(prefabId: crateId);
            _serverBehaviour.AuthoritativePosition = new Vector3(11f, 0f, 0f);

            // The second entity, so a keyframe packet carries two spawn records back to back.
            _secondEntityGo = new GameObject("SecondServerEntity");
            _secondEntityGo.transform.position = Vector3.zero;
            _secondEntity = _secondEntityGo.AddComponent<NetShiftEntity>();
            _secondEntity.PrefabId = barrelId;
            _secondEntity.ServerInitialize(_server);
            _secondBehaviour = _secondEntityGo.AddComponent<ReplicatedScenarioBehaviour>();
            _secondBehaviour.AuthoritativePosition = new Vector3(-23f, 0f, 0f);

            Pump(30);

            // Precondition: both really are in the same peer's visible set, so their records really
            // are in one packet. Without this the test could pass on two single-record packets and
            // say nothing about a record FOLLOWING another.
            var peer = _server.Connections.GetByConnectionId(1);
            Assert.IsTrue(peer.WasEntityVisible(_serverEntity.NetShiftEntityId));
            Assert.IsTrue(peer.WasEntityVisible(_secondEntity.NetShiftEntityId),
                $"Both entities must be visible to the peer in one tick for their records to share a packet. Peer sees {peer.VisibleEntityCount}.");

            var crate = ClientReplica();
            Assert.IsNotNull(crate,
                $"The client never spawned the first entity. Its index is {crateId}, one varint byte; a fixed " +
                "two-byte read would have asked the registry for that plus the low byte of the owner id, which is in no catalogue.");

            Assert.IsTrue(_client.NetShiftEntities.TryGet(_secondEntity.NetShiftEntityId, out var secondReplicaEntity),
                "The client never spawned the SECOND entity, so the record following the first in the packet did not decode.");
            var barrel = (secondReplicaEntity as NetShiftEntity)?.GetComponent<ReplicatedScenarioBehaviour>();
            Assert.IsNotNull(barrel);

            // The indices, intact.
            Assert.AreEqual(crateId, crate.Identity.PrefabId,
                "The prefab index did not survive the round trip intact.");
            Assert.AreEqual(barrelId, secondReplicaEntity.PrefabId,
                "The two-byte index did not survive. A single-byte reader that masked off the continuation bit reports 72 here; " +
                "one that did not happens to read 200 correctly and gives itself away below instead, on the state offset.");

            CollectionAssert.Contains(_clientPrefabs.RequestedIds, crateId,
                "StateReplicator asked the registry for something other than the index the server wrote.");
            CollectionAssert.Contains(_clientPrefabs.RequestedIds, barrelId);

            // Two indices of different varint widths resolved to two DIFFERENT prefabs.
            StringAssert.StartsWith("ClientReplica_Crate", crate.gameObject.name);
            StringAssert.StartsWith("ClientReplica_Barrel", barrel.gameObject.name,
                "both indices resolved to the same prefab - the index is being mangled somewhere on the way through");

            // And each record's STATE decoded from the right offset. If the reader consumed a
            // different number of bytes for the index than were written, the state window opens off
            // by that difference and these are garbage even though the framing resynchronised.
            Assert.Greater(crate.RestoreCount, 0, "the first replica spawned but never received state");
            Assert.Greater(barrel.RestoreCount, 0, "the second replica spawned but never received state");
            Assert.AreEqual(11f, crate.LastRestored.Position.x, 0.05f,
                "First record's state decoded from the wrong offset.");
            Assert.AreEqual(-23f, barrel.LastRestored.Position.x, 0.05f,
                "Second record's state decoded from the wrong offset. This is the two-byte index, so a reader that " +
                "consumed one byte for it opens the state window a byte early here while leaving the first record intact.");
        }

        // ------------------------------------------------------------------
        // The two delta record types, mixed in one packet
        // ------------------------------------------------------------------

        /// <summary>
        /// A snapshot carrying both delta encodings back to back must decode both, and each record
        /// must decode ITS OWN state.
        ///
        /// <para><b>The two types.</b> A delta record either names its own baseline as a LEB128 age
        /// (<c>update_type</c> 0) or carries no baseline field at all (<c>update_type</c> 3),
        /// meaning "my baseline is the frame the packet's ack hint names". The second is what an
        /// entity sent every tick takes, because the newest frame it was in at or before the ack IS
        /// the ack. The first is what everything else takes.</para>
        ///
        /// <para><b>Why the pair has to be in one packet.</b> The two records are different WIDTHS —
        /// one byte of difference between them, before their state payloads. That is exactly the
        /// class of bug <c>Keyframe_CarriesAVarintPrefabIndex_AndTheNextRecordInThePacketStillDecodes</c>
        /// exists for, and for the same reason it cannot be caught by a single-record packet:
        /// framing resynchronises on <c>payload_length</c> at every boundary, so a mis-sized header
        /// does not corrupt the NEXT record's start — it corrupts that record's own state window.
        /// Only a per-replica assertion on decoded values sees it.</para>
        ///
        /// <para><b>What each assertion catches.</b></para>
        /// <list type="bullet">
        /// <item>The native counters say both encodings were actually written during the window. A
        /// packet that turned out to be all one type would make everything below vacuous, and
        /// nothing else here would notice.</item>
        /// <item>Both replicas advanced on the SAME tick at least once, which is what makes "one
        /// packet" a measurement rather than an inference — a peer receives exactly one snapshot per
        /// tick.</item>
        /// <item>Each replica's Health, which has settled and so is carried by no delta at all. A
        /// record decoded against the wrong baseline reads back the other value, or the spawn
        /// value.</item>
        /// <item>Each replica's Position against its own trajectory at the tick it reports. The two
        /// trajectories are hundreds of units apart, so a record that opened its state window at the
        /// wrong offset — the failure a wrong <c>update_type</c> produces — cannot land on a
        /// plausible number by accident.</item>
        /// <item>The far entity really is throttled, or this is two close-range entities and the
        /// varint-carrying type is never exercised.</item>
        /// </list>
        ///
        /// <para>N = 2 entities, deliberately. One of each type is what proves the pair frames; more
        /// would cost wall clock and prove nothing further.</para>
        /// </summary>
        [Test]
        public void Snapshot_MixingBothDeltaTypes_DecodesEachRecordAgainstItsOwnBaseline()
        {
            ConnectWithEntity();
            _server.ServerConfig.AoiFarRangeLodRate = (uint)FarLodRate;

            // Close range: sent every tick, so its baseline is always the acked frame and its record
            // carries no baseline field.
            System.Func<uint, Vector3> nearTrajectory = t => new Vector3(3f, 0f, (t % 40) * 0.5f);
            _serverEntityGo.transform.position = new Vector3(3f, 0f, 0f);
            _serverBehaviour.AuthoritativeTrajectory = nearTrajectory;
            _serverBehaviour.AuthoritativeHealth = 77f;

            // Far range: throttled to one send every FarLodRate ticks, so on the ticks it IS sent
            // its baseline is its own previous send, which predates the ack - the record has to name
            // it. 700 is outside the peer's 500-unit close range and inside its 1000-unit far range
            // across the whole trajectory.
            System.Func<uint, Vector3> farTrajectory = t => new Vector3(700f, 0f, 100f + (t % 40) * 2f);
            _secondEntityGo = new GameObject("FarServerEntity");
            _secondEntityGo.transform.position = new Vector3(700f, 0f, 100f);
            _secondEntity = _secondEntityGo.AddComponent<NetShiftEntity>();
            _secondEntity.ServerInitialize(_server);
            _secondBehaviour = _secondEntityGo.AddComponent<ReplicatedScenarioBehaviour>();
            _secondBehaviour.AuthoritativeTrajectory = farTrajectory;
            _secondBehaviour.AuthoritativeHealth = 42f;

            // Spawn both, let the far one settle onto its throttled cadence, and let both Health
            // values reach the client. From here on no delta carries Health.
            Pump(FarLodRate * 6);

            var near = ClientReplica();
            Assert.IsNotNull(near, "The close-range entity never replicated.");
            Assert.IsTrue(_client.NetShiftEntities.TryGet(_secondEntity.NetShiftEntityId, out var farReplicaEntity),
                "The far-range entity never replicated, so there is no second record to mix.");
            var far = (farReplicaEntity as NetShiftEntity)?.GetComponent<ReplicatedScenarioBehaviour>();
            Assert.IsNotNull(far);

            var peer = _server.Connections.GetByConnectionId(1);
            Assert.IsTrue(peer.WasEntityVisible(_serverEntity.NetShiftEntityId));
            Assert.IsTrue(peer.WasEntityVisible(_secondEntity.NetShiftEntityId),
                $"Both entities must be in the peer's visible set. Peer sees {peer.VisibleEntityCount}.");

            NetShiftCoreNative.QueryDeltaRecordMix(_server.NativeContext, out ulong againstAckBefore, out ulong withAgeBefore);
            int nearBefore = near.RestoreCount;
            int farBefore = far.RestoreCount;

            // Tick by tick, so "both records landed in the same packet" is observed rather than
            // assumed: a peer receives exactly one snapshot per tick, so two replicas that both
            // advance inside one tick were both in it.
            const int MeasuredTicks = FarLodRate * 10;
            int sharedPackets = 0;
            int farUpdates = 0;
            int lastNear = near.RestoreCount;
            int lastFar = far.RestoreCount;
            for (int i = 0; i < MeasuredTicks; i++)
            {
                Pump(1);
                bool nearAdvanced = near.RestoreCount > lastNear;
                bool farAdvanced = far.RestoreCount > lastFar;
                lastNear = near.RestoreCount;
                lastFar = far.RestoreCount;

                if (farAdvanced) farUpdates++;
                if (!nearAdvanced || !farAdvanced) continue;

                sharedPackets++;

                // Asserted on the tick itself, while both replicas hold the state that packet
                // carried. Checking only at the end would let the far entity's value be overwritten
                // by a later, unmixed packet.
                Assert.AreEqual(77f, near.LastRestored.Health, 0.001f,
                    "The close-range replica's settled Health reverted. Its record carries no " +
                    "baseline field, so it was decoded against whatever frame the ack hint named - " +
                    "reading the wrong value here means the hint and the writer's baseline disagree.");
                Assert.AreEqual(42f, far.LastRestored.Health, 0.001f,
                    "The far-range replica's settled Health reverted. Its record names its own " +
                    "baseline; reading 100 back means it was decoded against its spawn state, and " +
                    "reading 77 means it decoded the OTHER record's state window.");

                Vector3 nearExpected = nearTrajectory(near.LastRestored.Tick);
                Vector3 farExpected = farTrajectory(far.LastRestored.Tick);
                Assert.AreEqual(nearExpected.z, near.LastRestored.Position.z, 0.05f,
                    $"The close-range replica decoded {near.LastRestored.Position} for server tick " +
                    $"{near.LastRestored.Tick}, where the server captured {nearExpected}.");
                Assert.AreEqual(farExpected.z, far.LastRestored.Position.z, 0.05f,
                    $"The far-range replica decoded {far.LastRestored.Position} for server tick " +
                    $"{far.LastRestored.Tick}, where the server captured {farExpected}. The two " +
                    "trajectories are 100 units apart in z, so this is a record reading the wrong " +
                    "state window, not a rounding difference.");
                Assert.AreEqual(farExpected.x, far.LastRestored.Position.x, 0.05f,
                    "The far-range replica's x is the close-range entity's. Its state window opened " +
                    "at the wrong offset.");
            }

            NetShiftCoreNative.QueryDeltaRecordMix(_server.NativeContext, out ulong againstAckAfter, out ulong withAgeAfter);
            ulong againstAck = againstAckAfter - againstAckBefore;
            ulong withAge = withAgeAfter - withAgeBefore;

            Assert.Greater(near.RestoreCount, nearBefore, "The close-range replica stopped updating.");
            Assert.Greater(far.RestoreCount, farBefore, "The far-range replica stopped updating.");

            Assert.Greater(sharedPackets, 0,
                "No snapshot ever carried both records, so nothing above says anything about one " +
                "record following another of a different width.");

            Assert.Less(farUpdates, MeasuredTicks / 2,
                $"The far entity took {farUpdates} updates in {MeasuredTicks} ticks, i.e. roughly " +
                "one per tick. It is not being LOD-throttled, so both records are the same type " +
                "and this scenario is not mixing anything.");

            Assert.Greater(againstAck, 0UL,
                "The native packer wrote no baseline-free delta records at all during the window. " +
                "Every record named its own baseline, so the no-varint type is not being reached " +
                "and the byte saving it exists for is not happening.");
            Assert.Greater(withAge, 0UL,
                "The native packer wrote no baseline-naming delta records at all, so the throttled " +
                "entity was being encoded with the no-varint type - which claims a baseline it was " +
                "never sent in. That is the reversion defect, silently.");
        }

        // ------------------------------------------------------------------
        // Unchanged -> emit nothing, through the real generator and the real packer
        // ------------------------------------------------------------------

        /// <summary>
        /// A world in which nothing changes must cost nothing on the wire.
        ///
        /// <para><b>Why this exists as a PlayMode test when the packer already has one.</b> The
        /// native side's <c>a_static_world_costs_zero_bytes_and_zero_codec_calls</c> proves the
        /// packer elides, but it hands the packer a Rust codec and a <c>LastChangeTick</c> the
        /// harness computed. Everything BETWEEN those two - the generator emitting
        /// <c>HasChanged_*</c>, the registry holding it, <c>GetOrCaptureServerState</c> calling it,
        /// and <c>FfiEntityStateHistoryInfo.LastChangeTick</c> carrying the answer across the
        /// boundary - is untested by it. If any link were missing the packer would simply never
        /// find a pair dormant, every existing test would stay green, and the whole saving would be
        /// silently absent. That is this codebase's signature defect, so it gets its own
        /// assertion.</para>
        ///
        /// <para>Zero bytes, not "fewer bytes". Before this, a settled world cost a nine-byte record
        /// header plus a change mask per entity per tick forever, because the generated encoder
        /// wrote its mask unconditionally and so the packer could never tell an empty delta from a
        /// full one.</para>
        /// </summary>
        [Test]
        public void StaticWorld_CostsNothingOnTheWire_AndSkipsTheCodecEntirely()
        {
            // The generator has to have emitted and registered the change detector at all. Asserted
            // first and separately, because a null one degrades to "always changed" - correct, and
            // completely silent.
            var hasChanged = NetShiftStateSerializerRegistry.Cache<ReplicatedScenarioState>.HasChanged;
            Assert.IsNotNull(hasChanged,
                "The generator did not register HasChanged for this state type. Nothing would ever " +
                "be found dormant and the saving below would be absent with no test failing.");

            var a = new ReplicatedScenarioState { Tick = 5, Position = new Vector3(1f, 2f, 3f), Health = 50f };
            var b = a;
            Assert.IsFalse(hasChanged(ref a, ref b), "Identical states must not report a change.");
            b.Tick = 900;
            Assert.IsFalse(hasChanged(ref a, ref b),
                "IStateData.Tick is excluded from the wire, so it must not count as a change - it " +
                "differs on every single capture, and counting it would make dormancy unreachable.");
            b.Health = 51f;
            Assert.IsTrue(hasChanged(ref a, ref b), "A replicated field that moved must report a change.");

            ConnectWithEntity();
            _serverBehaviour.AuthoritativePosition = new Vector3(4f, 0f, 0f);
            _serverBehaviour.AuthoritativeHealth = 63f;
            Pump(40);
            Assert.IsNotNull(ClientReplica(), "The entity never replicated, so nothing below is under test.");

            // Nothing is touched from here on. Give the peer a few more ticks to ack what it has,
            // then measure a window in which the world is provably settled.
            Pump(20);

            NetShiftCoreNative.QueryPolicyCounters(_server.NativeContext, out ulong dormantBefore, out _, out _);
            long bytesBefore = _server.Stats.TotalBytesSent;
            const int SettledTicks = 60;
            Pump(SettledTicks);
            NetShiftCoreNative.QueryPolicyCounters(_server.NativeContext, out ulong dormantAfter, out ulong elidedAfter, out _);
            long bytesSent = _server.Stats.TotalBytesSent - bytesBefore;

            Assert.AreEqual(0L, bytesSent,
                $"The server sent {bytesSent} bytes over {SettledTicks} ticks with nothing changing. " +
                "A settled world must cost zero - not a smaller record, and not a snapshot header " +
                "wrapping no records.");
            Assert.Greater(dormantAfter, dormantBefore,
                "No (peer, entity) pair was found dormant, so the zero above came from somewhere " +
                "other than the change-tick test - most likely the entity never being visible at " +
                "all, which would make this assertion vacuous.");

            // And it wakes on the tick it changes, with no polling interval to wait out.
            _serverBehaviour.AuthoritativeHealth = 64f;
            long wakeBefore = _server.Stats.TotalBytesSent;
            Pump(2);
            Assert.Greater(_server.Stats.TotalBytesSent, wakeBefore,
                "A dormant entity did not wake on the tick its state changed.");
        }

        // ------------------------------------------------------------------
        // Ack-gated despawn under loss
        // ------------------------------------------------------------------

        /// <summary>
        /// Despawns ride inside the snapshot as update_type 2 rather than as their own reliable
        /// message, because the snapshot stream is the only thing ordered against entity state - a
        /// reliable despawn racing an in-flight unreliable keyframe would resurrect the entity as a
        /// ghost. That makes the despawn itself unreliable, so it is re-emitted every snapshot until
        /// the peer acknowledges one at or after the tick it was first sent on.
        ///
        /// With no loss a single snapshot carries it. This drops 60% of traffic, so the re-emit is
        /// what has to land it.
        /// </summary>
        [Test]
        public void AckGatedDespawn_SurvivesHeavyLoss()
        {
            ConnectWithEntity(latencyMs: 20f, lossPercent: 0f, seed: 31);

            _serverBehaviour.AuthoritativePosition = Vector3.zero;
            Pump(30);
            Assert.IsNotNull(ClientReplica(), "Entity never replicated, so its despawn proves nothing.");

            var peer = _server.Connections.GetByConnectionId(1);

            // Now make the link bad, and remove the entity server-side.
            _simulator.PacketLossPercent = 60f;
            uint entityId = _serverEntity.NetShiftEntityId;
            _server.NetShiftEntities.Unregister(entityId);
            peer.ObserverEntityIds.Remove(entityId);
            GameObject.DestroyImmediate(_serverEntityGo);
            _serverEntityGo = null;

            Pump(120);

            Assert.IsFalse(peer.HasPendingDespawn(entityId),
                "The despawn is still queued after 120 ticks at 60% loss. It is either not being " +
                "re-emitted, or the acknowledgement is never clearing it.");
            Assert.IsFalse(_client.NetShiftEntities.Exists(entityId),
                "The client still holds the entity - the despawn record never arrived, leaving a ghost.");
        }

        // ------------------------------------------------------------------
        // Which peer a despawn tears down on, and the optional prefab registry
        // ------------------------------------------------------------------

        /// <summary>
        /// One varint byte, and non-zero: 0 is what a NetShiftEntity carries when it was never
        /// stamped by the prefab scanner, so a pool return charged with 0 would not be
        /// distinguishable from an unstamped entity's.
        /// </summary>
        private const uint DespawnScenarioPrefabId = 7u;

        /// <summary>
        /// A despawn must tear the entity down on the peer that OWNS it, not on whichever client
        /// happened to initialize last.
        ///
        /// <para><b>The defect.</b> ClientDespawn resolved its peer through the
        /// NetShiftClient.Instance static. That static is reassigned by every Initialize, so with
        /// two clients live in one process - host+client, or a multi-client test - it names the
        /// wrong one for an entity belonging to the other. The unregister then ran against a
        /// registry that does not hold the entity, which is a silent no-op, and the pool return
        /// replenished a pool the replica never came from. The entity the server asked to despawn
        /// stayed registered on its real owner permanently: a ghost, on the live replication path,
        /// since StateReplicator calls this for every update_type 2 record.
        /// NetShiftEntity.OnDestroy was fixed for exactly this and ClientDespawn was not.</para>
        ///
        /// <para><b>Two clients, not two hundred.</b> The static holds exactly one peer, so a
        /// second one is all it takes to make it name the wrong peer for the first. The second
        /// client is inert - never pumped, transport wired to nothing - so the only variable this
        /// scenario adds over <see cref="AckGatedDespawn_SurvivesHeavyLoss"/> is which client owns
        /// the static.</para>
        ///
        /// <para><b>Both halves of the damage are asserted</b>, because they fail independently: an
        /// unregister aimed at the wrong registry leaves a ghost, and a pool return aimed at the
        /// wrong registry corrupts a pool. A fix that resolved only one would still pass the other.
        /// The pool assertions are two-sided for the same reason - "the right pool got it" and "the
        /// wrong pool did not" are different claims, and only the second one catches a
        /// double-return.</para>
        /// </summary>
        [Test]
        public void Despawn_TearsDownOnTheOwningClient_NotWhicheverInitializedLast()
        {
            ConnectWithEntity(seed: 31, prefabId: DespawnScenarioPrefabId, secondClient: true);

            _serverBehaviour.AuthoritativePosition = Vector3.zero;
            Pump(30);

            var replica = ClientReplica();
            Assert.IsNotNull(replica, "Entity never replicated, so its despawn proves nothing.");

            // The premise. Without every part of it this is an ordinary single-client despawn and
            // the defect has no way to express itself.
            Assert.AreEqual(_secondClient, NetShiftClient.Instance,
                "Test premise: the client that initialized LAST must own the static singleton.");
            Assert.AreNotEqual(_client, NetShiftClient.Instance,
                "Test premise: the entity under test must belong to the client that did NOT initialize last.");
            Assert.AreEqual(_client, replica.Identity.Peer,
                "Test premise: the replica's own Peer is the scenario client, so Peer and the singleton disagree.");

            var peer = _server.Connections.GetByConnectionId(1);
            uint entityId = _serverEntity.NetShiftEntityId;

            _server.NetShiftEntities.Unregister(entityId);
            peer.ObserverEntityIds.Remove(entityId);
            GameObject.DestroyImmediate(_serverEntityGo);
            _serverEntityGo = null;

            Pump(60);

            // Precondition, not a discriminator: it passes either way, because the client's ack is
            // published from LastSnapshotTick regardless of what the record loop did with the
            // despawn. It is here to separate "the server never sent it" from "the client
            // mishandled it" - without it every assertion below could pass on a client that simply
            // never heard anything.
            Assert.IsFalse(peer.HasPendingDespawn(entityId),
                "The despawn never cleared server-side, so it was not delivered and nothing below is " +
                "testing what the client did with it.");

            Assert.IsFalse(_client.NetShiftEntities.Exists(entityId),
                "The entity is still registered on its OWN client. The despawn unregistered it from " +
                "NetShiftClient.Instance - the other client - which never held it, so the unregister was " +
                "a silent no-op and this replica is now a permanent ghost.");

            CollectionAssert.Contains(_clientPrefabs.ReturnedIds, DespawnScenarioPrefabId,
                "The replica was never returned to the pool of the client it actually belongs to.");
            CollectionAssert.DoesNotContain(_secondClientPrefabs.ReturnedIds, DespawnScenarioPrefabId,
                "The replica was returned to the OTHER client's pool, replenishing a pool it never came " +
                "from with an instance that peer has no claim on.");
        }

        /// <summary>
        /// A despawn arriving at a client with no prefab registry must not throw out of the
        /// snapshot handler.
        ///
        /// <para><b>The contract.</b> NetShiftClient.Initialize deliberately tolerates a null
        /// Prefabs registry - it warns ("Replicated spawn requests will fail") and carries on.
        /// StateReplicator's spawn branch was hardened to honour that, with a comment explaining
        /// what happens when it is not: an NRE raised inside a handler leaves through
        /// MessageRouter, which suppresses repeat exceptions per message type, so one missing
        /// registry silently discards the remainder of every snapshot packet and says so exactly
        /// once. ClientDespawn still dereferenced Prefabs unconditionally, so an update_type 2
        /// record put a registry-less client into precisely that state.</para>
        ///
        /// <para><b>Why the entity is registered by hand.</b> A client with no registry cannot
        /// spawn a replica - the spawn branch honours the same contract and skips - so the only way
        /// to have one to despawn is to register it the way ClientInitialize does on the real spawn
        /// path. The despawn itself is fully live: the server drops the entity, the record rides a
        /// real snapshot, and StateReplicator dispatches it.</para>
        ///
        /// <para><b>What discriminates.</b> Not the registry state: the unregister runs BEFORE the
        /// dereference, so the entity is gone from the client either way. The difference is
        /// entirely whether an exception escaped the handler, which is observable only through
        /// MessageRouter.OnHandlerException - and which took the rest of that packet's records with
        /// it. So the registry assertion is the vacuity guard (it proves ClientDespawn ran at all,
        /// without which "no exception" would be true of a client that never received anything) and
        /// the captured-exception list is the assertion.</para>
        /// </summary>
        [Test]
        public void Despawn_OnAClientWithNoPrefabRegistry_DoesNotThrowOutOfTheSnapshotHandler()
        {
            ConnectWithEntity(seed: 31, prefabId: DespawnScenarioPrefabId, nullClientPrefabs: true);

            Assert.IsNull(_client.Prefabs,
                "Test premise: this client must have no prefab registry at all.");

            uint entityId = _serverEntity.NetShiftEntityId;

            // NetShiftEntity first and the behaviour second, mirroring ScenarioPrefabRegistry.GetPooled:
            // NetShiftPredictedBehaviour.Awake resolves Identity from the NetShiftEntity on its own
            // GameObject and AddComponent runs Awake synchronously.
            _handRegisteredReplicaGo = new GameObject("HandRegisteredReplica");
            var replicaIdentity = _handRegisteredReplicaGo.AddComponent<NetShiftEntity>();
            replicaIdentity.PrefabId = DespawnScenarioPrefabId;
            _handRegisteredReplicaGo.AddComponent<ReplicatedScenarioBehaviour>();
            replicaIdentity.ClientInitialize(_client, entityId, 0);

            Assert.IsTrue(_client.NetShiftEntities.Exists(entityId),
                "Test premise: the client must hold the entity before the despawn can do anything to it.");

            // MessageRouter swallows handler exceptions and raises this instead, so an NRE inside
            // ClientDespawn is invisible from the outside except here.
            var handlerExceptions = new List<string>();
            _client.Router.OnHandlerException += (type, ex) => handlerExceptions.Add($"{type}: {ex.GetType().Name}: {ex.Message}");

            // The router also logs that exception as an error, and an unlogged-error failure would
            // fail this test before its own assertions ran - reporting Unity's generic "unexpected
            // log message" instead of the diagnosis below.
            LogAssert.ignoreFailingMessages = true;
            try
            {
                var peer = _server.Connections.GetByConnectionId(1);
                _server.NetShiftEntities.Unregister(entityId);
                peer.ObserverEntityIds.Remove(entityId);
                GameObject.DestroyImmediate(_serverEntityGo);
                _serverEntityGo = null;

                Pump(60);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            // Vacuity guard, and it must come first: unregistering client-side is something only
            // ClientDespawn does in this scenario, so this failing means the record never arrived
            // and the assertion below would have been true of a client that did nothing at all.
            Assert.IsFalse(_client.NetShiftEntities.Exists(entityId),
                "The despawn record never reached the client, so this scenario never exercised ClientDespawn " +
                "and proves nothing about what it does with a null registry.");

            CollectionAssert.IsEmpty(handlerExceptions,
                "An exception escaped the snapshot handler. ClientDespawn dereferenced the null Prefabs " +
                "registry that NetShiftClient.Initialize promises to tolerate; MessageRouter caught it, " +
                "suppressed every repeat for this message type, and discarded the rest of that packet's " +
                "records. Unregistering without returning to a pool is correct when there is no pool.");
        }

        // ------------------------------------------------------------------
        // Remote interpolation
        // ------------------------------------------------------------------

        /// <summary>
        /// Largest fraction of one lattice interval that uniform Catmull-Rom can render BEHIND the
        /// samples it is blending, for monotone motion.
        ///
        /// <para>It is 2/27, it is exact, and it is not a tolerance. Over control points
        /// (0, 0, 0, d) - three stationary samples then a first moving one - the basis collapses to
        /// 0.5*(-d*t^2 + d*t^3), which bottoms out at -2d/27 at t = 2/3. Every other arrangement of
        /// four monotone non-decreasing samples dips less: putting travel into the earlier gaps
        /// raises the curve, and at constant velocity the spline is the straight line exactly. So
        /// the worst backwards excursion a correct interpolator can produce is this times one
        /// interval of travel.</para>
        ///
        /// <para><c>Catmull_UndershootsBelowItsControlPoints_AtAVelocityStep</c> asserts the number
        /// against the shipped basis, so if the basis is ever changed this constant stops being
        /// right and that test says so first.</para>
        /// </summary>
        private const float CatmullUndershootPerInterval = 2f / 27f;

        /// <summary>
        /// With [NetShiftInterpolate] on Position and InterpolateRemoteEntities on, a remote entity
        /// tracking a monotonically advancing server position must not move backwards by more than
        /// the interpolator it is running can account for, even when snapshots arrive late and out
        /// of order.
        ///
        /// <para><b>What the failure is.</b> Interpolating toward a snapshot older than the one
        /// already rendered snaps the entity back by something on the order of a whole snapshot
        /// interval of travel - here 0.5 world units or more. That is what the render-timeline delay
        /// exists to prevent and what this test is for.</para>
        ///
        /// <para><b>What it is not.</b> Uniform Catmull-Rom is not convex-hull-preserving, so on the
        /// top rung the entity legitimately dips below the pair it is blending at a velocity
        /// discontinuity - the step from standing still to moving. This test asserted a flat
        /// -0.001 for both, and was 50/50 flaky for it: whether the render clock happened to sample
        /// the dip inside the 60-step window is a matter of frame phase. The failing frame was
        /// caught with the control points in hand -
        /// <c>p = (0, 0, 0, 0.5), t = 0.5177, rung = CatmullRom, rendered x = -0.03231792</c> - and
        /// <c>NetShiftInterpolationMath.CatmullRom(0, 0, 0, 0.5, 0.5177)</c> reproduces that to the
        /// last bit. All four control points were genuine distinct received ticks (59-62, span 1),
        /// the render clock was at 60.5, and the analytic floor for that window is
        /// <c>-2(0.5)/27 = -0.037037</c>. It was the spline, drawn correctly.</para>
        ///
        /// <para>So the bound is per rung. Lerp and Hold ARE hull-preserving: over non-decreasing
        /// samples they cannot leave the pair they blend, and they carry no spline allowance at all,
        /// only the float noise the test always had. Catmull-Rom gets its own analytic excursion and
        /// not one unit more.</para>
        ///
        /// <para><b>Both ends of the comparison carry an allowance, and they have to.</b> The
        /// excursion is signed: the same 2/27 that dips below the pair when motion STARTS overshoots
        /// above it when motion STOPS - CatmullRom(0, d, d, d) peaks exactly +2d/27 over p2. The
        /// high-water mark is therefore itself allowed to sit up to one excursion above the curve,
        /// and comparing a later honest frame against an inflated mark would read as backwards
        /// motion. That is reachable here without the server ever decelerating: PumpFrames(1) waits
        /// for at least one tick, so when two ticks land in one frame they capture the same
        /// authoritative position, and the repeated sample is a stall in the lattice
        /// (CatmullRom(0, 0.5, 0.5, 1.0) peaks +0.024 over p2). Charging the excursion to whichever
        /// end produced it is what makes this an error bar rather than a fudge factor.</para>
        ///
        /// <para>The separation stays wide: 0.075 at its widest against the 0.5-plus a stale
        /// snapshot costs. Sabotaging the render clock to step back two ticks - the defect in the
        /// paragraph above, injected - trips this at 1.164 against an allowance of 0.038.</para>
        /// </summary>
        [UnityTest]
        public IEnumerator RemoteInterpolation_NeverMovesBackwards_UnderJitter([Values(37, 38, 39, 41, 43)] int probeSeed)
        {
            ConnectWithEntity(latencyMs: 50f, lossPercent: 0f, jitterMs: 40f, seed: probeSeed, interpolate: true);

            var replica = ClientReplica();
            Assert.IsNotNull(replica, "Entity never replicated.");
            replica.InterpolateRemoteEntities = true;

            // World units the server advances the target per tick. The spline's undershoot is a
            // fraction of one LATTICE interval, which is this times the control-point span the
            // client actually drew on - a span wider than 1 means it stepped over a hole left by a
            // dropped or reordered snapshot, and its curve is correspondingly wider too.
            const float PerTick = 0.5f;

            // Float noise on a hull-preserving blend, unchanged. Not a spline allowance.
            const float Noise = 0.001f;

            // How far off the pair it is blending the rung that drew a frame is allowed to be.
            // Zero for the hull-preserving rungs; the analytic excursion for the spline, scaled to
            // the lattice that frame was actually drawn on.
            System.Func<NetShiftInterpolationRung, uint, float> excursion = (rung, span) =>
                rung == NetShiftInterpolationRung.CatmullRom
                    ? CatmullUndershootPerInterval * PerTick * Mathf.Max(1f, span)
                    : 0f;

            float highWater = float.MinValue;
            var highWaterRung = NetShiftInterpolationRung.None;
            uint highWaterSpan = 0;
            float worstRegression = 0f;
            string worstDetail = "none";

            for (int i = 0; i < 60; i++)
            {
                _serverBehaviour.AuthoritativePosition = new Vector3(i * PerTick, 0f, 0f);
                yield return PumpFrames(1);

                float x = replica.LastRestored.Position.x;
                Assert.IsFalse(float.IsNaN(x), $"Interpolated position became NaN at step {i}.");

                var rung = replica.LastInterpolationRung;
                uint span = replica.LastControlPointSpanTicks;

                float here = excursion(rung, span);
                float there = excursion(highWaterRung, highWaterSpan);
                float allowed = Noise + here + there;

                float regression = highWater == float.MinValue ? 0f : highWater - x;
                if (regression > worstRegression)
                {
                    worstRegression = regression;
                    worstDetail =
                        $"{regression:F5} at step {i} (x={x}, high water {highWater} set on the " +
                        $"{highWaterRung} rung, drawn on the {rung} rung at span {span}, allowance {allowed:F5})";
                }

                Assert.LessOrEqual(regression, allowed,
                    $"Remote entity moved backwards at step {i}: {x} after {highWater}. This frame was drawn " +
                    $"on the {rung} rung at a control-point span of {span} ticks (excursion {here:F5}); the " +
                    $"high water mark was set on the {highWaterRung} rung at span {highWaterSpan} " +
                    $"(excursion {there:F5}). The regression is larger than both blends together can " +
                    "account for, so a snapshot older than the one already rendered was applied.");

                if (x > highWater) { highWater = x; highWaterRung = rung; highWaterSpan = span; }
            }

            // Left visible rather than only checked. The spline dip is real and lands inside this
            // window about half the time; a run that reports zero is a run where the render clock
            // stepped over it, not a run where it cannot happen.
            UnityEngine.Debug.Log(
                $"[interp] worst backwards excursion: {worstDetail}. Catmull-Rom's analytic floor at " +
                $"span 1 is {CatmullUndershootPerInterval * PerTick:F5}; a stale snapshot would cost " +
                $"{PerTick} or more.");

            Assert.Greater(highWater, 0f, "The remote entity never moved at all - nothing was interpolated.");
        }

        /// <summary>
        /// The client must blend on the SAME control-point lattice the server rewinds hitboxes on.
        ///
        /// <para>The server anchors at multiples of <c>ticksPerSnapshot</c> and holds every tick, so
        /// its spacing is that stride, always. The client places control points where it has data,
        /// so its spacing is whatever gap its received snapshots leave - and a hole widens the
        /// bracket to step over it. The two curves then part company at first order in the lattice
        /// interval, because the Catmull tangent at p1 is <c>(p2 - p0)/2</c> and unequal spacing
        /// mis-scales it rather than merely approximating it. <c>lag_comp.rs</c> states the contract
        /// and <c>NetShiftCore/examples/lattice_divergence.rs</c> measures the cost: at a throttled
        /// stride across a velocity discontinuity it reaches 1.1 ticks of travel, about a player
        /// capsule's width at 10 m/s and 60 Hz. That is hit registration, not smoothness - the
        /// server judges the shot against a curve the player never saw.</para>
        ///
        /// <para><b>Nothing is lost here.</b> Loss is zero and jitter is 40 ms against 50 ms of
        /// latency, so every snapshot arrives - some out of order. A widened bracket in this
        /// scenario is therefore not the link failing to deliver, it is the client discarding what
        /// the link delivered, which is what <c>StateReplicator.HandleStateSnapshot</c> used to do
        /// to anything behind the newest tick. The render clock sits
        /// <c>RenderDelayBehindSnapshotTicks</c> back precisely so reordering has somewhere to
        /// land.</para>
        ///
        /// <para>Non-vacuity is the whole difficulty: "the span was never wide" is worthless from a
        /// run where nothing arrived out of order, so this asserts that reordering actually happened
        /// as well as that the lattice held.</para>
        ///
        /// <para><b>The settle phase is not padding, and it is not a tuned constant.</b> The fixture
        /// spends real time in setup — GameObjects, the native core, the first codec calls — and
        /// Unity answers the first frame that elapses afterwards by running FixedUpdate as many
        /// times as it takes to catch up. Measured here that is ~17 ticks in one frame: the server
        /// reaches tick 61 while the simulator's clock, which only advances inside Pump/PumpFrames,
        /// has not moved, so that burst of snapshots is queued against one arrival time and the link
        /// delivers almost none of it. An unsettled run starts with the client holding tick 44
        /// against a server at 61 and then jumping straight to 62 — a 17-tick hole of snapshots that
        /// <b>never arrived</b>, with <c>LateSnapshotsDiscarded</c> at 0 throughout, i.e. the exact
        /// opposite of the defect under test. Measuring across it would be measuring how long the
        /// fixture took to start. So this waits on a stated condition — the delivery backlog has
        /// drained to within one link round trip, and the render clock has walked past the hole it
        /// left — and fails if that never happens rather than quietly measuring a transient.</para>
        /// </summary>
        [UnityTest]
        public IEnumerator RemoteInterpolation_StaysOnTheServersLattice_UnderJitter()
        {
            ConnectWithEntity(latencyMs: 50f, lossPercent: 0f, jitterMs: 40f, seed: 37, interpolate: true);

            uint stride = (uint)_server.ServerConfig.TicksPerSnapshot();
            var replica = ClientReplica();
            Assert.IsNotNull(replica, "Entity never replicated.");
            replica.InterpolateRemoteEntities = true;

            // 50 ms of latency plus up to 40 ms of jitter is 90 ms, which at 60 Hz is 5.4 ticks. A
            // client further behind than that is behind because of the start-up burst, not because
            // of the link this scenario configured.
            const uint SettledBacklogTicks = 6;
            const int MaxSettleFrames = 240;             // 4 s at 60 Hz

            int step = 0;
            int settleFrames = 0;
            bool settled = false;
            while (settleFrames < MaxSettleFrames)
            {
                _serverBehaviour.AuthoritativePosition = new Vector3(step++ * 0.5f, 0f, 0f);
                yield return PumpFrames(1);
                settleFrames++;

                uint behind = _server.Tick.CurrentTick - _client.LatestServerTickReceived;
                if (behind <= SettledBacklogTicks && replica.LastControlPointSpanTicks == stride)
                {
                    settled = true;
                    break;
                }
            }

            Assert.IsTrue(settled,
                $"The scenario never reached steady state in {MaxSettleFrames} frames: the client " +
                $"is {_server.Tick.CurrentTick - _client.LatestServerTickReceived} ticks behind the " +
                $"server and blending across {replica.LastControlPointSpanTicks} ticks. On a link " +
                "with no loss and 90 ms of worst-case delay it should settle in well under a " +
                "second, so something is wrong with the stream itself and the measurement below " +
                "would be meaningless.");

            uint widestSpan = 0;
            int widestAtStep = -1;
            var widestRung = NetShiftInterpolationRung.None;
            int blendedFrames = 0;

            for (int i = 0; i < 60; i++)
            {
                _serverBehaviour.AuthoritativePosition = new Vector3(step++ * 0.5f, 0f, 0f);
                yield return PumpFrames(1);

                uint span = replica.LastControlPointSpanTicks;
                if (span == 0) continue;                    // Hold, or nothing drawn: no bracket
                blendedFrames++;

                if (span > widestSpan)
                {
                    widestSpan = span;
                    widestAtStep = i;
                    widestRung = replica.LastInterpolationRung;
                }
            }

            Assert.Greater(blendedFrames, 20,
                $"Only {blendedFrames} of 60 frames blended at all, so there is barely a lattice to " +
                "make a claim about. The scenario is not exercising the interpolator.");

            // Reordering happened AT ALL - counted whether the client kept the snapshot or threw it
            // away, because this guard is about the LINK, not about the client. Counting only the
            // ones it kept would make the guard fire first if the fix below were ever reverted, and
            // report "the scenario stopped reordering" for a run that reordered constantly and
            // discarded every one of them.
            int reordered = _client.LateSnapshotsApplied + _client.LateSnapshotsDiscarded;
            Assert.Greater(reordered, 0,
                "No snapshot arrived out of order across the whole run, so a narrow span here says " +
                "nothing about what happens when one does. 40 ms of jitter against a 50 ms link " +
                "should reorder repeatedly - if it stopped doing so, this test has gone vacuous and " +
                "the scenario needs re-tuning, not the assertion below.");

            Assert.AreEqual(stride, widestSpan,
                $"{reordered} snapshot(s) arrived out of order and the client applied " +
                $"{_client.LateSnapshotsApplied} of them. It drew on a {widestSpan}-tick " +
                $"control-point lattice at step {widestAtStep} (on the {widestRung} rung) while the " +
                $"server rewinds on a {stride}-tick one. Nothing was lost in this scenario, so that " +
                "hole was manufactured by the client discarding a snapshot it had already received. " +
                "The server then resolves shots against a curve the player never saw. Widening this " +
                "bound hides the divergence instead of removing it - see " +
                "NetShiftCore/examples/lattice_divergence.rs for what it costs.");

            // The direct form of the claim, and the one that does not depend on the render clock
            // being anywhere in particular: nothing the link delivered was thrown away. Before
            // reordered snapshots were applied this was every one of them.
            Assert.AreEqual(0, _client.LateSnapshotsDiscarded,
                $"The client discarded {_client.LateSnapshotsDiscarded} snapshot(s) on a link with " +
                "zero loss. Every one of those is a control point the server's hitbox history holds " +
                "and the client's lattice does not.");
        }

        /// <summary>
        /// When the snapshot buffer runs dry the entity must hold the last real snapshot rather than
        /// extrapolating past it. Extrapolation off the end of the buffer is how a stalled remote
        /// entity slides through walls: the position keeps advancing on evidence that stopped
        /// arriving.
        /// </summary>
        [UnityTest]
        public IEnumerator RemoteInterpolation_HoldsLastSnapshot_WhenBufferRunsDry()
        {
            ConnectWithEntity(latencyMs: 20f, lossPercent: 0f, seed: 41, interpolate: true);

            var replica = ClientReplica();
            Assert.IsNotNull(replica, "Entity never replicated.");
            replica.InterpolateRemoteEntities = true;

            for (int i = 0; i < 40; i++)
            {
                _serverBehaviour.AuthoritativePosition = new Vector3(i * 0.25f, 0f, 0f);
                yield return PumpFrames(1);
            }

            float lastServerX = _serverBehaviour.AuthoritativePosition.x;

            // Total blackout: the client receives nothing further.
            _simulator.PacketLossPercent = 100f;

            // Some residual motion here is correct, not extrapolation. The render timeline sits
            // RenderDelayBehindSnapshotTicks behind the newest snapshot, so when snapshots stop it keeps
            // advancing until it reaches the newest one it already holds - it is consuming the
            // buffered delay. What must not happen is that continuing forever, or going past the
            // last real snapshot.
            yield return PumpFrames(40);
            float firstWindow = replica.LastRestored.Position.x;

            yield return PumpFrames(40);
            float secondWindow = replica.LastRestored.Position.x;

            // The approach is asymptotic, not an abrupt stop: the render clock eases onto the newest
            // snapshot it holds. So the test is that motion DECAYS and never overshoots, rather than
            // exact equality between two windows - which the easing tail fails for a reason that is
            // not extrapolation.
            float firstDrift = Mathf.Abs(firstWindow - lastServerX);
            float secondDrift = Mathf.Abs(secondWindow - lastServerX);

            Assert.LessOrEqual(secondDrift, firstDrift + 1e-4f,
                $"Distance to the last real snapshot grew from {firstDrift} to {secondDrift} across two " +
                "windows with nothing arriving. The entity is diverging, not settling.");
            Assert.Less(secondDrift, 0.05f,
                $"The remote entity settled {secondDrift} away from the last position the server actually " +
                $"sent ({lastServerX}), after 80 ticks of total blackout. It is not coming to rest on its " +
                "newest evidence.");
            Assert.LessOrEqual(secondWindow, lastServerX + 1e-3f,
                $"The remote entity reached {secondWindow}, past the last position the server sent " +
                $"({lastServerX}). It extrapolated beyond its newest evidence.");
        }

        // ------------------------------------------------------------------
        // Throttle paired with interpolation
        // ------------------------------------------------------------------

        /// <summary>
        /// ThrottleSendsToSnapshotRate and remote interpolation are both opt-in specifically because
        /// throttling without an interpolator makes remote motion step visibly - NetShiftServer says
        /// so in-code. This asserts that claim directly by running the same scenario twice and
        /// comparing, rather than against a hand-picked smoothness bound that would need retuning
        /// every time SnapshotRate or the tick rate moved.
        ///
        /// It measured the OPPOSITE for two gates - ~1.16 largest single-frame move with the
        /// interpolator against ~0.40 without it - and said so rather than widening its bound until
        /// it passed. Both causes are now fixed and the assertion is the real one:
        ///
        /// * The harness pumped ticks at a hardcoded 0.02s against a project running fixedDeltaTime
        ///   0.0167, so the render clock advanced 20% faster than snapshots arrived (see
        ///   <see cref="TickSeconds"/>).
        /// * The resync band was RenderDelayBehindSnapshotTicks + 1 = 3 ticks, narrower than the staircase a
        ///   throttled sender's target advances in, so the hard snap fired continuously.
        ///
        /// Every bound below is expressed against the scenario's own motion rate and the server's own
        /// ticksPerSnapshot, so retuning SnapshotRate or the tick rate does not require retuning the
        /// test.
        /// </summary>
        [UnityTest]
        public IEnumerator SnapshotRateThrottle_IsSmootherWithInterpolationThanWithout()
        {
            float withoutInterp = 0f, withInterp = 0f;
            float travelledWith = 0f;
            int ticksPerSnapshot = 1;

            // How far the server moves the entity per tick. Every bound below is a multiple of it.
            const float PerTick = 0.2f;

            // Warmup ticks are excluded: the first interpolated frame moves the replica from wherever
            // it was instantiated to its render position, and that one-off jump is not stepping.
            const int Warmup = 15, Measured = 60;

            for (int pass = 0; pass < 2; pass++)
            {
                bool interpolate = pass == 1;
                ConnectWithEntity(latencyMs: 20f, seed: 43, interpolate: interpolate, throttle: true);
                ticksPerSnapshot = _server.ServerConfig.TicksPerSnapshot();

                var replica = ClientReplica();
                Assert.IsNotNull(replica,
                    $"Entity never replicated with the snapshot-rate throttle enabled (interpolate={interpolate}).");
                replica.InterpolateRemoteEntities = interpolate;

                float previous = replica.LastRestored.Position.x;
                float largestStep = 0f;
                float travelled = 0f;

                for (int i = 0; i < Warmup + Measured; i++)
                {
                    _serverBehaviour.AuthoritativePosition = new Vector3(i * PerTick, 0f, 0f);
                    yield return PumpFrames(1);

                    float x = replica.LastRestored.Position.x;
                    float step = Mathf.Abs(x - previous);
                    previous = x;

                    if (i < Warmup) continue;
                    if (step > largestStep) largestStep = step;
                    travelled += step;
                }

                if (interpolate) { withInterp = largestStep; travelledWith = travelled; }
                else withoutInterp = largestStep;

                TearDownScenario();
            }

            string measurement =
                $"largest single-tick move: {withInterp:F3} with interpolation, {withoutInterp:F3} without. " +
                $"The server moves {PerTick} per tick and sends every {ticksPerSnapshot} ticks.";

            Assert.Greater(travelledWith, 1f,
                "The remote entity barely moved with the throttle and interpolation on - snapshots are not getting through.");
            Assert.Greater(withoutInterp, 0f, "Baseline pass recorded no motion at all; the comparison is void.");

            // The baseline has to actually be the thing being argued against. Un-interpolated remote
            // state arrives in one jump per snapshot interval, so its largest step is a whole
            // interval of travel - if it were not, the pairing would be being compared against
            // something already smooth and the comparison would prove nothing.
            Assert.Greater(withoutInterp, PerTick * (ticksPerSnapshot - 0.5f),
                "Without interpolation the replica did NOT step by a whole snapshot interval, so the " +
                $"baseline is not the stepping this is supposed to beat. {measurement}");

            // The claim NetShiftServer.PostTick documents, asserted.
            Assert.Less(withInterp, withoutInterp,
                $"Interpolation did not smooth the throttled stream - {measurement}");

            // And it is smooth in absolute terms, not merely less bad: the replica advances by about
            // one tick of the server's travel per tick, with no residual stepping.
            Assert.Less(withInterp, PerTick * 2f,
                $"Interpolated motion still arrives in steps larger than the server's own per-tick travel. {measurement}");
        }

        /// <summary>
        /// The degradation ladder, observed end to end.
        ///
        /// | Control points | Blend |
        /// |---|---|
        /// | 4, evenly spaced | Catmull-Rom |
        /// | 2-3 | Lerp |
        /// | 1 | Hold |
        ///
        /// It is written down once, on <c>HitboxTimeline::get_interpolated_state</c> in
        /// <c>NetShiftCore/src/state/lag_comp.rs</c>, because the server rewinds hitboxes along the
        /// curve the client rendered - if the two sides pick different rungs the shot is judged
        /// against geometry the player never saw.
        ///
        /// StateInterpolationTests covers what each rung COMPUTES. This covers which one gets
        /// CHOSEN, which can only be observed against real snapshot arrival: the rung depends on how
        /// many control points happen to be buffered around the render tick, and that is a property
        /// of the send cadence and the link, not of the blend functions.
        /// </summary>
        [UnityTest]
        public IEnumerator RemoteInterpolation_LadderDegradesWithAvailableControlPoints()
        {
            // A trajectory, not a per-frame write to AuthoritativePosition, and handed in at connect
            // time rather than set afterwards. Both halves matter now that an unchanged entity
            // sends nothing: PumpFrames advances at least one tick but usually several, so a
            // per-frame write leaves the entity stationary across most of the ticks the server
            // captures; and an entity that stands still for the twenty settling ticks after it
            // spawns has a genuinely silent stretch on the wire, which the client's cadence
            // estimator - correctly - reads as a wide cadence and then decays out of over several
            // seconds. Neither is a networking defect and neither is what this test is about. See
            // the note on AuthoritativeTrajectory.
            ConnectWithEntity(latencyMs: 20f, seed: 47, interpolate: true, throttle: true,
                              trajectory: t => new Vector3(t * 0.2f, 0f, 0f));
            int ticksPerSnapshot = _server.ServerConfig.TicksPerSnapshot();
            Assert.Greater(ticksPerSnapshot, 1,
                "The throttle is not actually throttling, so every tick carries a snapshot and the " +
                "stride this exercises is 1. The scenario proves nothing.");

            var replica = ClientReplica();
            Assert.IsNotNull(replica, "Entity never replicated.");
            replica.InterpolateRemoteEntities = true;

            bool sawCatmull = false;
            for (int i = 0; i < 60; i++)
            {
                yield return PumpFrames(1);
                if (replica.LastInterpolationRung == NetShiftInterpolationRung.CatmullRom) sawCatmull = true;
            }

            Assert.IsTrue(sawCatmull,
                "The top rung was never reached with a healthy link and a steady sender, so the client " +
                $"is not finding four evenly spaced control points. Last rung was {replica.LastInterpolationRung}, " +
                $"measured stride {replica.ObservedSnapshotStrideTicks:F2} against a server sending every {ticksPerSnapshot} ticks.");

            Assert.AreEqual(ticksPerSnapshot, replica.ObservedSnapshotStrideTicks, 0.5f,
                "The client's measured snapshot stride disagrees with the rate the server is actually " +
                "sending at. Everything downstream - the resync band and the Catmull control-point " +
                "spacing - is derived from that number.");

            // Total blackout. The buffer drains, the render clock walks onto the newest snapshot the
            // client holds, and from there there is exactly one control point.
            _simulator.PacketLossPercent = 100f;
            yield return PumpFrames(60);

            Assert.AreEqual(NetShiftInterpolationRung.Hold, replica.LastInterpolationRung,
                "With nothing arriving the client must come to rest on its newest evidence, not keep " +
                "blending toward a snapshot it does not have.");
        }

        /// <summary>
        /// UseCatmullRomInterpolation is the MODE SWITCH, not a rung: turning it off must put both
        /// sides on the lerp rung however many control points are in hand. It is the same flag handed
        /// to the native rewind as <c>use_catmull</c>, so a client that ignored it would render a
        /// spline the server resolves hits against a straight line for.
        /// </summary>
        [UnityTest]
        public IEnumerator RemoteInterpolation_CatmullSwitchOff_PinsTheLerpRung()
        {
            ConnectWithEntity(latencyMs: 20f, seed: 53, interpolate: true, throttle: true);
            _client.Config.UseCatmullRomInterpolation = false;

            var replica = ClientReplica();
            Assert.IsNotNull(replica, "Entity never replicated.");
            replica.InterpolateRemoteEntities = true;

            bool sawLerp = false;
            for (int i = 0; i < 60; i++)
            {
                _serverBehaviour.AuthoritativePosition = new Vector3(i * 0.2f, 0f, 0f);
                yield return PumpFrames(1);

                Assert.AreNotEqual(NetShiftInterpolationRung.CatmullRom, replica.LastInterpolationRung,
                    $"Catmull-Rom ran at step {i} with UseCatmullRomInterpolation off.");
                if (replica.LastInterpolationRung == NetShiftInterpolationRung.Lerp) sawLerp = true;
            }

            Assert.IsTrue(sawLerp, "The entity never blended at all, so 'it never used Catmull-Rom' proves nothing.");
        }

        // ------------------------------------------------------------------
        // The render tick the client reports IS the instant it drew
        // ------------------------------------------------------------------

        /// <summary>
        /// World units the authoritative target travels per SERVER tick. Every bound below is a
        /// multiple of it, so "one tick of travel" is one unit of the thing being measured rather
        /// than a distance that needs retuning when the tick rate moves.
        /// </summary>
        private const float TargetTravelPerTick = 0.25f;

        [UnityTest]
        public IEnumerator LagCompensation_RewindsToRenderedPosition_At0msRtt()
        {
            yield return RewindResolvesToWhatTheClientDrew(rttMs: 0f, seed: 61);
        }

        [UnityTest]
        public IEnumerator LagCompensation_RewindsToRenderedPosition_At80msRtt()
        {
            yield return RewindResolvesToWhatTheClientDrew(rttMs: 80f, seed: 67);
        }

        [UnityTest]
        public IEnumerator LagCompensation_RewindsToRenderedPosition_At200msRtt()
        {
            yield return RewindResolvesToWhatTheClientDrew(rttMs: 200f, seed: 71);
        }

        /// <summary>
        /// The whole point of lag compensation, asserted end to end: the tick the server rewinds a
        /// peer's hitboxes to must be the instant that peer actually had on screen when it produced
        /// the input being executed.
        ///
        /// <para>It was not. The client derived a second, independent estimate —
        /// <c>Tick.CurrentTick - ClientConfig.InterpolationDelayTicks</c> — off its OWN clock, while
        /// the interpolator drew remote entities at
        /// <c>newestReceivedServerTick - (the behaviour's own delay)</c>. Those two differ by the
        /// lead the clock controller deliberately runs ahead by, the one-way trip that makes the
        /// newest received snapshot older than server-now, the server's input playout buffer, and
        /// the two delay values. The gap scales with ping, which is why this is run at three of
        /// them: a version of this test at 0 ms alone would still have been ~6 ticks wrong and a
        /// version that only checked "a shot resolved" would have been green throughout.</para>
        ///
        /// <para><b>How the coordinate is computed.</b> The target's authoritative position is a
        /// pure function of the server tick its state was captured at, <c>x(T) = PerTick * T</c>.
        /// Lerp and uniform Catmull-Rom both reproduce a linear function exactly, so whatever the
        /// client drew, <c>drawnX / PerTick</c> IS the instant it drew — measured from the pixels,
        /// not read back off the number under test. The server side is
        /// <c>PerTick * NetShiftServer.RenderTick</c>, i.e. where the rewind puts the target. The
        /// two are compared in world units and the error is reported in ticks of travel.</para>
        ///
        /// <para>The pairing is by INPUT TICK, not by wall clock. The server executes an input one
        /// trip plus a playout buffer after the client produced it, and it is supposed to rewind to
        /// what the shooter saw THEN, not to what they can see now. Comparing against the client's
        /// current render position would therefore assert the opposite of lag compensation.</para>
        /// </summary>
        private IEnumerator RewindResolvesToWhatTheClientDrew(float rttMs, int seed)
        {
            // The simulator's LatencyMs is one way and is applied once per packet, on send.
            ConnectWithEntity(latencyMs: rttMs / 2f, seed: seed, interpolate: true);

            var replica = ClientReplica();
            Assert.IsNotNull(replica, $"Entity never replicated at {rttMs}ms RTT; there is nothing to shoot at.");
            replica.InterpolateRemoteEntities = true;

            _serverBehaviour.AuthoritativeTrajectory =
                t => new Vector3(TargetTravelPerTick * t, 0f, 0f);

            // What the client had ON SCREEN at the moment it produced each input tick, captured in
            // the same FixedUpdate that builds and sends that input.
            var drawnAtInputTick = new Dictionary<uint, float>();
            System.Action<uint> onClientTick = t =>
            {
                drawnAtInputTick[t] = replica.LastRestored.Position.x;

                var payload = System.Buffers.ArrayPool<byte>.Shared.Rent(8);
                for (int b = 0; b < 8; b++) payload[b] = (byte)b;
                _client.SendInput(new ArraySegment<byte>(payload, 0, 8));
            };
            _client.OnTickEvent += onClientTick;

            var peer = _server.Connections.GetByConnectionId(1);
            Assert.IsNotNull(peer, "Expected the authenticated client to be connection 1.");

            try
            {
                // Let the render clock, the clock controller and the server's input cursor settle,
                // and let the pre-trajectory states age out of the neighbourhood of the render tick.
                yield return PumpFrames(90);

                int samples = 0, clamped = 0;
                double sumTicks = 0, sumRewindDepth = 0;
                float worstTicks = 0f, worstUnits = 0f;

                for (int i = 0; i < 150; i++)
                {
                    yield return PumpFrames(1);

                    // A starved tick replays the previous input's render tick by design, so it
                    // reports an instant that belongs to a different input. Not a defect, and not
                    // something this measurement can say anything about.
                    if (peer.ConsecutiveInputMisses != 0) continue;

                    uint executed = peer.LastExecutedInputTick;
                    if (!drawnAtInputTick.TryGetValue(executed, out float drawnX)) continue;
                    if (drawnX <= 0f) continue;   // before the trajectory took effect

                    float rewoundX = TargetTravelPerTick * NetShiftServer.RenderTick;
                    float errorUnits = Mathf.Abs(rewoundX - drawnX);
                    float errorTicks = errorUnits / TargetTravelPerTick;

                    samples++;
                    sumTicks += errorTicks;
                    sumRewindDepth += _server.Tick.CurrentTick - NetShiftServer.RenderTick;
                    if (errorTicks > worstTicks) { worstTicks = errorTicks; worstUnits = errorUnits; }

                    // The RTT-bounded floor exists to stop a lag switch buying extra rewind. It must
                    // not be clipping an HONEST report - if it is, every high-ping player silently
                    // loses the compensation they are owed and the bound needs its own look.
                    if (Mathf.Abs(NetShiftServer.RenderTick - peer.LastKnownRenderTick) > 1e-3f) clamped++;
                }

                Assert.Greater(samples, 30,
                    $"Only {samples} usable samples at {rttMs}ms RTT - the input stream never reached the " +
                    "server steadily enough to measure anything, so a pass would prove nothing.");

                double meanTicks = sumTicks / samples;
                double meanRewindDepth = sumRewindDepth / samples;
                float rttTicks = (rttMs / 1000f) / Time.fixedDeltaTime;

                string measurement =
                    $"{rttMs}ms RTT ({rttTicks:F1} ticks): mean error {meanTicks:F4} ticks, worst " +
                    $"{worstTicks:F4} ticks ({worstUnits:F5} world units) over {samples} samples; mean " +
                    $"rewind depth {meanRewindDepth:F2} ticks; the target travels {TargetTravelPerTick} " +
                    $"per tick and the rewind clamp bound {clamped} of them.";
                UnityEngine.Debug.Log($"[1.7] {measurement}");

                Assert.AreEqual(0, clamped,
                    "The RTT-bounded rewind clamp clipped an honest render tick. The client is now " +
                    "reporting the instant it really drew, so anything the clamp rejects is compensation " +
                    $"an honest player is being denied. {measurement}");

                Assert.LessOrEqual(worstTicks, 1f,
                    "The server rewound to a moment the shooter was never looking at. " + measurement);

                // And the rewind is a REWIND, growing with the link. Without this the test is passed
                // just as well by a client and a server that both sit at server-now and agree about
                // it - which is exactly the state this phase found the code in, measuring zero
                // disagreement between two things that were both wrong. The floor is deliberately
                // slack (the real depth is about rtt + input buffer + render delay + stride); what is
                // being pinned is that compensation scales with ping at all.
                Assert.GreaterOrEqual(meanRewindDepth, (rttTicks * 0.75f) + 1f,
                    "The server barely rewound. Lag compensation is not tracking the link, so either " +
                    "the client is reporting an instant close to server-now or the clamp is flattening " +
                    $"it. {measurement}");
            }
            finally
            {
                _client.OnTickEvent -= onClientTick;
            }
        }

        // ------------------------------------------------------------------
        // Shard state round-trip
        // ------------------------------------------------------------------

        /// <summary>
        /// The shard path had no test of any kind, and it was broken end to end.
        ///
        /// NetShiftServer.HandleShardStatePayload has always parsed [entityId][payloadLen][payload]
        /// per entity, but NetShiftShard.OnTick appended the state inline with no length - so the
        /// server read the first four bytes of state as a length and desynchronised on the first
        /// entity. ServerCaptureKeyframe also wrote a spawn header (PrefabId/OwnerId/ControllerId)
        /// that no reader on this path ever consumed. Both were fixed while bit-packing the codecs;
        /// this is what says so.
        ///
        /// Exercises the framing directly rather than standing up a second NetShiftShard peer: the
        /// framing is the part that was wrong, and a shard peer would add a whole authentication
        /// path to the setup without testing anything more about it.
        /// </summary>
        [Test]
        public unsafe void ShardStatePayload_FramingRoundTrips()
        {
            ConnectWithEntity();

            var expected = new ReplicatedScenarioState
            {
                Position = new Vector3(3.5f, -2.25f, 11f),
                Health = 42f,
            };

            // Writer side, exactly as NetShiftShard.OnTick builds it.
            var writer = new Unity.Collections.DataStreamWriter(4096, Unity.Collections.Allocator.Temp);
            writer.WriteInt(1);                                     // entity count
            writer.WriteUInt(_serverEntity.NetShiftEntityId);       // entity id

            var scratch = new byte[1024];
            int payloadLen;
            fixed (byte* scratchPtr = scratch)
            {
                var bits = new NetShiftBitWriter(scratchPtr, scratch.Length);
                NetShiftStateGenerated.SerializeKeyframe_ReplicatedScenarioState(ref bits, ref expected);
                bits.Flush();
                Assert.IsFalse(bits.IsFailed, "Shard state overflowed the scratch buffer.");
                payloadLen = bits.BytesWritten;
            }
            Assert.Greater(payloadLen, 0, "Shard state serialized to zero bytes.");

            writer.WriteInt(payloadLen);
            writer.WriteBytes(new System.Span<byte>(scratch, 0, payloadLen));

            // Reader side, exactly as HandleShardStatePayload walks it.
            var native = writer.AsNativeArray();
            var bytes = new byte[native.Length];
            for (int i = 0; i < native.Length; i++) bytes[i] = native[i];

            int offset = 0;
            int entityCount = System.BitConverter.ToInt32(bytes, offset); offset += 4;
            Assert.AreEqual(1, entityCount, "Entity count did not survive the framing.");

            uint readEntityId = System.BitConverter.ToUInt32(bytes, offset); offset += 4;
            Assert.AreEqual(_serverEntity.NetShiftEntityId, readEntityId,
                "Entity id did not survive the framing - this is the desync the missing length prefix caused.");

            int readLen = System.BitConverter.ToInt32(bytes, offset); offset += 4;
            Assert.AreEqual(payloadLen, readLen,
                "Payload length did not round-trip. Before the length prefix existed, the reader took the " +
                "first four bytes of state as a length here.");
            Assert.LessOrEqual(offset + readLen, bytes.Length, "Framed payload runs past the buffer.");

            // And the payload decodes back to the state that went in, through the same path
            // ApplyShardState uses.
            fixed (byte* basePtr = bytes)
            {
                var reader = new NetShiftBitReader(basePtr + offset, readLen);
                NetShiftStateGenerated.DeserializeKeyframe_ReplicatedScenarioState(ref reader, out var decoded);

                Assert.AreEqual(expected.Position.x, decoded.Position.x, 0.001f, "Shard Position.x lost.");
                Assert.AreEqual(expected.Position.y, decoded.Position.y, 0.001f, "Shard Position.y lost.");
                Assert.AreEqual(expected.Position.z, decoded.Position.z, 0.001f, "Shard Position.z lost.");
                Assert.AreEqual(expected.Health, decoded.Health, 0.001f, "Shard Health lost.");
            }
        }
    }
}
