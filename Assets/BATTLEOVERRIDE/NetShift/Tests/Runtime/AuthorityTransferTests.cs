// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// The authority-transfer mechanism (docs/NetShift_Migration_And_Transfer_Plan.md §2.2, D8, D9).
    ///
    /// <para>
    /// <b>This feature is unusually prone to vacuous tests.</b> A migration that never happened and
    /// a migration that happened perfectly both end with a running game. Every test here therefore
    /// asserts something a no-op could not produce: a generation that advanced, a Handoff message
    /// that actually went on the wire, a datagram that was actually discarded.
    /// </para>
    /// </summary>
    [TestFixture]
    public class AuthorityTransferTests
    {
        private sealed class CapturingTransport : ITransport
        {
            public bool Active;
            public readonly List<TransportEvent> PolledEvents = new List<TransportEvent>();
            public readonly List<(uint connectionId, byte[] data, SendMode mode)> Sent =
                new List<(uint, byte[], SendMode)>();
            public readonly List<(byte[] data, SendMode mode)> Broadcast_ =
                new List<(byte[], SendMode)>();

            public void StartServer() { Active = true; }
            public void ConnectClient() { Active = true; }
            public void Shutdown() { Active = false; }
            public bool IsActive => Active;
            public void Poll(List<TransportEvent> events) { events.AddRange(PolledEvents); PolledEvents.Clear(); }
            public void SendOwned(uint c, byte[] b, int len, SendMode m)
            {
                Send(c, new ArraySegment<byte>(b, 0, len), m);
                System.Buffers.ArrayPool<byte>.Shared.Return(b);
            }
            public void Send(uint c, ArraySegment<byte> d, SendMode m)
            {
                var copy = new byte[d.Count];
                if (d.Array != null) Buffer.BlockCopy(d.Array, d.Offset, copy, 0, d.Count);
                Sent.Add((c, copy, m));
            }
            public void Broadcast(ArraySegment<byte> d, SendMode m)
            {
                var copy = new byte[d.Count];
                if (d.Array != null) Buffer.BlockCopy(d.Array, d.Offset, copy, 0, d.Count);
                Broadcast_.Add((copy, m));
            }
            public void Disconnect(uint c) { }
            public float GetRoundTripTime(uint c) => 0f;
            public float GetPacketLoss(uint c) => 0f;
            public AssertedIdentity? GetAssertedIdentity(uint c) => null;
            public void SetConnectionToken(uint c, object t) { }
            public object GetConnectionToken(uint c) => null;
            public string TransportName => "CapturingTransport";
            public void Dispose() { }
        }

        private GameObject _go;
        private NetShiftServer _server;
        private CapturingTransport _transport;

        [TearDown]
        public void TearDown()
        {
            if (_server != null) _server.Shutdown();
            if (_go != null) GameObject.DestroyImmediate(_go);
            _server = null;
            _go = null;
        }

        /// <summary>
        /// Brings up a running server and authenticates a peer through the real Auth path, so its
        /// PlayerId is assigned the way production assigns it rather than by poking state.
        /// </summary>
        private PeerConnection StartServerWithPeer(ulong playerId = 7UL)
        {
            _go = new GameObject("AuthorityServer");
            _server = _go.AddComponent<NetShiftServer>();
            _transport = new CapturingTransport();
            _server.Initialize(_transport, new NetShiftServerConfig { HandshakeTimeoutTicks = 100 });
            _server.StartServer();
            return ConnectPeer(1, playerId);
        }

        /// <summary>Connects and authenticates one peer on <paramref name="connectionId"/>.</summary>
        private PeerConnection ConnectPeer(uint connectionId, ulong playerId)
        {
            _transport.PolledEvents.Add(TransportEvent.Connected(connectionId));
            _server.PlaybackTick();

            var authMsg = new AuthMessage
            {
                Role = AuthRole.Client,
                PlayerId = playerId,
                SessionToken = Guid.NewGuid(),
                ClientVersion = 1,
            };
            byte[] payload = NetShiftSerializer.Serialize(authMsg);
            byte[] datagram = System.Buffers.ArrayPool<byte>.Shared.Rent(
                MessageHeader.HEADER_SIZE + payload.Length);
            int total = MessageHeader.Write(
                datagram, 0, MessageType.Auth, 0, 0, _server.AuthorityGeneration,
                new ArraySegment<byte>(payload));
            _transport.PolledEvents.Add(
                TransportEvent.DataReceived(connectionId, new ArraySegment<byte>(datagram, 0, total)));
            _server.PlaybackTick();

            var peer = _server.Connections.GetByConnectionId(connectionId);
            Assert.IsNotNull(peer, $"fixture did not produce a peer on connection {connectionId}");
            Assert.AreEqual(playerId, peer.PlayerId,
                "the fixture must authenticate through the real path, or the succession cannot find the peer");
            return peer;
        }

        private static HandoffCredential Steam(ulong steamId = 76561198000000000UL)
            => new HandoffCredential
            {
                Kind = HandoffCredentialKind.SteamIdentity,
                SteamId = steamId,
                Payload = Array.Empty<byte>(),
            };

        /// <summary>
        /// Feeds the server a SuccessionReady from <paramref name="playerId"/>, arriving on that
        /// peer's own connection — a report from someone else's connection is not a state the
        /// protocol can reach, so modelling it would be testing fiction.
        /// </summary>
        private void ReportReady(ulong playerId, HandoffCredential credential, uint connectionId = 1)
        {
            byte[] payload = NetShiftSerializer.Serialize(
                new SuccessionReadyMessage { PeerId = playerId, Credential = credential });
            byte[] datagram = System.Buffers.ArrayPool<byte>.Shared.Rent(
                MessageHeader.HEADER_SIZE + payload.Length);
            int total = MessageHeader.Write(
                datagram, 0, MessageType.SuccessionReady, 0, 0, _server.AuthorityGeneration,
                new ArraySegment<byte>(payload));
            _transport.PolledEvents.Add(
                TransportEvent.DataReceived(connectionId, new ArraySegment<byte>(datagram, 0, total)));
            _server.PlaybackTick();
        }

        /// <summary>Every Handoff message the server put on the wire.</summary>
        private List<HandoffMessage> SentHandoffs()
        {
            var found = new List<HandoffMessage>();
            var table = new NetShiftCoreNative.WireSubMessage[MessageHeader.MAX_SUBMESSAGES_PER_DATAGRAM];
            foreach (var (data, _) in _transport.Broadcast_)
            {
                int count = MessageHeader.Read(new ArraySegment<byte>(data), table, out _, out _);
                for (int i = 0; i < count; i++)
                {
                    if ((MessageType)table[i].MsgType != MessageType.Handoff) continue;
                    found.Add(NetShiftSerializer.Deserialize<HandoffMessage>(
                        new ArraySegment<byte>(data, (int)table[i].PayloadOffset, (int)table[i].PayloadLen)));
                }
            }
            return found;
        }

        // -----------------------------------------------------------------------------------
        // Guard tests. Written first, per the brief: without these every test below can pass
        // while testing nothing.
        // -----------------------------------------------------------------------------------

        /// <summary>
        /// <b>Guard.</b> Asserts a transfer is observable at all — that it advances the generation
        /// AND puts a Handoff on the wire naming the target.
        ///
        /// Without this, a <c>TransferAuthorityTo</c> that returned true and did nothing would
        /// satisfy every other assertion in this file.
        /// </summary>
        [Test]
        public void AuthorityTransfer_ActuallyAdvancesTheGenerationAndTellsClients()
        {
            StartServerWithPeer(7UL);
            uint before = _server.AuthorityGeneration;

            _server.DesignateSuccessor(7UL, 0);
            ReportReady(7UL, Steam());
            _transport.Broadcast_.Clear();

            Assert.IsTrue(_server.TransferAuthorityTo(7UL), "the transfer was refused");

            Assert.Greater(_server.AuthorityGeneration, before,
                "a transfer that does not advance the generation fences nothing - every peer would " +
                "keep accepting the old authority's traffic");

            var handoffs = SentHandoffs();
            Assert.AreEqual(1, handoffs.Count, "clients must be told exactly once where to go");
            Assert.AreEqual(7UL, handoffs[0].TargetPeerId);
            Assert.AreEqual(_server.AuthorityGeneration, handoffs[0].TargetGeneration,
                "the generation clients are told to expect must be the one the server adopted");
        }

        /// <summary>
        /// <b>Guard.</b> Asserts the fence can actually discard traffic. If
        /// <c>ShouldDropSupersededDatagram</c> were never wired, every fencing test would pass by
        /// accident because nothing would ever be dropped in the first place.
        /// </summary>
        [Test]
        public void TheFence_ActuallyDropsASupersededDatagram()
        {
            var peer = StartServerWithPeer(7UL);
            _server.DesignateSuccessor(7UL, 0);
            ReportReady(7UL, Steam());
            Assert.IsTrue(_server.TransferAuthorityTo(7UL));

            uint current = _server.AuthorityGeneration;
            Assert.Greater(current, 0u, "precondition: a generation must have been established");

            // An Input datagram stamped with the OLD generation, as the superseded host would send.
            byte[] payload = NetShiftSerializer.Serialize(new InputBatchMessage { HistoryCount = 0 });
            byte[] datagram = System.Buffers.ArrayPool<byte>.Shared.Rent(
                MessageHeader.HEADER_SIZE + payload.Length);
            int total = MessageHeader.Write(
                datagram, 0, MessageType.Input, 0, 0, current - 1, new ArraySegment<byte>(payload));

            int routed = _server.Router.RouteAll(peer, 1, new ArraySegment<byte>(datagram, 0, total));
            Assert.AreEqual(0, routed,
                "a datagram from a superseded generation must be discarded whole, before any handler runs");

            // And the control: the same datagram at the CURRENT generation is routed. Without this
            // the assertion above would also pass against a router that dropped everything.
            int totalCurrent = MessageHeader.Write(
                datagram, 0, MessageType.Input, 0, 0, current, new ArraySegment<byte>(payload));
            int routedCurrent = _server.Router.RouteAll(peer, 1, new ArraySegment<byte>(datagram, 0, totalCurrent));
            Assert.Greater(routedCurrent, 0,
                "the fence must drop ONLY superseded traffic - a router that drops everything would " +
                "satisfy the assertion above while breaking the session");

            System.Buffers.ArrayPool<byte>.Shared.Return(datagram);
        }

        // -----------------------------------------------------------------------------------
        // D8 - mechanism, not policy
        // -----------------------------------------------------------------------------------

        /// <summary>
        /// Fails if authority transfer is reachable only through a death path. A healthy authority
        /// handing off on demand is the primitive a latency optimiser or a graceful shutdown builds
        /// on, and it must not require anything to have gone wrong first.
        /// </summary>
        [Test]
        public void AuthorityTransfer_WorksWithNoDeathInvolved()
        {
            StartServerWithPeer(7UL);
            _server.DesignateSuccessor(7UL, 0);
            ReportReady(7UL, Steam());

            Assert.IsTrue(_server.IsRunning, "precondition: the authority is healthy and running");
            Assert.IsTrue(_server.TransferAuthorityTo(7UL),
                "a healthy authority must be able to hand off on demand, with nothing having failed");
            Assert.Greater(_server.AuthorityGeneration, 0u);
        }

        /// <summary>
        /// Fails if target selection is hardcoded. A substituted policy picks an entry the default
        /// ordering would never choose — here the last of three rather than the first.
        /// </summary>
        [Test]
        public void CustomPolicy_CanTransferToAnArbitraryPeer()
        {
            StartServerWithPeer(7UL);
            ConnectPeer(2, 8UL);
            ConnectPeer(3, 9UL);

            _server.DesignateSuccessor(7UL, 0);
            _server.DesignateSuccessor(8UL, 1);
            _server.DesignateSuccessor(9UL, 2);
            ReportReady(7UL, Steam(1), connectionId: 1);
            ReportReady(8UL, Steam(2), connectionId: 2);
            ReportReady(9UL, Steam(3), connectionId: 3);
            _transport.Broadcast_.Clear();

            // The default ordering would promote 7. A policy is entitled to pick 9.
            Assert.IsTrue(_server.TransferAuthorityTo(9UL),
                "the mechanism must honour any ready target, not just the head of the chain");

            var handoffs = SentHandoffs();
            Assert.AreEqual(1, handoffs.Count);
            Assert.AreEqual(9UL, handoffs[0].TargetPeerId,
                "a hardcoded selection would have sent clients to peer 7");
        }

        // -----------------------------------------------------------------------------------
        // Promotion - continuity, which is what makes migration cheaper than transfer
        // -----------------------------------------------------------------------------------

        /// <summary>
        /// The tick continues rather than restarting. That number indexes client state, prediction
        /// buffers and ack history alike, so restarting at 0 invalidates all three at once.
        /// </summary>
        [Test]
        public void Promotion_ContinuesThePreviousTimelineRatherThanRestarting()
        {
            StartServerWithPeer(7UL);
            uint inheritedTick = 5000;

            Assert.IsTrue(_server.PromoteToAuthority(_server.AuthorityGeneration + 1, inheritedTick));

            Assert.AreEqual(inheritedTick, _server.Tick.CurrentTick,
                "a promoted authority must continue the previous host's timeline - clients hold " +
                "state indexed by it");
        }

        /// <summary>
        /// The id allocator moves above everything the previous host issued.
        ///
        /// <para>
        /// Without this the next spawn reissues an id already in use, and two entities share one
        /// wire identity: state for one applied to the other, on every peer, with nothing logged.
        /// This is the single nastiest failure in the whole promotion path because it is completely
        /// silent, so it gets a test that would catch it directly.
        /// </para>
        /// </summary>
        [Test]
        public void Promotion_MovesTheIdAllocatorAboveEveryInheritedEntityId()
        {
            StartServerWithPeer(7UL);

            // Entities carrying ids the PREVIOUS host issued, as a warm successor's registry would
            // hold after receiving them off the wire.
            var inherited = new List<GameObject>();
            foreach (uint id in new uint[] { 4, 17, 900 })
            {
                var go = new GameObject($"Inherited{id}");
                inherited.Add(go);
                var entity = go.AddComponent<NetShiftEntity>();
                entity.NetShiftEntityId = id;
                _server.NetShiftEntities.Register(entity);
            }

            Assert.IsTrue(_server.PromoteToAuthority(_server.AuthorityGeneration + 1, 100));

            uint next = _server.NetShiftEntities.AllocateId();
            Assert.Greater(next, 900u,
                $"the allocator handed out {next}, which collides with an inherited entity id - two " +
                "entities would share one wire identity and neither side would report anything");

            foreach (var go in inherited) GameObject.DestroyImmediate(go);
        }

        /// <summary>
        /// <b>The property that makes migration cheaper than transfer:</b> entity ids are identical
        /// before and after, and the entities are the same scene objects rather than respawned ones.
        /// </summary>
        /// <remarks>
        /// A transfer target shares neither the id space nor the timeline and has to reconcile both.
        /// A warm successor shares both, so it continues. If this test ever has to be weakened to
        /// "the same number of entities exist", the feature has quietly become a transfer.
        /// </remarks>
        [Test]
        public void AdoptingAWorld_KeepsEntityIdentityAndTheSceneObjectsThemselves()
        {
            StartServerWithPeer(7UL);

            // A stand-in for the warm successor's client-side world: entities carrying the previous
            // host's ids, indexed by a registry that is not this server's.
            var sourceGo = new GameObject("SuccessorClient");
            var sourceClient = sourceGo.AddComponent<NetShiftClient>();
            sourceClient.Initialize(new CapturingTransport(), new NetShiftClientConfig());

            var scene = new List<GameObject>();
            var expected = new uint[] { 3, 11, 250 };
            foreach (uint id in expected)
            {
                var go = new GameObject($"Replica{id}");
                scene.Add(go);
                var entity = go.AddComponent<NetShiftEntity>();
                entity.NetShiftEntityId = id;
                entity.Peer = sourceClient;
                sourceClient.NetShiftEntities.Register(entity);
            }

            Assert.IsTrue(_server.AdoptWorldFrom(sourceClient, _server.AuthorityGeneration + 1, 4242));

            foreach (uint id in expected)
            {
                var adopted = _server.NetShiftEntities.Get(id);
                Assert.IsNotNull(adopted,
                    $"entity {id} did not survive adoption - a promoted authority that loses the " +
                    "previous host's ids has performed a transfer, not a migration");
            }

            // Same objects, not copies. A respawn would satisfy the id check above while destroying
            // every client's view of the world.
            for (int i = 0; i < expected.Length; i++)
            {
                var adopted = _server.NetShiftEntities.Get(expected[i]) as NetShiftEntity;
                Assert.IsNotNull(adopted);
                Assert.AreSame(scene[i], adopted.gameObject,
                    "adoption must re-index the existing scene objects, never respawn them");
                Assert.AreSame(_server, adopted.Peer,
                    "an adopted entity must point at its new authority - role behaviour branches on " +
                    "the peer's type, so a stale Peer leaves it behaving as a client-side replica");
            }

            Assert.AreEqual(4242u, _server.Tick.CurrentTick);
            Assert.Greater(_server.NetShiftEntities.AllocateId(), 250u,
                "the allocator must clear the inherited ids after adoption too");

            sourceClient.Shutdown();
            GameObject.DestroyImmediate(sourceGo);
            foreach (var go in scene) GameObject.DestroyImmediate(go);
        }

        /// <summary>
        /// A promotion at a generation that does not supersede what this peer already holds is
        /// refused. An authority nobody considers newest has all its traffic discarded by the very
        /// fence meant to protect it, which is worse than not promoting at all.
        /// </summary>
        [Test]
        public void PromotionAtAStaleGenerationIsRefused()
        {
            StartServerWithPeer(7UL);
            Assert.IsTrue(_server.PromoteToAuthority(10, 100));

            uint tickAfterFirst = _server.Tick.CurrentTick;
            Assert.IsFalse(_server.PromoteToAuthority(10, 999),
                "an equal generation does not supersede - promotion must advance");
            Assert.IsFalse(_server.PromoteToAuthority(9, 999), "an older generation must be refused");

            Assert.AreEqual(tickAfterFirst, _server.Tick.CurrentTick,
                "a refused promotion must not move the timeline either");
        }

        // -----------------------------------------------------------------------------------
        // The default policy, applied
        // -----------------------------------------------------------------------------------

        /// <summary>Every SuccessionDesignate the server put on the wire, as (connectionId, rank).</summary>
        private List<(uint ConnectionId, int Rank)> SentDesignations()
        {
            var found = new List<(uint, int)>();
            var table = new NetShiftCoreNative.WireSubMessage[MessageHeader.MAX_SUBMESSAGES_PER_DATAGRAM];
            foreach (var (connectionId, data, _) in _transport.Sent)
            {
                int count = MessageHeader.Read(new ArraySegment<byte>(data), table, out _, out _);
                for (int i = 0; i < count; i++)
                {
                    if ((MessageType)table[i].MsgType != MessageType.SuccessionDesignate) continue;
                    var msg = NetShiftSerializer.Deserialize<SuccessionDesignateMessage>(
                        new ArraySegment<byte>(data, (int)table[i].PayloadOffset, (int)table[i].PayloadLen));
                    found.Add((connectionId, msg.Rank));
                }
            }
            return found;
        }

        [Test]
        public void RefreshSuccession_DesignatesUpToTheConfiguredDepth()
        {
            StartServerWithPeer(7UL);
            ConnectPeer(2, 8UL);
            ConnectPeer(3, 9UL);
            _server.SuccessionDepth = 2;
            _transport.Sent.Clear();

            Assert.IsTrue(_server.RefreshSuccession(), "the first refresh must populate an empty chain");
            Assert.AreEqual(2, _server.Succession.Count,
                "the chain must be bounded by SuccessionDepth, not by the peer count");

            // Designation is buffered Reliable, not Immediate - warming up is proactive, not urgent -
            // so it does not reach the transport until a tick flushes the output buffer.
            _server.PlaybackTick();
            Assert.AreEqual(2, SentDesignations().Count, "each newly designated peer is told to warm up");
        }

        /// <summary>
        /// A refresh that selects the same peers must not re-designate them.
        ///
        /// <para>
        /// Re-designating a warm peer makes it warm up <i>again</i> — on Unity Relay, request a
        /// fresh cloud allocation. A succession that churned its allocations on every refresh would
        /// be worse than no succession at all, and the symptom would be a successor that is
        /// intermittently not ready at exactly the moment it is needed.
        /// </para>
        /// </summary>
        [Test]
        public void RefreshSuccession_DoesNotReDesignateAlreadyWarmPeers()
        {
            StartServerWithPeer(7UL);
            ConnectPeer(2, 8UL);
            _server.SuccessionDepth = 2;

            Assert.IsTrue(_server.RefreshSuccession());
            _server.PlaybackTick();
            Assert.AreEqual(2, SentDesignations().Count,
                "control: the first refresh really did designate, so a later count of 0 means " +
                "'did not re-designate' rather than 'nothing was ever flushed'");

            _transport.Sent.Clear();

            Assert.IsFalse(_server.RefreshSuccession(),
                "a refresh that changes nothing must report no change, so callers can skip the fan-out");
            _server.PlaybackTick();
            Assert.AreEqual(0, SentDesignations().Count,
                "an unchanged chain must produce no designations - re-warming costs a relay allocation");
        }

        [Test]
        public void RefreshSuccession_DropsPeersThePolicyNoLongerWants()
        {
            StartServerWithPeer(7UL);
            ConnectPeer(2, 8UL);
            _server.SuccessionDepth = 2;
            Assert.IsTrue(_server.RefreshSuccession());
            Assert.AreEqual(2, _server.Succession.Count);

            // Narrowing the depth is the simplest thing that makes the policy want fewer peers.
            _server.SuccessionDepth = 1;
            Assert.IsTrue(_server.RefreshSuccession());
            Assert.AreEqual(1, _server.Succession.Count);
        }

        /// <summary>
        /// D8: a null policy disables automatic management entirely, leaving a game that drives
        /// designation and transfer itself completely unmolested.
        /// </summary>
        [Test]
        public void ANullPolicyLeavesTheChainEntirelyToTheGame()
        {
            StartServerWithPeer(7UL);
            _server.SuccessionPolicy = null;

            Assert.IsFalse(_server.RefreshSuccession(), "no policy means nothing to apply");
            Assert.AreEqual(0, _server.Succession.Count);

            // And manual designation still works, untouched by the absent policy.
            _server.DesignateSuccessor(7UL, 0);
            Assert.AreEqual(1, _server.Succession.Count);
            Assert.IsFalse(_server.RefreshSuccession(),
                "a null policy must not clear a chain the game built by hand");
            Assert.AreEqual(1, _server.Succession.Count);
        }

        // -----------------------------------------------------------------------------------
        // D9 - a returning host rejoins; whether it re-hosts is the game's call
        // -----------------------------------------------------------------------------------

        /// <summary>
        /// Asserts both halves of D9, because the library must encode neither preference.
        ///
        /// <para>
        /// Demotion is <b>mandatory</b>: an authority that sees a higher generation has been
        /// superseded, two authorities cannot coexist, and its own state has already diverged from
        /// the live one. That is correctness, not policy, so it is not overridable.
        /// </para>
        /// <para>
        /// Re-promotion is <b>permitted</b> and needs no special case: it is an ordinary transfer at
        /// a higher generation. A test that only asserted the demotion would leave the library free
        /// to have quietly blacklisted the returning peer.
        /// </para>
        /// </summary>
        [Test]
        public void ReturningHost_IsForcedToStandDown_AndMayStillBeRepromoted()
        {
            var peer = StartServerWithPeer(7UL);
            _server.DesignateSuccessor(7UL, 0);
            ReportReady(7UL, Steam());

            uint superseded = 0;
            int supersessions = 0;
            _server.OnSuperseded += g => { superseded = g; supersessions++; };

            // Someone else promoted: traffic arrives stamped with a generation above ours.
            uint higher = _server.AuthorityGeneration + 5;
            byte[] payload = NetShiftSerializer.Serialize(new InputBatchMessage { HistoryCount = 0 });
            byte[] datagram = System.Buffers.ArrayPool<byte>.Shared.Rent(
                MessageHeader.HEADER_SIZE + payload.Length);
            int total = MessageHeader.Write(
                datagram, 0, MessageType.Input, 0, 0, higher, new ArraySegment<byte>(payload));
            _server.Router.RouteAll(peer, 1, new ArraySegment<byte>(datagram, 0, total));

            Assert.AreEqual(1, supersessions,
                "an authority that sees a higher generation MUST be told it has been superseded - " +
                "this half is correctness and is not the game's choice");
            Assert.AreEqual(higher, superseded);
            Assert.AreEqual(higher, _server.AuthorityGeneration,
                "the demoting peer must adopt the newer generation, or it would keep stamping stale traffic");

            // The other half: nothing about having been superseded blacklists this peer. Handing
            // authority back is an ordinary transfer at a higher generation still.
            Assert.IsTrue(_server.TransferAuthorityTo(7UL),
                "a peer that was superseded must remain eligible - the library must not encode a " +
                "preference either way about a returning host re-hosting");
            Assert.Greater(_server.AuthorityGeneration, higher);

            System.Buffers.ArrayPool<byte>.Shared.Return(datagram);
        }

        // -----------------------------------------------------------------------------------
        // Readiness gating
        // -----------------------------------------------------------------------------------

        /// <summary>
        /// Designation is not readiness. Promoting into a peer that has not finished warming - no
        /// dormant context, no live relay allocation - produces exactly the visible break the
        /// feature exists to remove.
        /// </summary>
        [Test]
        public void ATransferToADesignatedButUnwarmedPeerIsRefused()
        {
            StartServerWithPeer(7UL);
            _server.DesignateSuccessor(7UL, 0);
            _transport.Broadcast_.Clear();

            uint before = _server.AuthorityGeneration;
            Assert.IsFalse(_server.TransferAuthorityTo(7UL),
                "a designated-but-unwarmed successor must not be promoted into");
            Assert.AreEqual(before, _server.AuthorityGeneration,
                "a refused transfer must not advance the generation");
            Assert.AreEqual(0, SentHandoffs().Count,
                "a refused transfer must not tell clients to go anywhere");
        }

        [Test]
        public void ATransferToAPeerOutsideTheSuccessionIsRefused()
        {
            StartServerWithPeer(7UL);
            Assert.IsFalse(_server.TransferAuthorityTo(999UL));
            Assert.AreEqual(0, SentHandoffs().Count);
        }

        [Test]
        public void AReadyReportWithAMalformedCredentialDoesNotMarkThePeerReady()
        {
            StartServerWithPeer(7UL);
            _server.DesignateSuccessor(7UL, 0);

            // SteamIdentity with no SteamID names nobody - accepting it would put an undialable
            // entry in every client's pre-held succession list.
            ReportReady(7UL, new HandoffCredential
            {
                Kind = HandoffCredentialKind.SteamIdentity,
                SteamId = 0,
                Payload = Array.Empty<byte>(),
            });

            Assert.IsFalse(_server.TransferAuthorityTo(7UL),
                "a peer whose credential cannot be dialled is not ready, whatever it reported");
        }

        [Test]
        public void TheSuccessionReportsReadinessPerPeer()
        {
            StartServerWithPeer(7UL);
            _server.DesignateSuccessor(7UL, 0);

            var before = _server.Succession;
            Assert.AreEqual(1, before.Count);
            Assert.AreEqual(7UL, before[0].PeerId);
            Assert.IsFalse(before[0].Ready, "designation alone is not readiness");

            ReportReady(7UL, Steam());
            Assert.IsTrue(_server.Succession[0].Ready);

            Assert.IsTrue(_server.RemoveSuccessor(7UL));
            Assert.AreEqual(0, _server.Succession.Count);
            Assert.IsFalse(_server.RemoveSuccessor(7UL));
        }
    }
}
