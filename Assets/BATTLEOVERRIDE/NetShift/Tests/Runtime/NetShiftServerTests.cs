using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using Unity.Collections;
using System;
using System.Collections.Generic;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class NetShiftServerTests
    {
        private class MockTransport : ITransport
        {
            public bool Started = false;
            public bool Active = false;
            public List<TransportEvent> PolledEvents = new List<TransportEvent>();
            public List<(uint connectionId, byte[] data, SendMode mode)> SentPackets = new List<(uint, byte[], SendMode)>();
            public List<(byte[] data, SendMode mode)> BroadcastedPackets = new List<(byte[], SendMode)>();

            public void StartServer() { Started = true; Active = true; }
            public void ConnectClient() {}
            public void Shutdown() { Active = false; }
            public bool IsActive => Active;
            public void Poll(List<TransportEvent> events)
            {
                events.AddRange(PolledEvents);
                PolledEvents.Clear();
            }
            public void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
            {
                Send(connectionId, new ArraySegment<byte>(ownedBuffer, 0, length), mode);
                System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
            }

            public void Send(uint connectionId, ArraySegment<byte> data, SendMode mode)
            {
                var copy = new byte[data.Count];
                if (data.Array != null)
                {
                    Buffer.BlockCopy(data.Array, data.Offset, copy, 0, data.Count);
                }
                SentPackets.Add((connectionId, copy, mode));
            }
            public void Broadcast(ArraySegment<byte> data, SendMode mode)
            {
                var copy = new byte[data.Count];
                if (data.Array != null)
                {
                    Buffer.BlockCopy(data.Array, data.Offset, copy, 0, data.Count);
                }
                BroadcastedPackets.Add((copy, mode));
            }
            public void Disconnect(uint connectionId) {}
            public float GetRoundTripTime(uint connectionId) => 0f;
            public float GetPacketLoss(uint connectionId) => 0f;

            /// <summary>Test hook: null by default (matches every other mock transport - "asserts
            /// nothing"), settable per test to simulate a transport that vouches for an identity.</summary>
            public AssertedIdentity? IdentityToAssert;
            public AssertedIdentity? GetAssertedIdentity(uint connectionId) => IdentityToAssert;
            public void SetConnectionToken(uint connectionId, object token) {}
            public object GetConnectionToken(uint connectionId) => null;
            public string TransportName => "MockTransport";
            public void Dispose() {}
        }

        private class MockAoiFilter : IAoiLogicFilter
        {
            public bool JobScheduled = false;
            public uint FilteredId = 0;

            public Unity.Jobs.JobHandle ScheduleAoiFilterJob(
                uint tick, 
                int peerCount, 
                int maxEntitiesPerPeer, 
                NativeArray<uint> peerVisibleEntities, 
                NativeArray<int> peerVisibleCounts, 
                Unity.Jobs.JobHandle dependency)
            {
                JobScheduled = true;
                dependency.Complete();
                if (peerVisibleEntities.Length > 0)
                {
                    FilteredId = peerVisibleEntities[0];
                    peerVisibleEntities[0] = 0; // Filtered out!
                }
                return dependency;
            }
        }

        [Test]
        public void NetShiftServer_CanBeCreated()
        {
            var go = new GameObject();
            var server = go.AddComponent<NetShiftServer>();
            Assert.IsNotNull(server);
            GameObject.DestroyImmediate(go);
        }

        [Test]
        public void NetShiftServer_InitializationAndShutdown()
        {
            var go = new GameObject("Server");
            var server = go.AddComponent<NetShiftServer>();
            var transport = new MockTransport();
            var config = new NetShiftServerConfig();

            server.Initialize(transport, config);
            Assert.IsFalse(server.IsRunning);

            server.StartServer();
            Assert.IsTrue(server.IsRunning);
            Assert.IsTrue(transport.Started);
            Assert.IsNotNull(server.Connections);

            server.Shutdown();
            Assert.IsFalse(server.IsRunning);
            Assert.IsFalse(transport.Active);

            GameObject.DestroyImmediate(go);
        }

        /// <summary>
        /// Builds a datagram carrying a single Auth sub-message, the way a client's
        /// NetShiftClient.Authenticate would put it on the wire. Rented from the shared pool because
        /// NetShiftServer disposes every processed transport event back into it.
        /// </summary>
        private static ArraySegment<byte> BuildAuthDatagram(ulong playerId, byte[] passwordProof = null)
        {
            var authMsg = new AuthMessage
            {
                Role = AuthRole.Client,
                PlayerId = playerId,
                SessionToken = Guid.NewGuid(),
                ClientVersion = 1,
                PasswordProof = passwordProof
            };

            byte[] payload = NetShiftSerializer.Serialize(authMsg);
            byte[] datagram = System.Buffers.ArrayPool<byte>.Shared.Rent(
                MessageHeader.HEADER_SIZE + payload.Length);
            int totalSize = MessageHeader.Write(
                datagram, 0, MessageType.Auth, 0, 0, 0, new ArraySegment<byte>(payload));
            return new ArraySegment<byte>(datagram, 0, totalSize);
        }

        /// <summary>
        /// Walks every sub-message of every datagram the server sent - a datagram packs several
        /// sub-messages behind one envelope header, so the one being looked for is not necessarily
        /// first.
        /// </summary>
        private static IEnumerable<(MessageType Type, ArraySegment<byte> Payload)> SentSubMessages(MockTransport transport)
        {
            var table = new NetShiftCoreNative.WireSubMessage[MessageHeader.MAX_SUBMESSAGES_PER_DATAGRAM];
            foreach (var packet in transport.SentPackets)
            {
                byte[] data = packet.data;
                int count = MessageHeader.Read(new ArraySegment<byte>(data), table, out _, out _);
                for (int i = 0; i < count; i++)
                {
                    yield return (
                        (MessageType)table[i].MsgType,
                        new ArraySegment<byte>(data, (int)table[i].PayloadOffset, (int)table[i].PayloadLen));
                }
            }
        }

        private static byte[] ReadAuthNonce(MockTransport transport)
        {
            foreach (var (type, payload) in SentSubMessages(transport))
            {
                if (type != MessageType.ShardChallenge) continue;
                return NetShiftSerializer.Deserialize<ShardChallengeMessage>(payload).Nonce;
            }
            return null;
        }

        [Test]
        public void NetShiftServer_HandleAuth_RejectsClientWithWrongServerPassword()
        {
            var go = new GameObject("Server");
            var server = go.AddComponent<NetShiftServer>();
            var transport = new MockTransport();
            server.Initialize(transport, new NetShiftServerConfig { HandshakeTimeoutTicks = 100, ServerPassword = "correct-horse" });
            server.StartServer();

            int readyCount = 0;
            server.OnClientReady += _ => readyCount++;

            transport.PolledEvents.Add(TransportEvent.Connected(1));
            server.PlaybackTick();

            byte[] nonce = ReadAuthNonce(transport);
            Assert.IsNotNull(nonce, "the server must issue an auth challenge on connect when ServerPassword is configured");

            byte[] wrongProof = ShardAuthUtility.ComputeMac("wrong-password", nonce, 42UL);
            transport.PolledEvents.Add(TransportEvent.DataReceived(1, BuildAuthDatagram(42UL, wrongProof)));
            server.PlaybackTick();

            Assert.AreEqual(0, readyCount, "a client presenting the wrong server password must not be authenticated.");
            var connection = server.Connections.GetByConnectionId(1);
            Assert.IsTrue(connection == null || !connection.HasAuthenticated);

            server.Shutdown();
            GameObject.DestroyImmediate(go);
        }

        [Test]
        public void NetShiftServer_HandleAuth_AcceptsClientWithCorrectServerPassword()
        {
            var go = new GameObject("Server");
            var server = go.AddComponent<NetShiftServer>();
            var transport = new MockTransport();
            server.Initialize(transport, new NetShiftServerConfig { HandshakeTimeoutTicks = 100, ServerPassword = "correct-horse" });
            server.StartServer();

            PeerConnection readyPeer = null;
            server.OnClientReady += peer => readyPeer = peer;

            transport.PolledEvents.Add(TransportEvent.Connected(1));
            server.PlaybackTick();

            byte[] nonce = ReadAuthNonce(transport);
            Assert.IsNotNull(nonce);

            byte[] correctProof = ShardAuthUtility.ComputeMac("correct-horse", nonce, 42UL);
            transport.PolledEvents.Add(TransportEvent.DataReceived(1, BuildAuthDatagram(42UL, correctProof)));
            server.PlaybackTick();

            Assert.IsNotNull(readyPeer, "a client presenting the correct server password must be authenticated.");
            Assert.AreEqual(42UL, readyPeer.PlayerId);

            server.Shutdown();
            GameObject.DestroyImmediate(go);
        }

        /// <summary>
        /// Regression guard: admin roles are granted only from the transport-asserted identity
        /// allowlist, never from anything the client claims - AuthMessage carries no role-request
        /// field at all, but this guards against a future regression that reads PlayerId or some
        /// other client-supplied value for the grant instead of the asserted identity.
        /// </summary>
        [Test]
        public void NetShiftServer_HandleAuth_GrantsAdminRoleOnlyFromAssertedIdentityAllowlist()
        {
            var go = new GameObject("Server");
            var server = go.AddComponent<NetShiftServer>();
            var transport = new MockTransport();
            var config = new NetShiftServerConfig { HandshakeTimeoutTicks = 100 };
            config.AdminAllowlist.Add(777UL);
            server.Initialize(transport, config);
            server.StartServer();

            PeerConnection readyPeer = null;
            server.OnClientReady += peer => readyPeer = peer;

            transport.PolledEvents.Add(TransportEvent.Connected(1));
            server.PlaybackTick();

            // The client CLAIMS PlayerId 777 (the allowlisted value) itself, with no transport
            // asserting anything. This must NOT be enough to grant Admin.
            transport.PolledEvents.Add(TransportEvent.DataReceived(1, BuildAuthDatagram(777UL)));
            server.PlaybackTick();

            Assert.IsNotNull(readyPeer);
            Assert.AreEqual(PeerRole.Player, readyPeer.Role, "a client-claimed PlayerId matching the allowlist must not grant Admin - only a transport-asserted identity may.");

            server.Shutdown();
            GameObject.DestroyImmediate(go);
        }

        [Test]
        public void NetShiftServer_HandleAuth_GrantsAdminRoleFromAssertedIdentityAllowlist()
        {
            var go = new GameObject("Server");
            var server = go.AddComponent<NetShiftServer>();
            var transport = new MockTransport();
            var config = new NetShiftServerConfig { HandshakeTimeoutTicks = 100 };
            config.AdminAllowlist.Add(777UL);
            server.Initialize(transport, config);
            server.StartServer();

            PeerConnection readyPeer = null;
            server.OnClientReady += peer => readyPeer = peer;

            transport.PolledEvents.Add(TransportEvent.Connected(1));
            server.PlaybackTick();

            // The transport itself asserts identity 777 (e.g. a SteamID) for this connection; the
            // client's own claimed PlayerId (42) is irrelevant and gets overridden per item B.
            transport.IdentityToAssert = new AssertedIdentity(777UL, IdentityProvenance.SteamId);
            transport.PolledEvents.Add(TransportEvent.DataReceived(1, BuildAuthDatagram(42UL)));
            server.PlaybackTick();

            Assert.IsNotNull(readyPeer);
            Assert.AreEqual(PeerRole.Admin, readyPeer.Role, "a transport-asserted identity on the allowlist must grant Admin.");

            server.Shutdown();
            GameObject.DestroyImmediate(go);
        }

        [Test]
        public void NetShiftServer_ClientConnectionAndAuthenticationFlow()
        {
            var go = new GameObject("Server");
            var server = go.AddComponent<NetShiftServer>();
            var transport = new MockTransport();
            var config = new NetShiftServerConfig
            {
                HandshakeTimeoutTicks = 100
            };

            server.Initialize(transport, config);
            server.StartServer();

            // Captured rather than asserted inside the handler: NUnit assertion failures raised on
            // an event callback are swallowed by MessageRouter.DispatchToHandler, so an assert in
            // there cannot fail the test.
            PeerConnection readyPeer = null;
            int readyCount = 0;
            server.OnClientReady += peer => { readyPeer = peer; readyCount++; };

            // Simulate transport connection event
            transport.PolledEvents.Add(TransportEvent.Connected(1));
            server.PlaybackTick(); // Process Poll events

            var connection = server.Connections.GetByConnectionId(1);
            Assert.IsNotNull(connection);

            // Renet validates the connect token during its native handshake, so a peer reaching the
            // C# layer is already transport-authenticated and enters PeerState.Connected directly.
            Assert.AreEqual(PeerState.Connected, connection.State, "Should be authenticated automatically by native transport");

            // Transport-authenticated is not application-authenticated. OnClientReady deliberately
            // waits for the AuthMessage, because that is what carries the PlayerId - HandleAuth
            // assigns peer.PlayerId and claims the PlayerManager slot before raising the event, and
            // every subscriber (entity spawning, AOI ranges, MatchRecorder) depends on it being set.
            Assert.IsFalse(connection.HasAuthenticated, "Peer must not count as authenticated before its AuthMessage arrives.");
            Assert.IsNull(readyPeer, "OnClientReady must not fire on the transport Connected event alone - the PlayerId is not known yet.");

            transport.PolledEvents.Add(TransportEvent.DataReceived(1, BuildAuthDatagram(42UL)));
            server.PlaybackTick();

            Assert.AreEqual(1, readyCount, "OnClientReady should fire exactly once, when the AuthMessage is processed.");
            Assert.AreEqual(1u, readyPeer.ConnectionId);
            Assert.AreEqual(42UL, readyPeer.PlayerId, "OnClientReady must hand subscribers a peer whose PlayerId is already assigned.");
            Assert.IsTrue(connection.HasAuthenticated);
            Assert.IsNull(readyPeer.PlayerIdProvenance, "No transport asserted an identity here, so PlayerId is an unverified client claim.");

            // Cleanup
            server.Shutdown();
            GameObject.DestroyImmediate(go);
        }

        /// <summary>
        /// Regression guard for the asserted-identity precedence rule (docs/NetShift_Transport_Plan.md
        /// item B): a transport that vouches for a connection's identity must override whatever the
        /// client claims in its own AuthMessage, not merely be checked against it. Without this,
        /// multiplexing a Steam or netcode.io backend alongside an unauthenticated one would let a
        /// modified client on the trusted backend still self-assign its PlayerId.
        /// </summary>
        [Test]
        public void NetShiftServer_HandleAuth_PrefersTransportAssertedIdentityOverClientClaim()
        {
            var go = new GameObject("Server");
            var server = go.AddComponent<NetShiftServer>();
            var transport = new MockTransport();
            var config = new NetShiftServerConfig { HandshakeTimeoutTicks = 100 };

            server.Initialize(transport, config);
            server.StartServer();

            PeerConnection readyPeer = null;
            server.OnClientReady += peer => readyPeer = peer;

            transport.PolledEvents.Add(TransportEvent.Connected(1));
            server.PlaybackTick();

            // The transport asserts a SteamID for this connection; the client's AuthMessage claims a
            // different PlayerId entirely (as a modified client attempting to self-assign would).
            transport.IdentityToAssert = new AssertedIdentity(777UL, IdentityProvenance.SteamId);
            transport.PolledEvents.Add(TransportEvent.DataReceived(1, BuildAuthDatagram(42UL)));
            server.PlaybackTick();

            Assert.IsNotNull(readyPeer);
            Assert.AreEqual(777UL, readyPeer.PlayerId, "The transport-asserted identity must override the client's claimed PlayerId.");
            Assert.AreEqual(IdentityProvenance.SteamId, readyPeer.PlayerIdProvenance, "The peer must record where its PlayerId actually came from.");

            server.Shutdown();
            GameObject.DestroyImmediate(go);
        }

        [Test]
        public void NetShiftServer_AoiFilterIntegration()
        {
            var go = new GameObject("Server");
            var server = go.AddComponent<NetShiftServer>();
            var transport = new MockTransport();
            var config = new NetShiftServerConfig
            {
                DimensionMode = AoiDimensionMode.QuadTree2D
            };

            server.Initialize(transport, config);
            server.StartServer();

            // Register Client
            server.Connections.AddConnection(1, 0);
            server.Connections.Authenticate(1, "1");
            server.Players.TryAuthenticatePlayer(1, new AuthMessage { Role = AuthRole.Client, PlayerId = 1, SessionToken = System.Guid.NewGuid() }, out _);

            // Setup entities
            var entityGo = new GameObject("Entity");
            var identity = entityGo.AddComponent<NetShiftEntity>();
            identity.ServerInitialize(server);
            server.NetShiftEntities.Unregister(identity.NetShiftEntityId);
            typeof(NetShiftEntity)
                .GetProperty("NetShiftEntityId")
                ?.SetValue(identity, 101u);
            server.NetShiftEntities.Register(identity);

            // Register AOI filter
            var aoiFilter = new MockAoiFilter();
            server.AoiLogicFilter = aoiFilter;

            // Trigger broadcast
            server.PlaybackTick(); // Broadcaster will be called on snapshots

            // Since server has a tick rate, Broadcaster runs on snapshot ticks. Let's make it run manually or via PlaybackTick
            // We can construct Broadcaster directly or let server run it
            var broadcaster = new ServerSnapshotBroadcaster(server);
            broadcaster.Broadcast(server.Tick.CurrentTick);

            Assert.IsTrue(aoiFilter.JobScheduled, "Custom AOI logic filter job should have been scheduled");
            Assert.AreEqual(101u, aoiFilter.FilteredId, "Filter should have intercepted the visible entity ID");

            broadcaster.Dispose();
            GameObject.DestroyImmediate(entityGo);
            server.Shutdown();
            GameObject.DestroyImmediate(go);
        }

        [Test]
        public void NetShiftServer_SendMessageImmediate_BypassesQueueAndDispatches()
        {
            var go = new GameObject("Server");
            var server = go.AddComponent<NetShiftServer>();
            var transport = new MockTransport();
            var config = new NetShiftServerConfig();

            server.Initialize(transport, config);
            server.StartServer();

            // Register a client connection
            server.Connections.AddConnection(1, 0);
            server.Connections.Authenticate(1, "1");
            server.Players.TryAuthenticatePlayer(1, new AuthMessage { Role = AuthRole.Client, PlayerId = 1, SessionToken = System.Guid.NewGuid() }, out _);

            // Verify queue is empty before send
            Assert.AreEqual(0, transport.SentPackets.Count);

            // Send standard message (queued)
            server.SendMessage(1, MessageType.Ack, SendMode.Unreliable);
            Assert.AreEqual(0, transport.SentPackets.Count, "Standard message should be queued, not sent immediately");

            // Send immediate message (bypassed)
            server.SendMessage(1, MessageType.Ack, SendMode.Unreliable | SendMode.Immediate);
            Assert.AreEqual(1, transport.SentPackets.Count, "Immediate message should bypass queue and be dispatched instantly");
            Assert.AreEqual(SendMode.Unreliable | SendMode.Immediate, transport.SentPackets[0].mode);

            // Broadcast immediate message (bypassed)
            server.BroadcastMessage(MessageType.Ack, SendMode.Unreliable | SendMode.Immediate);
            Assert.AreEqual(1, transport.BroadcastedPackets.Count, "Immediate broadcast should bypass queue and be dispatched instantly");

            server.Shutdown();
            GameObject.DestroyImmediate(go);
        }
    }
}
