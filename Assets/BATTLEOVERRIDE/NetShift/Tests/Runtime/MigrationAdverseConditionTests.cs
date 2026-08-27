// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// Migration under conditions that are not a loopback: latency, loss, a successor that dies
    /// during its own promotion, and a host that comes back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A handoff verified only at 0 ms and 0% loss is not verified.</b> Everything the overlap
    /// window exists to hide — the reconnect, the second handshake, the moment where neither
    /// authority is answering — is invisible when packets arrive instantly and never disappear.
    /// These run the same end-to-end path as <see cref="MigrationEndToEndTests"/> at 80 and 200 ms
    /// and at 30% loss, on the link that actually decides the outcome: the one dialled during the
    /// handoff.
    /// </para>
    /// <para>
    /// That link is conditioned via <see cref="SimulatedNetShiftTransport"/>, which exists because
    /// the handoff transport factory and <c>MultiplexTransport.AddBackend</c> both require a
    /// <c>NetShiftTransport</c>, and the simulator is a plain <c>ITransport</c>. Before it, the one
    /// connection whose behaviour under load determines whether a migration is seamless was the one
    /// connection that could not be given any conditions.
    /// </para>
    /// </remarks>
    [TestFixture]
    public class MigrationAdverseConditionTests
    {
        private readonly List<GameObject> _owned = new List<GameObject>();
        private ConditionedHandoffFactory _factory;

        /// <summary>Simulated seconds, advanced one tick per pump so latency means what it says.</summary>
        private float _now;

        [SetUp]
        public void SetUp() => _now = 0f;

        [TearDown]
        public void TearDown()
        {
            _factory = null;
            for (int i = _owned.Count - 1; i >= 0; i--)
            {
                if (_owned[i] != null) GameObject.DestroyImmediate(_owned[i]);
            }
            _owned.Clear();
        }

        private GameObject New(string name)
        {
            var go = new GameObject(name);
            _owned.Add(go);
            return go;
        }

        private T New<T>(string name) where T : Component => New(name).AddComponent<T>();

        /// <summary>
        /// Hands out transports to a nominated successor, each wrapped in its own simulator.
        /// </summary>
        /// <remarks>
        /// A fresh RNG stream per credential, so a second attempt down the chain does not inherit
        /// the drop pattern of the first — otherwise "the tertiary was reached" could be an artifact
        /// of where the shared stream happened to be.
        /// </remarks>
        private sealed class ConditionedHandoffFactory : IHandoffTransportFactory
        {
            public readonly Dictionary<ulong, MemoryTransport> HostsByCredentialId =
                new Dictionary<ulong, MemoryTransport>();

            public NetworkConditionSimulator Conditions;
            public Func<float> Clock;
            public Func<string, GameObject> GameObjectFactory;

            /// <summary>Every link handed out, so a test can prove its conditions were live.</summary>
            public readonly List<SimulatedNetShiftTransport> Issued = new List<SimulatedNetShiftTransport>();

            public int TotalDropped
            {
                get
                {
                    int total = 0;
                    foreach (var link in Issued) if (link != null) total += link.DroppedPacketCount;
                    return total;
                }
            }

            public int TotalRetransmitted
            {
                get
                {
                    int total = 0;
                    foreach (var link in Issued) if (link != null) total += link.RetransmittedPacketCount;
                    return total;
                }
            }

            /// <summary>Credentials the factory should refuse, standing in for an unreachable peer.</summary>
            public readonly HashSet<ulong> Unreachable = new HashSet<ulong>();

            private int _seq;

            public NetShiftTransport CreateFor(HandoffCredential credential)
            {
                if (Unreachable.Contains(credential.SteamId)) return null;
                if (!HostsByCredentialId.TryGetValue(credential.SteamId, out var host)) return null;

                _seq++;
                var go = GameObjectFactory($"HandoffLink{credential.SteamId}_{_seq}");
                var link = go.AddComponent<MemoryTransport>();
                link.SetRemote(host);

                var simulated = go.AddComponent<SimulatedNetShiftTransport>();
                simulated.Initialize(link, Conditions, Clock, new System.Random(4177 * _seq));
                Issued.Add(simulated);
                return simulated;
            }
        }

        /// <summary>A standalone authority on its own MemoryTransport.</summary>
        /// <remarks>
        /// The heartbeat is required, not decorative: an idle world is silent host-to-client, so a
        /// successor without one goes quiet the instant it finishes the handshake and the client
        /// that just arrived times out and leaves again. See <see cref="MigrationEndToEndTests"/>.
        /// </remarks>
        private (NetShiftServer server, MemoryTransport inner) NewAuthority(string name)
        {
            var inner = New<MemoryTransport>($"{name}Transport");
            inner.StartServer();

            var server = New<NetShiftServer>(name);
            server.Initialize(inner, new NetShiftServerConfig { EdgeFilter = null, AuthorityHeartbeatTicks = 15 });
            server.StartServer();
            return (server, inner);
        }

        private static void DeliverSuccession(NetShiftClient client, params (ulong peerId, ulong credentialId)[] entries)
        {
            var list = new SuccessionListMessage
            {
                AuthorityGeneration = client.AuthorityGeneration,
                Entries = new SuccessionEntry[entries.Length],
            };
            for (int i = 0; i < entries.Length; i++)
            {
                list.Entries[i] = new SuccessionEntry
                {
                    PeerId = entries[i].peerId,
                    Credential = new HandoffCredential
                    {
                        Kind = HandoffCredentialKind.SteamIdentity,
                        SteamId = entries[i].credentialId,
                        Payload = Array.Empty<byte>(),
                    },
                };
            }

            byte[] payload = NetShiftSerializer.Serialize(list);
            byte[] datagram = System.Buffers.ArrayPool<byte>.Shared.Rent(
                MessageHeader.HEADER_SIZE + payload.Length);
            int total = MessageHeader.Write(
                datagram, 0, MessageType.SuccessionList, 0, 0, client.AuthorityGeneration,
                new ArraySegment<byte>(payload));
            client.Router.RouteAll(null, client.ServerConnectionId, new ArraySegment<byte>(datagram, 0, total));
        }

        /// <summary>
        /// Builds the standard scenario: a live host, a client on a multiplex holding a succession,
        /// and the conditions applied to every link the handoff will dial.
        /// </summary>
        private (MigrationHarness harness, NetShiftClient client, NetworkConditionSimulator conditions)
            NewScenario(float latencyMs, float lossPercent, float jitterMs = 0f)
        {
            var conditionsGo = New("HandoffConditions");
            var conditions = conditionsGo.AddComponent<NetworkConditionSimulator>();
            conditions.IsEnabled = latencyMs > 0f || lossPercent > 0f || jitterMs > 0f;
            conditions.LatencyMs = latencyMs;
            conditions.PacketLossPercent = lossPercent;
            conditions.JitterMs = jitterMs;
            conditions.ApplyOutbound = true;
            conditions.ApplyInbound = false;

            _factory = new ConditionedHandoffFactory
            {
                Conditions = conditions,
                Clock = () => _now,
                GameObjectFactory = New,
            };

            var harness = new MigrationHarness();
            harness.StartHost(heartbeatTicks: 15);

            var multiplex = New<MultiplexTransport>("ClientMultiplex");
            var client = harness.AddClientThroughMultiplex(101UL, multiplex);
            client.ClientConfig.AuthorityTimeoutTicks = 30;
            client.HandoffTransportFactory = _factory;

            return (harness, client, conditions);
        }

        /// <summary>Advances everything, including the simulated clock the conditions read.</summary>
        private void Pump(MigrationHarness harness, int ticks, params NetShiftServer[] alsoTick)
        {
            for (int i = 0; i < ticks; i++)
            {
                _now += MigrationHarness.TickSeconds;
                harness.Pump(1);
                foreach (var server in alsoTick)
                {
                    if (server != null) server.PlaybackTick();
                }
            }
        }

        /// <summary>
        /// The whole path at a realistic and then a punishing RTT. 0 ms is the control: if that ever
        /// fails too, the defect is not latency.
        /// </summary>
        [TestCase(0f, TestName = "MigrationCompletes_AtZeroLatency")]
        [TestCase(80f, TestName = "MigrationCompletes_At80msRtt")]
        [TestCase(200f, TestName = "MigrationCompletes_At200msRtt")]
        public void MigrationCompletesUnderLatency(float latencyMs)
        {
            var (successor, successorInner) = NewAuthority("Successor");
            var (harness, client, _) = NewScenario(latencyMs / 2f, lossPercent: 0f);
            _factory.HostsByCredentialId[700UL] = successorInner;

            using (harness)
            {
                DeliverSuccession(client, (7UL, 700UL));
                Assert.IsTrue(client.IsAuthenticated, "control: the client starts on the original host");

                harness.KillHost();
                Pump(harness, 400, successor);

                Assert.AreEqual(HandoffState.Complete, client.Handoff.State,
                    $"no handoff at {latencyMs} ms RTT (state {client.Handoff.State}, " +
                    $"reason '{client.Handoff.FailureReason}')");
                Assert.AreEqual(1, successor.Connections.Authenticated.Count,
                    "the successor should hold this client exactly once - more than one means the " +
                    "client arrived, went quiet, and migrated again");
                successor.Shutdown();
            }
        }

        /// <summary>
        /// Loss on the handoff link. The client must still arrive; it is allowed to take longer.
        /// </summary>
        /// <remarks>
        /// 30% is far past anything playable, and that is the point — it is a test of whether the
        /// handoff has any retry behaviour at all, not a claim about the supported envelope. Note
        /// that the simulator only drops UNRELIABLE traffic and delays reliable traffic instead
        /// (see NetworkConditionSimulatorTransport.IsDroppable), which is what the real transport
        /// does; a handshake is reliable, so this measures the delay path rather than a lost Auth.
        /// </remarks>
        [Test]
        public void MigrationCompletesUnderThirtyPercentLoss()
        {
            var (successor, successorInner) = NewAuthority("LossySuccessor");
            var (harness, client, _) = NewScenario(latencyMs: 40f, lossPercent: 30f, jitterMs: 10f);
            _factory.HostsByCredentialId[700UL] = successorInner;

            using (harness)
            {
                DeliverSuccession(client, (7UL, 700UL));
                harness.KillHost();
                Pump(harness, 600, successor);

                Assert.AreEqual(HandoffState.Complete, client.Handoff.State,
                    $"the handoff never completed under loss (reason '{client.Handoff.FailureReason}')");
                Assert.AreEqual(1, successor.Connections.Authenticated.Count);

                // Guard, not decoration. Only unreliable traffic is droppable, so a run that
                // happened to carry none would behave exactly as it does at 0% loss and pass
                // regardless - which would make this a latency test wearing a loss test's name.
                Assert.Greater(_factory.TotalDropped + _factory.TotalRetransmitted, 0,
                    "the handoff link lost nothing at 30% loss, so this run never met the condition " +
                    "it claims to verify");

                successor.Shutdown();
            }
        }

        /// <summary>
        /// <b>The tertiary earns its place.</b> The backup is unreachable, so the client must fall
        /// through to the third entry on its own.
        /// </summary>
        /// <remarks>
        /// This is the residual risk named when the succession depth was chosen: a promotion is the
        /// moment the session is most fragile, and the peer being promoted is the least likely to be
        /// watched. A depth-2 chain survives one such failure; this proves the second hop is real
        /// and not just a list entry nobody walks to.
        /// </remarks>
        [Test]
        public void ASuccessorThatCannotBeReachedFallsThroughToTheTertiary()
        {
            var (tertiary, tertiaryInner) = NewAuthority("Tertiary");
            var (harness, client, _) = NewScenario(latencyMs: 40f, lossPercent: 0f);
            _factory.HostsByCredentialId[800UL] = tertiaryInner;
            _factory.Unreachable.Add(700UL);

            using (harness)
            {
                DeliverSuccession(client, (7UL, 700UL), (8UL, 800UL));
                harness.KillHost();
                Pump(harness, 400, tertiary);

                Assert.AreEqual(HandoffState.Complete, client.Handoff.State,
                    "the client stalled on the dead backup instead of walking to the tertiary");
                Assert.AreEqual(8UL, client.Handoff.TargetPeerId,
                    "it must have landed on the tertiary specifically, not merely on something");
                Assert.AreEqual(1, tertiary.Connections.Authenticated.Count);
                tertiary.Shutdown();
            }
        }

        /// <summary>
        /// A backup that dies <i>during</i> the promotion, after the client has already committed to
        /// dialling it. Distinct from one that was never reachable: here the transport connects and
        /// then the authority stops answering.
        /// </summary>
        [Test]
        public void ABackupThatDiesMidPromotionIsAbandonedForTheTertiary()
        {
            var (backup, backupInner) = NewAuthority("DyingBackup");
            var (tertiary, tertiaryInner) = NewAuthority("StandbyTertiary");
            var (harness, client, _) = NewScenario(latencyMs: 20f, lossPercent: 0f);
            _factory.HostsByCredentialId[700UL] = backupInner;
            _factory.HostsByCredentialId[800UL] = tertiaryInner;

            using (harness)
            {
                DeliverSuccession(client, (7UL, 700UL), (8UL, 800UL));
                harness.KillHost();

                // Long enough to reach the backup and be served by it.
                Pump(harness, 200, backup, tertiary);
                Assert.AreEqual(HandoffState.Complete, client.Handoff.State,
                    "control: the client must actually reach the backup before the backup can die " +
                    "mid-promotion - otherwise this is just the unreachable case again");
                Assert.AreEqual(7UL, client.Handoff.TargetPeerId, "control: on the backup, not elsewhere");

                // Now the backup dies the same way the host did: it stops carrying traffic.
                backupInner.Shutdown();
                Pump(harness, 400, tertiary);

                Assert.AreEqual(HandoffState.Complete, client.Handoff.State);
                Assert.AreEqual(8UL, client.Handoff.TargetPeerId,
                    "the client stayed on a dead backup - a second death must walk the chain again");
                Assert.AreEqual(1, tertiary.Connections.Authenticated.Count);

                backup.Shutdown();
                tertiary.Shutdown();
            }
        }

        /// <summary>
        /// <b>The returning host does not get its authority back.</b> It may rejoin; whether it
        /// re-hosts is the game's decision, and nothing in the library may make it for them.
        /// </summary>
        /// <remarks>
        /// This is the fence's whole purpose. The old host still believes it is the authority — it
        /// died, it was never told otherwise — so its traffic carries the generation it last held.
        /// A client that has moved on is at a strictly higher generation, and every datagram from
        /// the old one must be discarded on that basis alone rather than on anything about who sent
        /// it. Without this, a host returning from a 30-second network drop would start issuing
        /// snapshots into a session that had already rebuilt itself around somebody else.
        /// </remarks>
        [Test]
        public void AReturningHostCannotReassertAuthorityOverTheSuccessor()
        {
            var (successor, successorInner) = NewAuthority("SurvivingSuccessor");
            var (harness, client, _) = NewScenario(latencyMs: 20f, lossPercent: 0f);
            _factory.HostsByCredentialId[700UL] = successorInner;

            using (harness)
            {
                DeliverSuccession(client, (7UL, 700UL));
                harness.KillHost();
                Pump(harness, 300, successor);

                Assert.AreEqual(HandoffState.Complete, client.Handoff.State, "control: the client moved");
                uint afterMigration = client.ServerConnectionId;

                // The successor is the authority now, at a strictly higher generation than the host
                // it replaced. Promote explicitly: the fence is what is under test, and inferring
                // the generation from the migration would test the inference instead.
                successor.PromoteToAuthority(client.AuthorityGeneration + 1, successor.Tick.CurrentTick);
                Pump(harness, 60, successor);

                uint currentGeneration = client.AuthorityGeneration;
                Assert.Greater(currentGeneration, 0u,
                    "control: the client must have adopted the successor's generation, or the fence " +
                    "below has nothing to fence against and this test proves nothing");

                // The old host returns, still stamping the generation it died holding.
                var revenant = NetShiftSerializer.Serialize(new PingMessage { Sequence = 99 });
                byte[] datagram = System.Buffers.ArrayPool<byte>.Shared.Rent(
                    MessageHeader.HEADER_SIZE + revenant.Length);
                int total = MessageHeader.Write(
                    datagram, 0, MessageType.Ping, 0, 0, currentGeneration - 1,
                    new ArraySegment<byte>(revenant));

                int routed = client.Router.RouteAll(
                    null, client.ServerConnectionId, new ArraySegment<byte>(datagram, 0, total));

                Assert.AreEqual(0, routed,
                    "the returning host's datagram was routed - a peer that has been superseded must " +
                    "be discarded on its generation alone, whatever it has to say");
                Assert.AreEqual(currentGeneration, client.AuthorityGeneration,
                    "the client adopted a superseded generation, dragging its idea of the current " +
                    "authority backwards");
                Assert.AreEqual(afterMigration, client.ServerConnectionId,
                    "the client moved back to the old host");

                successor.Shutdown();
            }
        }

        /// <summary>
        /// The host dies with a populated, moving world and snapshots already on the wire.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every other scenario here kills an <i>empty</i> world, where the last thing the client
        /// heard was a heartbeat. This kills one mid-broadcast: entities are changing every tick, so
        /// there is replication traffic queued at the instant the transport stops, and the client's
        /// view of the world ends part-way through a stream that will never be finished.
        /// </para>
        /// <para>
        /// What it asserts is the client's <b>resilience to a truncated stream</b>, not world
        /// continuity across the migration. Those are different claims and only one of them is being
        /// made here: the successor in this fixture is a fresh authority with an empty world, so the
        /// client is right to end up with no entities from it. Carrying the world across is the
        /// promotion-and-adoption path (<c>AdoptWorldFrom</c>), which has its own coverage.
        /// </para>
        /// <para>
        /// The failure this guards against is the client tearing on the way out — replicas left half
        /// applied, destroyed but still registered, or registered but destroyed — and then carrying
        /// that wreckage into a migration, where it surfaces as a crash on a peer that has done
        /// nothing wrong.
        /// </para>
        /// </remarks>
        [Test]
        public void AHostThatDiesMidSnapshotLeavesTheClientIntactEnoughToMigrate()
        {
            const uint PrefabId = 77u;
            const int EntityCount = 4;

            var (successor, successorInner) = NewAuthority("PostMortemSuccessor");
            var (harness, client, _) = NewScenario(latencyMs: 20f, lossPercent: 0f);
            _factory.HostsByCredentialId[700UL] = successorInner;

            using (harness)
            {
                // Before the world is built, which is the point of a pre-distributed chain: by the
                // time it is needed, the party that would have sent it is gone.
                DeliverSuccession(client, (7UL, 700UL));

                var registry = new ScenarioPrefabRegistry();
                client.Prefabs = registry;

                var peer = harness.Host.Connections.Authenticated[0];
                peer.AoiCloseRange = 5000f;
                peer.AoiFarRange = 10000f;

                // The peer's eyes: AOI queries around its observers, so without one the visible set
                // is a zero-size box at the origin and nothing replicates at all.
                var observer = New("HostObserver").AddComponent<NetShiftEntity>();
                observer.transform.position = Vector3.zero;
                observer.ServerInitialize(harness.Host);
                peer.ObserverEntityIds.Add(observer.NetShiftEntityId);

                // NetShiftEntity first and ServerInitialize before the behaviour: the behaviour
                // resolves Identity in Awake, which AddComponent runs synchronously.
                var behaviours = new List<ReplicatedScenarioBehaviour>();
                for (int i = 0; i < EntityCount; i++)
                {
                    var go = New($"HostEntity{i}");
                    var entity = go.AddComponent<NetShiftEntity>();
                    entity.PrefabId = PrefabId;
                    entity.ServerInitialize(harness.Host);

                    var behaviour = go.AddComponent<ReplicatedScenarioBehaviour>();
                    int index = i;
                    // A function of the capture tick, so the world is genuinely in motion at the
                    // instant of death rather than settled - a static world emits nothing, and
                    // killing a silent host is the scenario every other test here already runs.
                    behaviour.AuthoritativeTrajectory = t => new Vector3(index * 10f + t * 0.25f, 0f, 0f);
                    behaviours.Add(behaviour);
                }

                Pump(harness, 90, successor);

                Assert.AreEqual(EntityCount, CountReplicas(client, PrefabId),
                    "control: the client must be holding the replicated world BEFORE the host dies, " +
                    "or this is the empty-world scenario under a different name");
                long bytesBefore = client.Stats.TotalBytesReceived;
                Pump(harness, 5, successor);
                Assert.Greater(client.Stats.TotalBytesReceived, bytesBefore,
                    "control: replication traffic must actually be flowing at the moment of death");

                int worldDrops = 0;
                client.OnReplicatedWorldDropped += () => worldDrops++;

                // Auto-migration off for this scenario specifically, so the death and the transfer
                // can be observed separately. Killing the transport raises authority loss
                // immediately - it is a real disconnect, not silence - so with the default policy
                // the migration is already finished before the first assertion below could run, and
                // "the stream broke" and "this client left" become indistinguishable.
                client.ClientConfig.AutoMigrateOnAuthorityLoss = false;

                harness.KillHost();
                Pump(harness, 60, successor);

                Assert.AreEqual(EntityCount, CountReplicas(client, PrefabId),
                    "the truncated stream tore the world down on its own. Nothing instructed that: " +
                    "the host sent no despawns, it stopped mid-sentence.");
                Assert.AreEqual(0, registry.ReturnedIds.Count,
                    "replicas were returned to the pool by the death itself rather than by any " +
                    "decision this client made");
                Assert.AreEqual(0, worldDrops, "nothing has migrated yet, so nothing should have dropped");

                Assert.IsTrue(client.MigrateToNextSuccessor(), "the transfer must start when asked");
                Pump(harness, 400, successor);

                Assert.AreEqual(HandoffState.Complete, client.Handoff.State,
                    $"the client could not migrate after a mid-snapshot death (state " +
                    $"{client.Handoff.State}, reason '{client.Handoff.FailureReason}')");

                // Now the world IS gone, and deliberately so: arriving at a new authority drops the
                // old world rather than merging into it. The distinction from the assertion above is
                // the whole point - one is the stream breaking, the other is this client choosing.
                Assert.AreEqual(1, worldDrops,
                    "the world should be dropped exactly once, by the arrival at the new authority");
                Assert.AreEqual(0, CountReplicas(client, PrefabId),
                    "the old world survived the transfer to an authority that has never heard of it");

                // Every registered entity still resolves. A destroyed-but-registered replica is the
                // specific wreckage a truncated stream can leave, and it reads as a null-reference
                // on the next peer to touch the registry rather than as anything to do with the
                // host that died.
                foreach (var entity in client.NetShiftEntities.All)
                {
                    Assert.IsTrue(entity is NetShiftEntity behaviourEntity && behaviourEntity != null,
                        "the client's registry holds an entity that no longer exists - a truncated " +
                        "snapshot left it registered after its GameObject went away");
                }

                successor.Shutdown();
            }
        }

        /// <summary>Replicas the client holds for a given prefab id.</summary>
        private static int CountReplicas(NetShiftClient client, uint prefabId)
        {
            int count = 0;
            foreach (var entity in client.NetShiftEntities.All)
            {
                if (entity is NetShiftEntity ne && ne != null && ne.PrefabId == prefabId) count++;
            }
            return count;
        }

        /// <summary>
        /// A client that can reach nobody stops, says so once, and stays put.
        /// </summary>
        /// <remarks>
        /// The partitioned case: the whole chain is unreachable, either because everyone went with
        /// the host or because this client is the one that is cut off. There is nothing the library
        /// can do about it, so what matters is the failure shape — it must not retry the same dead
        /// list every tick forever, and it must leave the game able to decide what happens next
        /// rather than sitting in a state that looks like a handoff in progress.
        /// </remarks>
        [Test]
        public void AClientThatCanReachNobodyStopsInsteadOfSpinning()
        {
            var (harness, client, _) = NewScenario(latencyMs: 20f, lossPercent: 0f);
            _factory.Unreachable.Add(700UL);
            _factory.Unreachable.Add(800UL);

            using (harness)
            {
                DeliverSuccession(client, (7UL, 700UL), (8UL, 800UL));

                int losses = 0;
                client.OnAuthorityLost += () => losses++;

                harness.KillHost();
                Pump(harness, 300);

                Assert.AreEqual(1, losses,
                    "the loss must be reported exactly once - a client re-reporting every tick " +
                    "buries the game's handler under an event it cannot act on");
                // Failed, not Idle. Idle would say "no handoff was ever attempted", which is untrue
                // and throws away the one thing the game needs to know; Connecting would say one is
                // still running and something may yet arrive. Failed is terminal AND remembers.
                Assert.AreEqual(HandoffState.Failed, client.Handoff.State,
                    $"a client with nowhere to go must end in a terminal state that records the " +
                    $"attempt, not sit in {client.Handoff.State}");
                Assert.IsNotEmpty(client.Handoff.FailureReason ?? string.Empty,
                    "a failed handoff must say why - a game showing the player 'disconnected' with " +
                    "no reason is the whole reason this state carries one");
                Assert.IsFalse(client.MigrateToNextSuccessor(),
                    "the chain is exhausted, so asking again must say so rather than retrying it");
            }
        }

        /// <summary>
        /// A client that cannot reach anyone must not damage the clients that could.
        /// </summary>
        /// <remarks>
        /// The other half of the partition case. <see cref="AClientThatCanReachNobodyStopsInsteadOfSpinning"/>
        /// covers the stranded client's own failure shape; this covers everyone else. A peer sitting
        /// on a dead authority still holds a full world and a live tick counter, and if anything it
        /// does can reach the successor — a stale input, an ack on the old timeline, a reconnect
        /// under its old player id — it corrupts a session it is no longer part of.
        /// </remarks>
        [Test]
        public void APartitionedClientDoesNotCorruptTheClientsThatMigrated()
        {
            var (successor, successorInner) = NewAuthority("SharedSuccessor");

            var conditionsGo = New("TwoClientConditions");
            var conditions = conditionsGo.AddComponent<NetworkConditionSimulator>();
            conditions.IsEnabled = false;
            conditions.ApplyOutbound = true;
            conditions.ApplyInbound = false;

            _factory = new ConditionedHandoffFactory
            {
                Conditions = conditions,
                Clock = () => _now,
                GameObjectFactory = New,
            };
            // Reachable for the survivor's credential only. The partitioned client's credential
            // names a host the factory has never heard of, which is what being cut off looks like
            // from inside a client: the address is fine, nothing answers.
            _factory.HostsByCredentialId[700UL] = successorInner;

            using (var harness = new MigrationHarness())
            {
                harness.StartHost(heartbeatTicks: 15);

                var survivorMultiplex = New<MultiplexTransport>("SurvivorMultiplex");
                var survivor = harness.AddClientThroughMultiplex(101UL, survivorMultiplex);
                survivor.ClientConfig.AuthorityTimeoutTicks = 30;
                survivor.HandoffTransportFactory = _factory;

                var strandedMultiplex = New<MultiplexTransport>("StrandedMultiplex");
                var stranded = harness.AddClientThroughMultiplex(202UL, strandedMultiplex);
                stranded.ClientConfig.AuthorityTimeoutTicks = 30;
                stranded.HandoffTransportFactory = _factory;

                DeliverSuccession(survivor, (7UL, 700UL));
                DeliverSuccession(stranded, (8UL, 999UL));

                harness.KillHost();
                Pump(harness, 400, successor);

                Assert.AreEqual(HandoffState.Complete, survivor.Handoff.State,
                    $"control: the reachable client must migrate, or there is no session for the " +
                    $"stranded one to damage (reason '{survivor.Handoff.FailureReason}')");
                Assert.AreEqual(HandoffState.Failed, stranded.Handoff.State,
                    "control: the other client must genuinely be stranded");

                Assert.AreEqual(1, successor.Connections.Authenticated.Count,
                    "the successor is holding more than the one client that reached it - the " +
                    "partitioned peer got in somehow, and it is running on a dead authority's " +
                    "timeline with a world nobody else has");

                // The survivor is being served, and keeps being served. A stale peer that could
                // perturb the successor would show up here as the survivor losing contact.
                uint contactBefore = survivor.TicksSinceAuthorityContact;
                Pump(harness, 120, successor);
                Assert.Less(survivor.TicksSinceAuthorityContact, 30u,
                    $"the surviving client stopped being served after the partitioned one had time " +
                    $"to interfere (contact gap was {contactBefore}, now " +
                    $"{survivor.TicksSinceAuthorityContact})");
                Assert.AreEqual(HandoffState.Complete, survivor.Handoff.State,
                    "the surviving client was pushed into another migration");

                successor.Shutdown();
            }
        }

        /// <summary>
        /// A host that goes quiet and comes back <b>while still the authority</b> must be accepted,
        /// not fenced out.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The mirror of <see cref="AReturningHostCannotReassertAuthorityOverTheSuccessor"/>, and the
        /// reason that test is not simply "reject the old host". Nothing has been promoted here, so
        /// the returning host's generation is <i>current</i> — it is the same authority after a brief
        /// interruption, which is the overwhelmingly common case in real networks.
        /// </para>
        /// <para>
        /// A fence that rejected on "this peer was away" rather than on generation would turn every
        /// recoverable hiccup into a dead session. Run at 1 tick and at 100 to make the point that
        /// the duration is not what decides it.
        /// </para>
        /// </remarks>
        [TestCase(1, TestName = "AHostThatReturnsAfterOneTickIsStillTheAuthority")]
        [TestCase(100, TestName = "AHostThatReturnsAfterOneHundredTicksIsStillTheAuthority")]
        public void AReturningHostAtTheCurrentGenerationIsAccepted(int quietTicks)
        {
            var (harness, client, _) = NewScenario(latencyMs: 0f, lossPercent: 0f);

            using (harness)
            {
                uint generation = client.AuthorityGeneration;
                Pump(harness, quietTicks);

                byte[] payload = NetShiftSerializer.Serialize(new PingMessage { Sequence = 7 });
                byte[] datagram = System.Buffers.ArrayPool<byte>.Shared.Rent(
                    MessageHeader.HEADER_SIZE + payload.Length);
                int total = MessageHeader.Write(
                    datagram, 0, MessageType.Ping, 0, 0, generation, new ArraySegment<byte>(payload));

                int routed = client.Router.RouteAll(
                    null, client.ServerConnectionId, new ArraySegment<byte>(datagram, 0, total));

                Assert.AreEqual(1, routed,
                    $"after {quietTicks} tick(s) of silence the original host was refused even though " +
                    "nothing superseded it. A fence that rejects on absence rather than on generation " +
                    "turns every recoverable network hiccup into a dead session.");
                Assert.AreEqual(generation, client.AuthorityGeneration,
                    "the client's generation moved on its own, with no promotion anywhere");
            }
        }

        /// <summary>
        /// Anti-vacuous control for the fence test above: the same datagram at the CURRENT
        /// generation is routed normally.
        /// </summary>
        /// <remarks>
        /// Without this, <see cref="AReturningHostCannotReassertAuthorityOverTheSuccessor"/> would
        /// pass just as well if <c>RouteAll</c> were broken and dropped everything, or if the
        /// datagram were malformed - the two most likely ways for a test asserting "nothing
        /// happened" to be measuring nothing at all.
        /// </remarks>
        [Test]
        public void TheFenceRejectsOnGenerationAlone_NotOnEverything()
        {
            var (harness, client, _) = NewScenario(latencyMs: 0f, lossPercent: 0f);

            using (harness)
            {
                uint generation = client.AuthorityGeneration;

                byte[] payload = NetShiftSerializer.Serialize(new PingMessage { Sequence = 99 });
                byte[] datagram = System.Buffers.ArrayPool<byte>.Shared.Rent(
                    MessageHeader.HEADER_SIZE + payload.Length);
                int total = MessageHeader.Write(
                    datagram, 0, MessageType.Ping, 0, 0, generation, new ArraySegment<byte>(payload));

                int routed = client.Router.RouteAll(
                    null, client.ServerConnectionId, new ArraySegment<byte>(datagram, 0, total));

                Assert.AreEqual(1, routed,
                    "a current-generation datagram was dropped, so the rejection in the returning-host " +
                    "test cannot be attributed to the fence");
            }
        }
    }
}
