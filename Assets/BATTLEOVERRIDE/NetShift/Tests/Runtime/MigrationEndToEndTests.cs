// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// The pieces connected: a client holds a succession, loses its authority, and walks the chain.
    ///
    /// <para>
    /// Every part of this was already tested in isolation — the fence, the transfer primitive,
    /// promotion, world adoption, the policy, loss detection. <b>That is exactly why these tests
    /// exist.</b> Six green units wired together wrongly still produce a client that sits in a dead
    /// world, and nothing below the integration level would notice.
    /// </para>
    /// </summary>
    [TestFixture]
    public class MigrationEndToEndTests
    {
        /// <summary>
        /// Hands out MemoryTransports pointed at a nominated successor host, standing in for the
        /// real factory a game supplies (netcode token, Steam identity, Relay join code).
        /// </summary>
        private sealed class MemoryHandoffFactory : IHandoffTransportFactory
        {
            /// <summary>SteamId in the credential is reused as "which host to dial" in this test.</summary>
            public readonly Dictionary<ulong, MemoryTransport> HostsByCredentialId =
                new Dictionary<ulong, MemoryTransport>();

            public readonly List<GameObject> Created = new List<GameObject>();

            /// <summary>When true, refuse every request - stands in for a successor that cannot be dialled.</summary>
            public bool RefuseEverything;

            public NetShiftTransport CreateFor(HandoffCredential credential)
            {
                if (RefuseEverything) return null;
                if (!HostsByCredentialId.TryGetValue(credential.SteamId, out var host)) return null;

                var go = new GameObject($"HandoffTransport{credential.SteamId}");
                Created.Add(go);
                var transport = go.AddComponent<MemoryTransport>();
                transport.SetRemote(host);
                return transport;
            }

            public void Dispose()
            {
                foreach (var go in Created) if (go != null) GameObject.DestroyImmediate(go);
                Created.Clear();
            }
        }

        private readonly List<GameObject> _owned = new List<GameObject>();
        private MemoryHandoffFactory _factory;

        [TearDown]
        public void TearDown()
        {
            _factory?.Dispose();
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

        /// <summary>A standalone server on its own MemoryTransport, standing in for a promoted successor.</summary>
        /// <remarks>
        /// <b>The heartbeat is not scenery.</b> An idle world produces no host-to-client traffic at
        /// all — the broadcaster skips snapshots with no records, and RTT pings are rate-limited on
        /// wall-clock time that a synchronous test never advances. A successor without one is
        /// therefore silent the instant it finishes the handshake, so the client that just arrived
        /// times out and migrates away again, and again, on a 30-tick cycle.
        /// <para>
        /// That is worth stating because it is a real deployment constraint and not a test artifact:
        /// a game that enables silence-based loss detection has to enable the heartbeat on every
        /// peer that can become the authority, not only on the one that starts as it.
        /// </para>
        /// </remarks>
        private (NetShiftServer server, MemoryTransport inner) NewSuccessorHost(string name)
        {
            var innerGo = New($"{name}Transport");
            var inner = innerGo.AddComponent<MemoryTransport>();
            inner.StartServer();

            var go = New(name);
            var server = go.AddComponent<NetShiftServer>();
            server.Initialize(inner, new NetShiftServerConfig { EdgeFilter = null, AuthorityHeartbeatTicks = 15 });
            server.StartServer();
            return (server, inner);
        }

        /// <summary>Feeds a client a SuccessionList as the authority would have.</summary>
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
            client.Router.RouteAll(null, client.ServerConnectionId,
                new ArraySegment<byte>(datagram, 0, total));
        }

        [Test]
        public void AClientHoldsTheSuccessionItIsSentBeforeItIsNeeded()
        {
            using (var harness = new MigrationHarness())
            {
                harness.StartHost();
                var client = harness.AddClient(101UL);

                Assert.AreEqual(0, client.KnownSuccession.Count, "nothing has been sent yet");

                DeliverSuccession(client, (7UL, 700UL), (8UL, 800UL));

                Assert.AreEqual(2, client.KnownSuccession.Count,
                    "a client that does not retain the chain has nowhere to go when the host dies - " +
                    "the dead host cannot tell it, and the successor cannot dial out");
                Assert.AreEqual(7UL, client.KnownSuccession[0].PeerId);
                Assert.AreEqual(800UL, client.KnownSuccession[1].Credential.SteamId);
            }
        }

        /// <summary>
        /// <b>The end-to-end path.</b> Host dies, client notices, client walks its own pre-held
        /// chain, reaches the successor, and ends up authenticated by a different authority.
        /// </summary>
        [Test]
        public void AClientWhoseHostDiesReachesTheSuccessorOnItsOwn()
        {
            var (successor, successorInner) = NewSuccessorHost("Successor");
            _factory = new MemoryHandoffFactory();
            _factory.HostsByCredentialId[700UL] = successorInner;

            using (var harness = new MigrationHarness())
            {
                harness.StartHost(heartbeatTicks: 15);

                // A multiplex transport is what lets the client hold both authorities at once.
                var multiplexGo = New("ClientMultiplex");
                var multiplex = multiplexGo.AddComponent<MultiplexTransport>();
                var client = harness.AddClientThroughMultiplex(101UL, multiplex);
                client.ClientConfig.AuthorityTimeoutTicks = 30;
                client.HandoffTransportFactory = _factory;

                DeliverSuccession(client, (7UL, 700UL));
                Assert.IsTrue(client.IsAuthenticated, "control: the client starts on the original host");
                uint originalConnection = client.ServerConnectionId;

                harness.KillHost();

                // Long enough to notice, dial, and complete the handshake with the successor.
                for (int i = 0; i < 200; i++)
                {
                    harness.Pump(1);
                    successor.PlaybackTick();
                }

                Assert.AreEqual(HandoffState.Complete, client.Handoff.State,
                    $"the handoff did not complete (state {client.Handoff.State}, " +
                    $"reason '{client.Handoff.FailureReason}')");
                Assert.AreNotEqual(originalConnection, client.ServerConnectionId,
                    "the client is still addressing the dead host - it never actually moved");
                Assert.AreEqual(1, successor.Connections.Authenticated.Count,
                    "the successor never saw the client arrive");
            }
        }

        /// <summary>
        /// The chain is walked, not fixed on its head. A first successor that cannot be dialled must
        /// not strand the client while a reachable second one exists — that is the whole reason
        /// clients hold the entire list rather than the next entry.
        /// </summary>
        [Test]
        public void AnUnreachableSuccessorIsSkippedForTheNextInTheChain()
        {
            var (successor, successorInner) = NewSuccessorHost("SecondSuccessor");
            _factory = new MemoryHandoffFactory();
            // Only the SECOND entry is dialable; the first names a credential the factory cannot honour.
            _factory.HostsByCredentialId[800UL] = successorInner;

            using (var harness = new MigrationHarness())
            {
                harness.StartHost(heartbeatTicks: 15);
                var multiplexGo = New("ClientMultiplex");
                var multiplex = multiplexGo.AddComponent<MultiplexTransport>();
                var client = harness.AddClientThroughMultiplex(101UL, multiplex);
                client.ClientConfig.AuthorityTimeoutTicks = 30;
                client.HandoffTransportFactory = _factory;

                DeliverSuccession(client, (7UL, 700UL), (8UL, 800UL));
                harness.KillHost();

                for (int i = 0; i < 200; i++)
                {
                    harness.Pump(1);
                    successor.PlaybackTick();
                }

                Assert.AreEqual(HandoffState.Complete, client.Handoff.State,
                    "the client stalled on an unreachable first entry instead of walking past it");
                Assert.AreEqual(8UL, client.Handoff.TargetPeerId,
                    "it should have landed on the second entry specifically");
            }
        }

        /// <summary>
        /// D8: automatic migration is the default policy, not the mechanism. Turning it off leaves
        /// the signal and the primitive intact for a game that wants to decide for itself.
        /// </summary>
        [Test]
        public void AutoMigrationCanBeTurnedOffWithoutLosingTheSignalOrThePrimitive()
        {
            var (successor, successorInner) = NewSuccessorHost("ManualSuccessor");
            _factory = new MemoryHandoffFactory();
            _factory.HostsByCredentialId[700UL] = successorInner;

            using (var harness = new MigrationHarness())
            {
                harness.StartHost(heartbeatTicks: 15);
                var multiplexGo = New("ClientMultiplex");
                var multiplex = multiplexGo.AddComponent<MultiplexTransport>();
                var client = harness.AddClientThroughMultiplex(101UL, multiplex);
                client.ClientConfig.AuthorityTimeoutTicks = 30;
                client.ClientConfig.AutoMigrateOnAuthorityLoss = false;
                client.HandoffTransportFactory = _factory;

                int losses = 0;
                client.OnAuthorityLost += () => losses++;

                DeliverSuccession(client, (7UL, 700UL));
                harness.KillHost();
                harness.Pump(90);

                Assert.AreEqual(1, losses, "the signal must still fire - only the automatic response is off");
                Assert.AreEqual(HandoffState.Idle, client.Handoff.State,
                    "nothing should have migrated on its own");

                // And the primitive is still there for the game to call when it decides.
                Assert.IsTrue(client.MigrateToNextSuccessor(), "the game must still be able to migrate manually");
                for (int i = 0; i < 200; i++)
                {
                    harness.Pump(1);
                    successor.PlaybackTick();
                }
                Assert.AreEqual(HandoffState.Complete, client.Handoff.State);
            }
        }

        [Test]
        public void MigrationIsRefusedLoudlyWhenNoTransportFactoryIsConfigured()
        {
            using (var harness = new MigrationHarness())
            {
                harness.StartHost(heartbeatTicks: 15);
                var client = harness.AddClient(101UL);
                client.ClientConfig.AuthorityTimeoutTicks = 30;
                client.ClientConfig.AutoMigrateOnAuthorityLoss = false;

                DeliverSuccession(client, (7UL, 700UL));

                // No HandoffTransportFactory: the library cannot guess how to build a transport for
                // a credential, so it must refuse rather than silently do nothing.
                UnityEngine.TestTools.LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex(
                    "HandoffTransportFactory"));
                Assert.IsFalse(client.MigrateToNextSuccessor());
                Assert.AreEqual(HandoffState.Idle, client.Handoff.State);
            }
        }
    }
}
