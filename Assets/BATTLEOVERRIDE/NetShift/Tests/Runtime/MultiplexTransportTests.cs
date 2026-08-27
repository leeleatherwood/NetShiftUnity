// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    [TestFixture]
    public class MultiplexTransportTests
    {
        /// <summary>
        /// The parameterless overload is ambiguous with more than one backend, and says so rather
        /// than picking one. This is the property that survived the walk-back described in
        /// docs/NetShift_Transport_Plan.md item A: the original defect was a silent
        /// <c>_activeConfigs[0]</c>, not the existence of a client path.
        /// </summary>
        [Test]
        public void ParameterlessConnectClient_ThrowsWhenTheBackendIsAmbiguous()
        {
            var (serverA, clientA) = MemoryTransport.CreatePair();
            var (serverB, clientB) = MemoryTransport.CreatePair();

            var go = new GameObject("MultiplexTransport_ClientAttempt");
            var multiplex = go.AddComponent<MultiplexTransport>();
            multiplex.SetConfigs(new[]
            {
                new MultiplexedTransportConfig { Transport = clientA },
                new MultiplexedTransportConfig { Transport = clientB },
            });

            Assert.Throws<InvalidOperationException>(() => multiplex.ConnectClient());

            GameObject.DestroyImmediate(go);
            DestroyTransport(serverA);
            DestroyTransport(serverB);
            DestroyTransport(clientA);
            DestroyTransport(clientB);
        }

        [Test]
        public void ConnectClient_RejectsAnIndexThatNamesNoBackend()
        {
            var (server, client) = MemoryTransport.CreatePair();
            var go = new GameObject("MultiplexTransport_BadIndex");
            var multiplex = go.AddComponent<MultiplexTransport>();
            multiplex.SetConfigs(new[] { new MultiplexedTransportConfig { Transport = client } });

            Assert.Throws<ArgumentOutOfRangeException>(() => multiplex.ConnectClient(1));
            Assert.Throws<ArgumentOutOfRangeException>(() => multiplex.ConnectClient(-1));

            GameObject.DestroyImmediate(go);
            DestroyTransport(server);
            DestroyTransport(client);
        }

        /// <summary>
        /// The handoff shape: a client connects on a named non-zero backend while backend 0 is
        /// already live, and both connections carry traffic independently.
        /// </summary>
        /// <remarks>
        /// This is the case docs/NetShift_Migration_And_Transfer_Plan.md §1.2 needs and the reason
        /// item A was walked back — a seamless migration requires the client to reach the new
        /// authority before it drops the old one. A regression to "multiplexing is server-only"
        /// fails here rather than only showing up as a visible hitch in a migration scenario.
        /// </remarks>
        [Test]
        public void AClientCanHoldTwoBackendsAtOnce_WhichIsTheHandoffOverlapWindow()
        {
            var (serverA, clientA) = MemoryTransport.CreatePair();
            var (serverB, clientB) = MemoryTransport.CreatePair();

            var go = new GameObject("MultiplexTransport_Client");
            var multiplex = go.AddComponent<MultiplexTransport>();
            multiplex.SetConfigs(new[]
            {
                new MultiplexedTransportConfig { Transport = clientA },
                new MultiplexedTransportConfig { Transport = clientB },
            });

            serverA.StartServer();
            serverB.StartServer();
            clientA.SetRemote(serverA);
            clientB.SetRemote(serverB);

            // The old authority first, then the new one while the old is still connected.
            multiplex.ConnectClient(0);
            multiplex.ConnectClient(1);

            Assert.IsTrue(clientA.IsActive, "backend 0 must still be live during the overlap");
            Assert.IsTrue(clientB.IsActive, "backend 1 must be live too - that is the whole point");

            // Each authority's traffic comes back tagged with the backend it arrived on, which is
            // what makes the two distinguishable at all.
            byte[] fromA = { 1, 1, 1 };
            byte[] fromB = { 2, 2, 2, 2 };
            serverA.Broadcast(new ArraySegment<byte>(fromA), SendMode.Reliable);
            serverB.Broadcast(new ArraySegment<byte>(fromB), SendMode.Reliable);

            var events = new List<TransportEvent>();
            multiplex.Poll(events);

            bool sawAOnIndex0 = false, sawBOnIndex1 = false;
            foreach (var evt in events)
            {
                if (evt.Data.Count == 0) continue;
                (int index, uint _) = DecodeForTest(evt.ConnectionId);
                if (index == 0 && DataEquals(evt.Data, fromA)) sawAOnIndex0 = true;
                if (index == 1 && DataEquals(evt.Data, fromB)) sawBOnIndex1 = true;
                evt.Dispose();
            }

            Assert.IsTrue(sawAOnIndex0, "traffic from the old authority must arrive tagged with backend 0");
            Assert.IsTrue(sawBOnIndex1, "traffic from the new authority must arrive tagged with backend 1");

            multiplex.Dispose();
            GameObject.DestroyImmediate(go);
            DestroyTransport(serverA);
            DestroyTransport(serverB);
        }

        [Test]
        public void Server_AcceptingTwoBackendsSimultaneously_RoutesBidirectionallyOnBoth()
        {
            var (serverA, clientA) = MemoryTransport.CreatePair();
            var (serverB, clientB) = MemoryTransport.CreatePair();

            var multiplexGo = new GameObject("MultiplexTransport_Server");
            var multiplex = multiplexGo.AddComponent<MultiplexTransport>();
            multiplex.SetConfigs(new[]
            {
                new MultiplexedTransportConfig { Transport = serverA },
                new MultiplexedTransportConfig { Transport = serverB },
            });

            multiplex.StartServer();
            clientA.SetRemote(serverA);
            clientB.SetRemote(serverB);
            clientA.ConnectClient();
            clientB.ConnectClient();

            // Drain the Connected events from the multiplexed server so connection ids are known.
            var serverEvents = new List<TransportEvent>();
            multiplex.Poll(serverEvents);

            uint connIdOnA = 0, connIdOnB = 0;
            bool foundA = false, foundB = false;
            foreach (var evt in serverEvents)
            {
                (int index, uint _) = DecodeForTest(evt.ConnectionId);
                if (index == 0) { connIdOnA = evt.ConnectionId; foundA = true; }
                else if (index == 1) { connIdOnB = evt.ConnectionId; foundB = true; }
            }
            Assert.IsTrue(foundA, "Expected a Connected event routed from backend index 0 (serverA).");
            Assert.IsTrue(foundB, "Expected a Connected event routed from backend index 1 (serverB).");

            // Server -> Client on each backend, addressed through the encoded multiplex id.
            byte[] payloadA = { 1, 2, 3 };
            byte[] payloadB = { 9, 8, 7, 6 };
            multiplex.Send(connIdOnA, new ArraySegment<byte>(payloadA), SendMode.Reliable);
            multiplex.Send(connIdOnB, new ArraySegment<byte>(payloadB), SendMode.Reliable);

            var clientAEvents = new List<TransportEvent>();
            clientA.Poll(clientAEvents);
            var clientBEvents = new List<TransportEvent>();
            clientB.Poll(clientBEvents);

            Assert.IsTrue(HasData(clientAEvents, payloadA), "clientA did not receive the payload addressed to backend A.");
            Assert.IsFalse(HasData(clientAEvents, payloadB), "clientA received a payload that was addressed to backend B.");
            Assert.IsTrue(HasData(clientBEvents, payloadB), "clientB did not receive the payload addressed to backend B.");
            Assert.IsFalse(HasData(clientBEvents, payloadA), "clientB received a payload that was addressed to backend A.");

            // Client -> Server on each backend, verified by polling the multiplex server and
            // checking the decoded transport index matches the backend that actually sent it.
            clientA.Send(0, new ArraySegment<byte>(payloadA), SendMode.Reliable);
            clientB.Send(0, new ArraySegment<byte>(payloadB), SendMode.Reliable);

            var inboundEvents = new List<TransportEvent>();
            multiplex.Poll(inboundEvents);

            bool sawAOnIndex0 = false, sawBOnIndex1 = false;
            foreach (var evt in inboundEvents)
            {
                if (evt.Data.Count == 0) continue;
                (int index, uint _) = DecodeForTest(evt.ConnectionId);
                if (index == 0 && DataEquals(evt.Data, payloadA)) sawAOnIndex0 = true;
                if (index == 1 && DataEquals(evt.Data, payloadB)) sawBOnIndex1 = true;
                evt.Dispose();
            }
            Assert.IsTrue(sawAOnIndex0, "Data sent from clientA was not routed back with transport index 0.");
            Assert.IsTrue(sawBOnIndex1, "Data sent from clientB was not routed back with transport index 1.");

            multiplex.Dispose();
            GameObject.DestroyImmediate(multiplexGo);
            DestroyTransport(clientA);
            DestroyTransport(clientB);
        }

        /// <summary>
        /// A backend added at runtime gets the next index, and every existing backend keeps the one
        /// it had.
        /// </summary>
        /// <remarks>
        /// This is what makes runtime addition safe at all. Connection ids encode the backend index
        /// in their top 8 bits, so a live connection's id is only meaningful while its backend keeps
        /// its index — an append that shifted an existing one would silently reroute that
        /// connection's traffic, and the symptom would read as packet loss rather than as a routing
        /// bug. The handoff window needs this because the transport type it must dial is not known
        /// until a credential names it.
        /// </remarks>
        [Test]
        public void AddBackend_AppendsWithoutDisturbingLiveConnectionIds()
        {
            var (serverA, clientA) = MemoryTransport.CreatePair();
            var (serverB, clientB) = MemoryTransport.CreatePair();

            var go = new GameObject("MultiplexTransport_Append");
            var multiplex = go.AddComponent<MultiplexTransport>();
            multiplex.SetConfigs(new[] { new MultiplexedTransportConfig { Transport = serverA } });

            multiplex.StartServer();
            clientA.SetRemote(serverA);
            clientA.ConnectClient();

            var events = new List<TransportEvent>();
            multiplex.Poll(events);
            uint idBefore = 0;
            foreach (var evt in events) if (evt.Type == TransportEventType.Connected) idBefore = evt.ConnectionId;
            Assert.AreEqual(0, DecodeForTest(idBefore).index, "the first backend must be index 0");

            // Append while backend 0 has a live connection.
            int newIndex = multiplex.AddBackend(serverB);
            Assert.AreEqual(1, newIndex, "an appended backend takes the next index");

            serverB.StartServer();
            clientB.SetRemote(serverB);
            clientB.ConnectClient();

            events.Clear();
            multiplex.Poll(events);
            uint idOnNew = 0;
            foreach (var evt in events) if (evt.Type == TransportEventType.Connected) idOnNew = evt.ConnectionId;
            Assert.AreEqual(1, DecodeForTest(idOnNew).index, "the appended backend routes under its own index");

            // The original connection still addresses backend 0, unmoved.
            byte[] payload = { 5, 5, 5 };
            multiplex.Send(idBefore, new ArraySegment<byte>(payload), SendMode.Reliable);
            var clientAEvents = new List<TransportEvent>();
            clientA.Poll(clientAEvents);
            Assert.IsTrue(HasData(clientAEvents, payload),
                "the pre-existing connection must still route correctly after the append");

            multiplex.Dispose();
            GameObject.DestroyImmediate(go);
            DestroyTransport(clientA);
            DestroyTransport(clientB);
        }

        private static bool HasData(List<TransportEvent> events, byte[] expected)
        {
            foreach (var evt in events)
            {
                if (DataEquals(evt.Data, expected)) return true;
            }
            return false;
        }

        private static bool DataEquals(ArraySegment<byte> data, byte[] expected)
        {
            if (data.Count != expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
            {
                if (data.Array[data.Offset + i] != expected[i]) return false;
            }
            return true;
        }

        // Mirrors MultiplexTransport's private DecodeConnectionId: 8 bits transport index, 24 bits internal id.
        private static (int index, uint internalId) DecodeForTest(uint multiplexId)
        {
            int index = (int)(multiplexId >> 24);
            uint internalId = multiplexId & 0x00FFFFFF;
            return (index, internalId);
        }

        private static void DestroyTransport(MemoryTransport transport)
        {
            if (transport == null) return;
            GameObject.DestroyImmediate(transport.gameObject);
        }
    }
}
