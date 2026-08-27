using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// Coverage for the server-side input shim: the three points where NetShiftServer and the native
    /// playout cursor (<c>NetShiftCore/src/timing/input_cursor.rs</c>) have to agree.
    ///
    /// The state machine itself - the bootstrap, the three starvation bands, the resync mark - is
    /// covered by that module's own tests. What cannot be tested from Rust is the part that fails
    /// silently: whether <c>netshift_input_cursor_record_input</c> is actually called beside every
    /// <c>InputBuffer.Store</c>, and whether the marker the cursor is bootstrapped from is only ever
    /// advanced for input that exists. Both of those produce a server that runs, replicates and looks
    /// entirely healthy while executing the wrong thing.
    /// </summary>
    public class ServerInputCursorWiringTests
    {
        private sealed class RecordingTransport : ITransport
        {
            public readonly List<TransportEvent> PolledEvents = new List<TransportEvent>();

            public void StartServer() { }
            public void ConnectClient() { }
            public void Shutdown() { }
            public bool IsActive => true;

            public void Poll(List<TransportEvent> events)
            {
                events.AddRange(PolledEvents);
                PolledEvents.Clear();
            }

            public void Send(uint connectionId, ArraySegment<byte> data, SendMode mode) { }

            public void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
            }

            public void Broadcast(ArraySegment<byte> data, SendMode mode) { }
            public void Disconnect(uint connectionId) { }
            public float GetRoundTripTime(uint connectionId) => 0f;
            public float GetPacketLoss(uint connectionId) => 0f;
            public AssertedIdentity? GetAssertedIdentity(uint connectionId) => null;
            public void SetConnectionToken(uint connectionId, object token) { }
            public object GetConnectionToken(uint connectionId) => null;
            public string TransportName => "RecordingTransport";
            public void Dispose() { }
        }

        private GameObject _serverGo;
        private NetShiftServer _server;
        private RecordingTransport _transport;

        // The second server the isolation test below brings up. Held here so TearDown reaches it on
        // a failed assertion too - a peer whose Shutdown never runs leaks its native context.
        private GameObject _secondServerGo;
        private NetShiftServer _secondServer;
        private RecordingTransport _secondTransport;

        [TearDown]
        public void TearDown()
        {
            if (_secondServer != null) _secondServer.Shutdown();
            if (_secondServerGo != null) GameObject.DestroyImmediate(_secondServerGo);
            _secondServer = null;
            _secondServerGo = null;

            if (_server != null) _server.Shutdown();
            if (_serverGo != null) GameObject.DestroyImmediate(_serverGo);
            _server = null;
            _serverGo = null;
        }

        /// <summary>Brings up a running server with one authenticated peer on connection 1.</summary>
        private PeerConnection StartServerWithPeer(NetShiftServerConfig config)
        {
            _serverGo = new GameObject("Server");
            _server = _serverGo.AddComponent<NetShiftServer>();
            _transport = new RecordingTransport();
            return StartServerWithPeer(_server, _transport, config);
        }

        /// <summary>Same, for an already-created server - so two can be alive at once.</summary>
        private static PeerConnection StartServerWithPeer(
            NetShiftServer server, RecordingTransport transport, NetShiftServerConfig config)
        {
            server.Initialize(transport, config);
            server.StartServer();

            server.Connections.AddConnection(1, 0);
            server.Connections.Authenticate(1, "1");

            // Move off tick 0 before any input is sent. Tick 0 is a legitimate tick value but the
            // dedupe floor starts there, so an input FOR tick 0 is indistinguishable from no input
            // at all - and a cursor derived a few ticks below a near-zero tick wraps, which is
            // correct but makes an assertion hard to read.
            for (int i = 0; i < 10; i++) server.PlaybackTick();

            var peer = server.Connections.GetByConnectionId(1);
            Assert.IsNotNull(peer, "Fixture did not produce a peer on connection 1.");
            return peer;
        }

        /// <summary>
        /// One entity-input record: a 4-byte entity id, a 2-byte inner payload length, and that many
        /// bytes. Shaped so ProcessPeerInputs' record walk consumes it exactly and logs nothing about
        /// a malformed batch. The entity id is deliberately one no test registers, so the walk stops
        /// at the registry lookup rather than reaching prediction.
        /// </summary>
        private static byte[] MakeInputRecord(int totalBytes)
        {
            Assert.GreaterOrEqual(totalBytes, 6, "An input record needs at least its 6-byte header.");
            var record = new byte[totalBytes];
            BitConverter.GetBytes(777u).CopyTo(record, 0);
            BitConverter.GetBytes((ushort)(totalBytes - 6)).CopyTo(record, 4);
            for (int i = 6; i < totalBytes; i++) record[i] = (byte)i;
            return record;
        }

        /// <summary>
        /// Builds an Input datagram carrying <paramref name="tickCount"/> consecutive input ticks
        /// starting at <paramref name="firstTick"/>, the way NetShiftClient.SendInput would.
        /// Rented from the shared pool because NetShiftServer disposes every processed transport
        /// event back into it.
        /// </summary>
        private static ArraySegment<byte> BuildInputDatagram(uint firstTick, int tickCount, int recordBytes)
        {
            var msg = new InputBatchMessage
            {
                SubTickOffset = 0f,
                LastSnapshotTick = 0u,
                HistoryCount = (ushort)tickCount
            };

            for (int i = 0; i < tickCount; i++)
            {
                msg.History[i] = new InputHistoryItem
                {
                    Tick = firstTick + (uint)i,
                    RenderTick = firstTick + (uint)i,
                    Payload = new ArraySegment<byte>(MakeInputRecord(recordBytes))
                };
            }

            byte[] payload = NetShiftSerializer.Serialize(msg);
            byte[] datagram = System.Buffers.ArrayPool<byte>.Shared.Rent(
                MessageHeader.HEADER_SIZE + payload.Length);
            int totalSize = MessageHeader.Write(
                datagram, 0, MessageType.Input, 0, 0, 0, new ArraySegment<byte>(payload));
            return new ArraySegment<byte>(datagram, 0, totalSize);
        }

        /// <summary>
        /// The load-bearing wiring assertion for the whole server side: input the managed ring holds
        /// must be input the core's occupancy mirror agrees it holds.
        ///
        /// ConsecutiveInputMisses is what says so. Drop the
        /// <c>netshift_input_cursor_record_input</c> call beside <c>InputBuffer.Store</c> and the
        /// mirror stays empty: the cursor still advances one tick per tick and
        /// LastExecutedInputTick still climbs exactly as it does here, but every one of those ticks
        /// comes back Extrapolate instead of Execute, and the server replays one stale command while
        /// looking entirely healthy. Only the miss counter separates the two.
        ///
        /// Eight input ticks and three server ticks: the smallest run that gets past the bootstrap
        /// (which places the cursor ServerInputBufferTicks behind the newest input) and executes.
        /// </summary>
        [Test]
        public void StoredInput_IsMirroredToTheCore_SoTheCursorExecutesRatherThanExtrapolates()
        {
            var config = new NetShiftServerConfig();
            var peer = StartServerWithPeer(config);

            uint t = _server.Tick.CurrentTick;
            const int inputTicks = 8;
            _transport.PolledEvents.Add(TransportEvent.DataReceived(1, BuildInputDatagram(t + 1, inputTicks, 8)));

            // Tick 1 consumes the datagram and bootstraps the cursor to (newest - ServerInputBufferTicks);
            // ticks 2 and 3 walk it up to the newest tick received.
            for (int i = 0; i < 3; i++) _server.PlaybackTick();

            Assert.AreEqual(t + inputTicks, peer.LastProcessedInputTick,
                "The newest-tick marker did not reach the last input in the batch.");

            Assert.AreEqual(t + inputTicks, peer.LastExecutedInputTick,
                "The playout cursor is not tracking the core's. LastExecutedInputTick is what " +
                "GetAckFrame stamps into every outbound envelope and what the snapshot broadcaster " +
                "reports, so a cursor that is not mirrored back sizes every client's replay window.");

            Assert.AreEqual(0, peer.ConsecutiveInputMisses,
                "The cursor found no input at a tick the ring is holding. The core's occupancy " +
                "mirror is not being fed - check that netshift_input_cursor_record_input is called " +
                "beside InputBuffer.Store with the same tick and length.");
        }

        /// <summary>
        /// The managed half of Phase 3.1's isolation claim: two servers in ONE Unity process, both
        /// numbering their peer connection 1, each executing only its own input.
        ///
        /// <para>The native core's own test (<c>NetShiftCore/src/context_tests.rs</c>) proves the
        /// contexts are separate. What it cannot see is the wiring on this side - whether
        /// <see cref="NetShiftPeer.Initialize"/> actually creates one context per peer and whether
        /// every call site threads that peer's handle rather than some other peer's. A server that
        /// passed the wrong handle would produce exactly the symptom below and nothing else would
        /// notice: it replicates, it ticks, and it plays out somebody else's inputs.</para>
        ///
        /// <para><b>Both servers must receive input, at DIFFERENT tick ranges.</b> The first draft
        /// fed only server A and asserted that B starved, which cannot fail: the native cursor
        /// short-circuits to <c>Idle</c> when the caller's <c>newest_input_tick</c> is 0, before the
        /// cursor is consulted at all, so a peer that has sent nothing reports zero misses whether
        /// the table is shared or not. Two live peers on the same connection id and forty ticks
        /// apart is the case that separates them: under one shared table there is one cursor, so
        /// B's <c>advance</c> lands on the slots A's inputs occupy and B reports executing a tick
        /// out of A's range.</para>
        /// </summary>
        [Test]
        public void TwoServersInOneProcess_DoNotShareAPeersInputCursor()
        {
            var peerA = StartServerWithPeer(new NetShiftServerConfig());

            _secondServerGo = new GameObject("SecondServer");
            _secondServer = _secondServerGo.AddComponent<NetShiftServer>();
            _secondTransport = new RecordingTransport();
            var peerB = StartServerWithPeer(_secondServer, _secondTransport, new NetShiftServerConfig());

            Assert.AreNotEqual(0UL, _server.NativeContext,
                "the first server has no native context, so every native call it makes is a no-op");
            Assert.AreNotEqual(0UL, _secondServer.NativeContext,
                "the second server has no native context");
            Assert.AreNotEqual(_server.NativeContext, _secondServer.NativeContext,
                "two peers in one process were handed the SAME native context handle - every " +
                "per-connection structure in the core is shared between them, which is precisely " +
                "the one-server-per-process constraint this phase removed");

            Assert.AreEqual(1u, peerA.ConnectionId);
            Assert.AreEqual(1u, peerB.ConnectionId);

            // Same connection id, same server tick, forty ticks apart in input numbering. Both
            // ranges are inside MaxInputBufferSize of server time, so neither is windowed out, and
            // neither aliases the other in the ring's `tick % capacity` mirror.
            uint tA = _server.Tick.CurrentTick;
            uint tB = _secondServer.Tick.CurrentTick;
            const int inputTicks = 8;
            const uint bOffset = 40;

            _transport.PolledEvents.Add(
                TransportEvent.DataReceived(1, BuildInputDatagram(tA + 1, inputTicks, 8)));
            _secondTransport.PolledEvents.Add(
                TransportEvent.DataReceived(1, BuildInputDatagram(tB + 1 + bOffset, inputTicks, 8)));

            for (int i = 0; i < 3; i++)
            {
                _server.PlaybackTick();
                _secondServer.PlaybackTick();
            }

            Assert.AreEqual(tA + inputTicks, peerA.LastExecutedInputTick,
                "server A did not execute the input it was sent, so the comparison with B proves nothing");
            Assert.AreEqual(0, peerA.ConsecutiveInputMisses,
                "server A starved on input it was sent, so the comparison with B proves nothing");

            Assert.AreEqual(tB + bOffset + inputTicks, peerB.LastExecutedInputTick,
                "server B executed a tick outside its own input range. Its peer and server A's peer " +
                "are both connection 1, so a single shared cursor table gives them one cursor - and " +
                "B's advance then lands on the ring slots A's inputs occupy");
            Assert.AreEqual(0, peerB.ConsecutiveInputMisses,
                "server B's cursor found nothing at ticks its own ring is holding");
        }

        /// <summary>
        /// A peer's context must not outlive it. Contexts are a bounded native resource, so a peer
        /// that leaks one on every Initialize/Shutdown cycle - a lobby, a level reload, a test
        /// fixture - eventually exhausts the table and then fails to create any at all.
        /// </summary>
        [Test]
        public void ShutdownDestroysThePeersNativeContext()
        {
            int before = NetShiftCoreNative.LiveContextCount();
            Assert.GreaterOrEqual(before, 0, "the native library is not bound; nothing below measures anything");

            StartServerWithPeer(new NetShiftServerConfig());
            ulong handle = _server.NativeContext;
            Assert.AreNotEqual(0UL, handle);
            Assert.AreEqual(before + 1, NetShiftCoreNative.LiveContextCount(),
                "starting a server did not create exactly one native context");

            _server.Shutdown();

            Assert.AreEqual(0UL, _server.NativeContext,
                "the peer is still holding a handle it has destroyed");
            Assert.AreEqual(before, NetShiftCoreNative.LiveContextCount(),
                "the peer's native context outlived its Shutdown - with it, the transport's bound " +
                "socket and its replication table");
            Assert.IsFalse(NetShiftCoreNative.DestroyContext(handle),
                "the handle still resolves after Shutdown, so a stale caller could keep driving it");
        }

        /// <summary>
        /// LastProcessedInputTick is the newest tick the peer is credited with having delivered: the
        /// cursor is bootstrapped from it, the buffer depth is measured against it, and it is the
        /// dedupe floor for everything arriving later. It must therefore only ever name a tick that
        /// has data behind it.
        ///
        /// It used to be advanced before the payload-size gate, so a peer sending oversized payloads
        /// dragged the marker forward over ticks the server had refused to store - and the cursor was
        /// then placed onto, and starved at, ticks that were never going to contain anything.
        /// </summary>
        [Test]
        public void OversizedPayload_DoesNotAdvanceTheNewestTickMarker()
        {
            // Small enough that the managed gate is the one that rejects, well below the native
            // content filter's own 256-byte input ceiling - otherwise the packet would be dropped
            // before HandleInput ever saw it and this test would pass for the wrong reason.
            var config = new NetShiftServerConfig { MaxInputPayloadBytes = 8 };
            var peer = StartServerWithPeer(config);

            uint t = _server.Tick.CurrentTick;

            _transport.PolledEvents.Add(TransportEvent.DataReceived(1, BuildInputDatagram(t + 1, 1, 8)));
            _server.PlaybackTick();

            Assert.AreEqual(t + 1, peer.LastProcessedInputTick,
                "Precondition: a payload inside MaxInputPayloadBytes must advance the marker. " +
                "Without this the test below would pass on a server that accepts nothing at all.");

            uint acceptedMarker = peer.LastProcessedInputTick;
            long bytesBefore = _server.Stats.TotalBytesReceived;

            // 32 bytes against a cap of 8.
            _transport.PolledEvents.Add(TransportEvent.DataReceived(1, BuildInputDatagram(t + 2, 1, 32)));
            _server.PlaybackTick();

            // The byte counter is incremented only after the native edge/content filter has passed
            // the packet, immediately before it is handed to the router. Without this the test could
            // pass on a datagram that was dropped a layer earlier and never reached HandleInput at
            // all - which is the same "unchanged because nothing happened" shape it exists to rule
            // out downstream.
            Assert.Greater(_server.Stats.TotalBytesReceived, bytesBefore,
                "The oversized datagram never reached the message router, so nothing below this " +
                "line is evidence of anything.");

            Assert.AreEqual(acceptedMarker, peer.LastProcessedInputTick,
                "An oversized payload moved the newest-tick marker onto a tick the ring does not " +
                "hold. Everything derived from that marker - the cursor bootstrap, the buffer depth, " +
                "the dedupe floor - is now pointing at nothing.");

            Assert.AreEqual(0, peer.InputBuffer.Get(t + 2, out _, out _).Count,
                "The oversized payload was stored despite exceeding MaxInputPayloadBytes.");
        }
    }

    /// <summary>
    /// The peer input ring itself. Small, but Clear() had a defect that only shows at tick 0, which
    /// is exactly the tick a freshly cleared ring is most likely to be asked about.
    /// </summary>
    public class InputBufferTests
    {
        [Test]
        public void Clear_MakesTickZeroReadAsEmpty()
        {
            var buffer = new InputBuffer(16);
            var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };

            buffer.Store(0, new ArraySegment<byte>(payload), subTickOffset: 0.25f, RenderTick: 5f);
            Assert.AreEqual(8, buffer.Get(0, out _, out _).Count,
                "Precondition: the ring should hold what was just stored at tick 0.");

            buffer.Clear();

            Assert.AreEqual(0, buffer.Get(0, out _, out _).Count,
                "Clear() zeroed the tick tags but not the payload lengths, so slot 0's tag now reads " +
                "as tick 0 - a legitimate tick - while still reporting the previous occupant's " +
                "length. Tick 0 reads as occupied on a ring that was just emptied.");
        }

        [Test]
        public void Clear_MakesEveryOtherTickReadAsEmpty()
        {
            var buffer = new InputBuffer(16);
            var payload = new byte[] { 1, 2, 3, 4 };

            for (uint tick = 0; tick < 16; tick++)
            {
                buffer.Store(tick, new ArraySegment<byte>(payload));
            }

            buffer.Clear();

            for (uint tick = 0; tick < 16; tick++)
            {
                Assert.AreEqual(0, buffer.Get(tick, out _, out _).Count,
                    $"Tick {tick} still reads as occupied after Clear().");
            }
        }
    }
}
