// [NetShift LLAPI]
#if UNITY_TRANSPORT
using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// Covers the two compile-breaking defects fixed in UnityRelayTransport against the installed
    /// com.unity.transport 2.7.3: NetworkDriver.Create(RelayNetworkParameter) no longer existing,
    /// and NetworkConnection.InternalId no longer being public (this transport now mints its own
    /// connectionId instead of reading UTP's).
    ///
    /// This drives the class in its "Direct Connection Fallback" mode - real UTP sockets over
    /// loopback UDP, no Unity Relay allocation involved. That proves the connection-id plumbing and
    /// the class compiles and functions against the current UTP API. It does NOT prove Relay
    /// routing, SDR, or anything cloud-allocation-dependent - there is no local/offline Relay
    /// emulator to test against, and claiming this covers Relay itself would be exactly the silent
    /// "degrades to a direct connection while claiming to exercise a platform backend" failure mode
    /// CLAUDE.md warns against.
    /// </summary>
    [TestFixture]
    public class UnityRelayTransportTests
    {
        private static IEnumerator PumpUntil(Func<bool> condition, UnityRelayTransport a, UnityRelayTransport b, List<TransportEvent> eventsA, List<TransportEvent> eventsB, int maxFrames = 300)
        {
            for (int i = 0; i < maxFrames && !condition(); i++)
            {
                a.Poll(eventsA);
                b.Poll(eventsB);
                yield return null;
            }
        }

        [UnityTest]
        public IEnumerator DirectConnection_ConnectsSendsAndDisconnects()
        {
            var serverGo = new GameObject("UnityRelayTransport_Server");
            var server = serverGo.AddComponent<UnityRelayTransport>();
            // This transport's API has no "let the OS pick a free port" option, so use a fixed high
            // port unlikely to collide with anything else on the test machine.
            server.Port = 28471;

            var clientGo = new GameObject("UnityRelayTransport_Client");
            var client = clientGo.AddComponent<UnityRelayTransport>();
            client.Address = "127.0.0.1";
            client.Port = 28471;

            server.StartServer();
            client.ConnectClient();

            var serverEvents = new List<TransportEvent>();
            var clientEvents = new List<TransportEvent>();

            uint serverSideConnId = 0;
            bool serverSawConnect = false;
            bool clientSawConnect = false;

            yield return PumpUntil(() =>
            {
                foreach (var evt in serverEvents)
                {
                    if (evt.Type == TransportEventType.Connected)
                    {
                        serverSideConnId = evt.ConnectionId;
                        serverSawConnect = true;
                    }
                }
                foreach (var evt in clientEvents)
                {
                    if (evt.Type == TransportEventType.Connected) clientSawConnect = true;
                }
                return serverSawConnect && clientSawConnect;
            }, server, client, serverEvents, clientEvents);

            Assert.IsTrue(serverSawConnect, "Server never observed a Connected event over real UTP loopback sockets.");
            Assert.IsTrue(clientSawConnect, "Client never observed a Connected event over real UTP loopback sockets.");
            // This is the regression guard for the InternalId removal: the id the server hands back
            // for Send/Disconnect must be NetShift's own minted id (>= 1, per AddConnection), not a
            // coincidental UTP internal slot index that happened to still compile as an int cast.
            Assert.GreaterOrEqual(serverSideConnId, 1u);

            serverEvents.Clear();
            clientEvents.Clear();

            byte[] payload = { 11, 22, 33, 44 };
            client.Send(0, new ArraySegment<byte>(payload), SendMode.Reliable);

            bool serverGotData = false;
            yield return PumpUntil(() =>
            {
                foreach (var evt in serverEvents)
                {
                    if (evt.Type == TransportEventType.DataReceived && evt.Data.Count == payload.Length)
                    {
                        bool match = true;
                        for (int i = 0; i < payload.Length; i++)
                        {
                            if (evt.Data.Array[evt.Data.Offset + i] != payload[i]) { match = false; break; }
                        }
                        if (match) serverGotData = true;
                    }
                }
                return serverGotData;
            }, server, client, serverEvents, clientEvents);

            Assert.IsTrue(serverGotData, "Server did not receive the payload sent by the client over the connection-id-addressed Send path.");

            server.Disconnect(serverSideConnId);

            bool clientSawDisconnect = false;
            yield return PumpUntil(() =>
            {
                foreach (var evt in clientEvents)
                {
                    if (evt.Type == TransportEventType.Disconnected) clientSawDisconnect = true;
                }
                return clientSawDisconnect;
            }, server, client, serverEvents, clientEvents);

            Assert.IsTrue(clientSawDisconnect, "Client never observed the server-initiated Disconnect.");

            server.Shutdown();
            client.Shutdown();
            GameObject.DestroyImmediate(serverGo);
            GameObject.DestroyImmediate(clientGo);
        }

        /// <summary>
        /// More reliable payloads than UTP's 32-packet window, sent without polling in between. UTP
        /// refuses the excess with NetworkSendQueueFull; every payload must still arrive, in order.
        /// </summary>
        [UnityTest]
        public IEnumerator DirectConnection_ReliableBurstPastTheWindow_ArrivesInOrder()
        {
            const int Burst = 100;
            var serverGo = new GameObject("UnityRelayTransport_Server3");
            var server = serverGo.AddComponent<UnityRelayTransport>();
            server.Port = 28473;
            var clientGo = new GameObject("UnityRelayTransport_Client3");
            var client = clientGo.AddComponent<UnityRelayTransport>();
            client.Address = "127.0.0.1";
            client.Port = 28473;
            server.StartServer();
            client.ConnectClient();

            var serverEvents = new List<TransportEvent>();
            var clientEvents = new List<TransportEvent>();
            uint connId = 0;
            bool clientConnected = false;
            yield return PumpUntil(() =>
            {
                foreach (var evt in serverEvents) if (evt.Type == TransportEventType.Connected) connId = evt.ConnectionId;
                foreach (var evt in clientEvents) if (evt.Type == TransportEventType.Connected) clientConnected = true;
                return connId != 0 && clientConnected;
            }, server, client, serverEvents, clientEvents);
            Assert.AreNotEqual(0u, connId);
            Assert.IsTrue(clientConnected);

            Assert.AreEqual("127.0.0.1", ((IAddressableTransport)server).GetRemoteAddress(connId));
            Assert.IsNull(server.GetRemoteAddress(connId + 1), "An unknown connection has no address.");

            Assert.IsFalse(server.HasDeferredReliable(connId));
            for (int i = 0; i < Burst; i++) server.Send(connId, new ArraySegment<byte>(new[] { (byte)i }), SendMode.Reliable);
            Assert.IsTrue(server.HasDeferredReliable(connId), "The burst never filled the window, so this test is vacuous.");

            var received = new List<byte>();
            clientEvents.Clear();
            for (int frame = 0; frame < 600 && received.Count < Burst; frame++)
            {
                server.Poll(serverEvents);
                client.Poll(clientEvents);
                foreach (var evt in clientEvents)
                {
                    if (evt.Type != TransportEventType.DataReceived) continue;
                    received.Add(evt.Data.Array[evt.Data.Offset]);
                    evt.Dispose();
                }
                yield return null;
            }

            Assert.AreEqual(Burst, received.Count, "Reliable payloads refused by a full window were lost.");
            for (int i = 0; i < Burst; i++) Assert.AreEqual((byte)i, received[i], "Reliable payloads arrived out of order.");
            Assert.IsFalse(server.HasDeferredReliable(connId));

            server.Shutdown();
            client.Shutdown();
            GameObject.DestroyImmediate(serverGo);
            GameObject.DestroyImmediate(clientGo);
        }

        [UnityTest]
        public IEnumerator DirectConnection_ReusesFreedSlot_WithoutIdCollision()
        {
            // Regression guard for CleanUpStaleConnections' swap-back now touching a second parallel
            // array (m_ConnectionIds) alongside m_ConnectionTokens: a bug there would either throw
            // (array index mismatch) or hand a stale id to the next connection accepted into the
            // freed slot.
            var serverGo = new GameObject("UnityRelayTransport_Server2");
            var server = serverGo.AddComponent<UnityRelayTransport>();
            server.Port = 28472;

            var client1Go = new GameObject("UnityRelayTransport_Client2a");
            var client1 = client1Go.AddComponent<UnityRelayTransport>();
            client1.Address = "127.0.0.1";
            client1.Port = 28472;

            server.StartServer();
            client1.ConnectClient();

            var serverEvents = new List<TransportEvent>();
            var client1Events = new List<TransportEvent>();

            uint firstConnId = 0;
            yield return PumpUntil(() =>
            {
                foreach (var evt in serverEvents)
                {
                    if (evt.Type == TransportEventType.Connected) firstConnId = evt.ConnectionId;
                }
                return firstConnId != 0;
            }, server, client1, serverEvents, client1Events);

            Assert.AreNotEqual(0u, firstConnId);

            server.Disconnect(firstConnId);
            serverEvents.Clear();
            bool serverSawDisconnect = false;
            yield return PumpUntil(() =>
            {
                foreach (var evt in serverEvents)
                {
                    if (evt.Type == TransportEventType.Disconnected && evt.ConnectionId == firstConnId) serverSawDisconnect = true;
                }
                return serverSawDisconnect;
            }, server, client1, serverEvents, client1Events);

            // PumpUntil also returns when it runs out of frames, so without this assertion the slot was
            // never freed and the rest of the test proved nothing about reuse.
            Assert.IsTrue(serverSawDisconnect, "The server never observed its own Disconnect, so the peer stays connected for good.");

            // Reported once, and a second close of the released handle is a no-op.
            server.Disconnect(firstConnId);
            for (int i = 0; i < 10; i++)
            {
                server.Poll(serverEvents);
                Assert.IsEmpty(serverEvents, "The closed handle must be reported exactly once.");
                client1.Poll(client1Events);
                yield return null;
            }

            client1.Shutdown();
            GameObject.DestroyImmediate(client1Go);

            var client2Go = new GameObject("UnityRelayTransport_Client2b");
            var client2 = client2Go.AddComponent<UnityRelayTransport>();
            client2.Address = "127.0.0.1";
            client2.Port = 28472;
            client2.ConnectClient();

            serverEvents.Clear();
            var client2Events = new List<TransportEvent>();
            uint secondConnId = 0;
            yield return PumpUntil(() =>
            {
                foreach (var evt in serverEvents)
                {
                    if (evt.Type == TransportEventType.Connected) secondConnId = evt.ConnectionId;
                }
                return secondConnId != 0;
            }, server, client2, serverEvents, client2Events);

            Assert.AreNotEqual(0u, secondConnId, "The reused connection slot must still mint a valid, non-zero id.");
            Assert.AreNotEqual(firstConnId, secondConnId, "Ids must never repeat, even when the underlying array slot is reused - a repeat would let a new connection be addressed as the one that just disconnected.");

            server.Shutdown();
            client2.Shutdown();
            GameObject.DestroyImmediate(serverGo);
            GameObject.DestroyImmediate(client2Go);
        }
    }
}
#endif
