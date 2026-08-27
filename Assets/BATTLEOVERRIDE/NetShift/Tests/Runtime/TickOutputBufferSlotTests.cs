// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// Directed output must be addressable by connection id, whatever the id happens to be.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>These exist because a whole shipped feature was dead and no test noticed.</b>
    /// <see cref="TickOutputBuffer"/> indexed its per-connection datagram slots directly by
    /// connection id and rejected anything at or above <c>MaxConnections</c>. That is sound only
    /// while ids are small and dense. <see cref="MultiplexTransport"/> packs the backend index into
    /// the top 8 bits, so the first connection on backend 1 is id 16,777,216 — every directed
    /// message to it was logged as "exceeds MaxConnections" and dropped. A multiplexed server could
    /// accept a client on a second backend and never say a word to it.
    /// </para>
    /// <para>
    /// It survived because <see cref="MultiplexTransport"/>'s own tests drive the transport
    /// directly, and every test that drives a real <see cref="NetShiftServer"/> or
    /// <see cref="NetShiftClient"/> gives it a bare transport. Nothing had ever put the two
    /// together, which is exactly the seam the bug lived in — so these tests put them together.
    /// </para>
    /// </remarks>
    [TestFixture]
    public class TickOutputBufferSlotTests
    {
        private readonly List<GameObject> _owned = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            for (int i = _owned.Count - 1; i >= 0; i--)
            {
                if (_owned[i] != null) GameObject.DestroyImmediate(_owned[i]);
            }
            _owned.Clear();
        }

        private T New<T>(string name) where T : Component
        {
            var go = new GameObject(name);
            _owned.Add(go);
            return go.AddComponent<T>();
        }

        private MemoryTransport NewMemoryTransport(string name)
        {
            return New<MemoryTransport>(name);
        }

        /// <summary>
        /// A server multiplexing two backends answers a client on each. The client on backend 1
        /// only reaches <c>IsAuthenticated</c> if directed traffic addressed to a
        /// 16-million-and-something connection id actually left the buffer.
        /// </summary>
        /// <remarks>
        /// The backend-0 client is the control. Both clients failing would mean a multiplexed server
        /// is broken in general; only the backend-1 client failing is the slot-indexing defect
        /// specifically, and distinguishing those is the difference between a test that localises a
        /// bug and one that just goes red.
        /// </remarks>
        [Test]
        public void AServerOnAMultiplexAnswersAClientOnANonZeroBackend()
        {
            var backend0 = NewMemoryTransport("ServerBackend0");
            var backend1 = NewMemoryTransport("ServerBackend1");

            var multiplex = New<MultiplexTransport>("ServerMultiplex");
            multiplex.SetConfigs(new[]
            {
                new MultiplexedTransportConfig { Transport = backend0 },
                new MultiplexedTransportConfig { Transport = backend1 },
            });

            var server = New<NetShiftServer>("MultiplexedServer");
            server.Initialize(multiplex, new NetShiftServerConfig { EdgeFilter = null });
            server.StartServer();

            var clientTransport0 = NewMemoryTransport("ClientTransport0");
            clientTransport0.SetRemote(backend0);
            var client0 = New<NetShiftClient>("ClientOnBackend0");
            client0.Initialize(clientTransport0, new NetShiftClientConfig { EdgeFilter = null, PlayerId = 1UL });
            client0.ConnectToServer();

            var clientTransport1 = NewMemoryTransport("ClientTransport1");
            clientTransport1.SetRemote(backend1);
            var client1 = New<NetShiftClient>("ClientOnBackend1");
            client1.Initialize(clientTransport1, new NetShiftClientConfig { EdgeFilter = null, PlayerId = 2UL });
            client1.ConnectToServer();

            for (int i = 0; i < 60; i++)
            {
                server.PlaybackTick();
                client0.PlaybackTick();
                client1.PlaybackTick();
            }

            Assert.IsTrue(client0.IsAuthenticated,
                "control: the backend-0 client must authenticate. If this fails the defect is not " +
                "slot indexing - a multiplexed server is broken outright.");
            Assert.IsTrue(client1.IsAuthenticated,
                "the backend-1 client never authenticated. Its connection id is (1 << 24), so the " +
                "server's reply was dropped for 'exceeding MaxConnections' - directed slots are " +
                "being indexed by connection id instead of allocated.");

            Assert.AreEqual(2, server.Connections.Authenticated.Count,
                "the server should hold both clients across both backends");

            client0.Shutdown();
            client1.Shutdown();
            server.Shutdown();
        }

        /// <summary>
        /// A client can address two authorities in the same tick — the handoff overlap window.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Its slot budget used to be a hard 1 (a client "has one server"), so even with ids fixed
        /// the second authority would be refused. Both halves of the migration depend on this and
        /// neither had a test.
        /// </para>
        /// <para>
        /// It sends to both explicitly rather than just opening the second backend and looking for a
        /// connection, because a backend connects at the transport layer without the output buffer
        /// ever writing a byte — that version of this test passes whatever the budget is. The
        /// witness has to be bytes the authorities actually received.
        /// </para>
        /// </remarks>
        [Test]
        public void AClientOnAMultiplexAddressesTwoAuthoritiesInOneTick()
        {
            var (oldAuthority, oldLink) = NewServerAndClientLink("OldAuthority");
            var (newAuthority, newLink) = NewServerAndClientLink("NewAuthority");

            // One backend at connect time: the parameterless overload refuses to guess between two,
            // which is deliberate (see MultiplexTransportTests). The second is appended below, the
            // way a real handoff acquires one once a credential names it.
            var multiplex = New<MultiplexTransport>("ClientMultiplex");
            multiplex.SetConfigs(new[] { new MultiplexedTransportConfig { Transport = oldLink } });

            var client = New<NetShiftClient>("MigratingClient");
            client.Initialize(multiplex, new NetShiftClientConfig { EdgeFilter = null, PlayerId = 3UL });
            client.ConnectToServer();

            for (int i = 0; i < 60; i++)
            {
                oldAuthority.PlaybackTick();
                client.PlaybackTick();
            }
            Assert.IsTrue(client.IsAuthenticated, "control: the client must reach the first authority");

            // Open the second backend while the first is still live - the overlap window.
            int newBackend = multiplex.AddBackend(newLink);
            Assert.AreEqual(1, newBackend);
            multiplex.ConnectClient(newBackend);

            uint oldAuthorityId = client.ServerConnectionId;
            // Same inner connection, different backend: both links are MemoryTransport clients, so
            // only the top 8 bits differ.
            uint newAuthorityId = ((uint)newBackend << 24) | (oldAuthorityId & 0x00FFFFFF);

            long oldBefore = oldAuthority.Stats.TotalBytesReceived;
            long newBefore = newAuthority.Stats.TotalBytesReceived;

            // Both in one tick, which is the case the budget of one made impossible. A well-formed
            // PingMessage rather than a bare header: both authorities really parse what arrives, so
            // a bodyless one would land as a handler exception instead of a delivered message.
            client.SendMessage(oldAuthorityId, MessageType.Ping, new PingMessage { Sequence = 1 }, SendMode.Unreliable);
            client.SendMessage(newAuthorityId, MessageType.Ping, new PingMessage { Sequence = 1 }, SendMode.Unreliable);

            for (int i = 0; i < 10; i++)
            {
                client.PlaybackTick();
                oldAuthority.PlaybackTick();
                newAuthority.PlaybackTick();
            }

            Assert.Greater(newAuthority.Stats.TotalBytesReceived, newBefore,
                "the second authority received nothing - with a one-slot budget its datagram is " +
                "refused a slot and dropped, so an overlap window cannot form at all");
            Assert.Greater(oldAuthority.Stats.TotalBytesReceived, oldBefore,
                "control: the first authority must still be reachable during the overlap");

            client.Shutdown();
            oldAuthority.Shutdown();
            newAuthority.Shutdown();
        }

        private (NetShiftServer server, MemoryTransport clientSide) NewServerAndClientLink(string name)
        {
            var serverTransport = NewMemoryTransport($"{name}Transport");
            serverTransport.StartServer();

            var server = New<NetShiftServer>(name);
            server.Initialize(serverTransport, new NetShiftServerConfig { EdgeFilter = null });
            server.StartServer();

            var clientSide = NewMemoryTransport($"{name}ClientLink");
            clientSide.SetRemote(serverTransport);
            return (server, clientSide);
        }

        /// <summary>
        /// The budget is on how many connections are addressed in a tick, not on how large their
        /// ids are. Sparse, enormous ids are fine; more of them than there are slots is not.
        /// </summary>
        /// <remarks>
        /// The pairing matters. Asserting only that big ids work would still pass if the bound were
        /// removed entirely, which would corrupt memory rather than drop a message; asserting only
        /// that overflow is caught would pass with the original id-indexed check. Together they pin
        /// the bound to the thing it is actually protecting.
        /// </remarks>
        [Test]
        public void TheSlotBudgetCountsConnections_NotTheMagnitudeOfTheirIds()
        {
            var transport = NewMemoryTransport("RecordingTransport");
            transport.StartServer();

            var server = New<NetShiftServer>("SlotBudgetServer");
            server.Initialize(transport, new NetShiftServerConfig { EdgeFilter = null, MaxConnections = 4 });
            server.StartServer();

            var buffer = new TickOutputBuffer(server, 4);
            try
            {
                byte[] payload = { 42 };
                var segment = new ArraySegment<byte>(payload);

                // Four ids far outside any dense 0..3 range, one per backend of a multiplex.
                uint[] ids = { 0u, 1u << 24, 2u << 24, (3u << 24) | 5u };
                foreach (uint id in ids)
                {
                    buffer.QueueDirected(id, MessageType.Ping, 0, 0, segment, SendMode.Unreliable);
                }
                Assert.AreEqual(ids.Length, buffer.DirectedMessageCount,
                    "every one of these ids is legal - the buffer holds four connections, and it " +
                    "was asked to address four");

                // The fifth distinct connection is genuinely over budget, and that IS an error.
                LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex(
                    "No directed slot left"));
                buffer.QueueDirected(4u << 24, MessageType.Ping, 0, 0, segment, SendMode.Unreliable);
                Assert.AreEqual(ids.Length, buffer.DirectedMessageCount,
                    "the over-budget message must be dropped, not written into somebody else's slot");

                // Clearing releases the whole allocation, so the next tick starts from four again.
                buffer.Clear();
                Assert.AreEqual(0, buffer.DirectedMessageCount);
                foreach (uint id in ids)
                {
                    buffer.QueueDirected(id, MessageType.Ping, 0, 0, segment, SendMode.Unreliable);
                }
                Assert.AreEqual(ids.Length, buffer.DirectedMessageCount,
                    "slots leaked across ticks - after four ticks a full server would stop sending");
            }
            finally
            {
                buffer.Dispose();
                server.Shutdown();
            }
        }

        /// <summary>
        /// Two messages to the same connection share its slot rather than consuming two.
        /// </summary>
        [Test]
        public void RepeatedMessagesToOneConnectionReuseItsSlot()
        {
            var transport = NewMemoryTransport("ReuseTransport");
            transport.StartServer();

            var server = New<NetShiftServer>("SlotReuseServer");
            server.Initialize(transport, new NetShiftServerConfig { EdgeFilter = null, MaxConnections = 2 });
            server.StartServer();

            var buffer = new TickOutputBuffer(server, 2);
            try
            {
                byte[] payload = { 7 };
                var segment = new ArraySegment<byte>(payload);

                const uint id = 1u << 24;
                for (int i = 0; i < 10; i++)
                {
                    buffer.QueueDirected(id, MessageType.Ping, 0, 0, segment, SendMode.Unreliable);
                }

                Assert.AreEqual(10, buffer.DirectedMessageCount,
                    "ten messages to one connection must all be written - if each took a fresh slot " +
                    "the third onwards would have been refused");

                // And a second connection still fits, proving only one slot was consumed above.
                buffer.QueueDirected(2u << 24, MessageType.Ping, 0, 0, segment, SendMode.Unreliable);
                Assert.AreEqual(11, buffer.DirectedMessageCount);
            }
            finally
            {
                buffer.Dispose();
                server.Shutdown();
            }
        }
    }
}
