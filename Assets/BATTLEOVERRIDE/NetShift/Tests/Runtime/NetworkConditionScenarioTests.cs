using NUnit.Framework;
using System;
using System.Collections.Generic;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// End-to-end scenarios driven through <see cref="NetworkConditionSimulatorTransport"/> wrapping
    /// a <see cref="MemoryTransport"/> pair, so the full server↔client loop runs under loss, latency
    /// and jitter.
    ///
    /// Nothing else in the suite does this. Every other transport double delivers instantly and
    /// losslessly at 0 RTT, which makes a whole class of behaviour unreachable: anything whose
    /// correctness depends on a packet *not* arriving, or arriving late, or arriving out of order.
    /// Several GATE 1/2 fixes have failure modes that only exist here.
    ///
    /// The tests are deterministic. The simulator takes an injected clock advanced one tick per
    /// PlaybackTick and a seeded RNG, because against wall-clock time a PlaybackTick loop runs
    /// hundreds of ticks in a few milliseconds and no simulated latency would ever elapse - the
    /// suite would pass by never delivering anything.
    /// </summary>
    public class NetworkConditionScenarioTests
    {
        private const float TickSeconds = 0.02f;   // 50Hz, matching Time.fixedDeltaTime in tests

        private GameObject _serverGo;
        private GameObject _clientGo;
        private NetShiftServer _server;
        private NetShiftClient _client;
        private MemoryTransport _serverInner;
        private MemoryTransport _clientInner;
        private NetworkConditionSimulator _simulator;
        private GameObject _simulatorGo;

        /// <summary>Simulated wall clock, advanced explicitly so latency is measured in ticks.</summary>
        private float _now;

        [SetUp]
        public void Setup()
        {
            _serverGo = new GameObject("Server");
            _clientGo = new GameObject("Client");
            _simulatorGo = new GameObject("Simulator");

            _server = _serverGo.AddComponent<NetShiftServer>();
            _client = _clientGo.AddComponent<NetShiftClient>();
            _simulator = _simulatorGo.AddComponent<NetworkConditionSimulator>();

            _now = 0f;
        }

        [TearDown]
        public void Teardown()
        {
            if (_client != null) _client.Shutdown();
            if (_server != null) _server.Shutdown();

            GameObject.DestroyImmediate(_clientGo);
            GameObject.DestroyImmediate(_serverGo);
            GameObject.DestroyImmediate(_simulatorGo);
            if (_clientInner != null) GameObject.DestroyImmediate(_clientInner.gameObject);
            if (_serverInner != null) GameObject.DestroyImmediate(_serverInner.gameObject);
        }

        /// <summary>
        /// Brings up a connected, authenticated server/client pair whose traffic passes through the
        /// simulator in both directions.
        /// </summary>
        private void Connect(float latencyMs, float lossPercent, float jitterMs, int seed)
        {
            _simulator.IsEnabled = true;
            _simulator.LatencyMs = latencyMs;
            _simulator.PacketLossPercent = lossPercent;
            _simulator.JitterMs = jitterMs;

            // Conditions are applied once per packet, on send. Both peers wrap their own transport,
            // so leaving ApplyInbound on as well would roll loss twice and add latency twice - a
            // "120ms" scenario would really be 240ms each way. It also matters for correctness: the
            // inbound path sees a TransportEvent, which carries no SendMode, so it cannot tell a
            // reliable packet from an unreliable one and would drop traffic renet would retransmit.
            _simulator.ApplyOutbound = true;
            _simulator.ApplyInbound = false;

            var (sInner, cInner) = MemoryTransport.CreatePair();
            _serverInner = sInner;
            _clientInner = cInner;
            _clientInner.SetRemote(_serverInner);

            // Report the RTT the simulator is actually imposing, so the clock controller and the
            // lag-compensation window see the same latency the packets experience.
            float rttSeconds = (latencyMs * 2f) / 1000f;
            _serverInner.SimulatedRoundTripTime = rttSeconds;
            _clientInner.SimulatedRoundTripTime = rttSeconds;

            // Separate RNG streams so a drop on one direction does not shift the other's sequence -
            // otherwise changing server-side loss silently changes which client packets survive.
            var serverTransport = new NetworkConditionSimulatorTransport(
                _serverInner, _simulator, () => _now, new System.Random(seed));
            var clientTransport = new NetworkConditionSimulatorTransport(
                _clientInner, _simulator, () => _now, new System.Random(seed + 7919));

            var serverConfig = new NetShiftServerConfig { EdgeFilter = null };
            var clientConfig = new NetShiftClientConfig { EdgeFilter = null, PlayerId = 4242UL };

            _server.Initialize(serverTransport, serverConfig);
            _server.StartServer();
            _client.Initialize(clientTransport, clientConfig);
            _client.ConnectToServer();

            // Long enough for the handshake to survive the configured latency.
            Pump(60);
            Assert.IsTrue(_client.IsAuthenticated,
                $"Client failed to authenticate at {latencyMs}ms latency / {lossPercent}% loss - the scenario never started.");
        }

        /// <summary>Advances both peers and the simulated clock by <paramref name="ticks"/> ticks.</summary>
        private void Pump(int ticks)
        {
            for (int i = 0; i < ticks; i++)
            {
                _now += TickSeconds;
                _server.PlaybackTick();
                _client.PlaybackTick();
            }
        }

        // ------------------------------------------------------------------
        // The simulator itself has to actually simulate
        // ------------------------------------------------------------------

        /// <summary>Inner transport that just counts what reaches it, so the guard below can
        /// assert on delivery without reaching into MemoryTransport's internals.</summary>
        private sealed class CountingTransport : ITransport
        {
            public int Delivered;

            public void StartServer() { }
            public void ConnectClient() { }
            public void Shutdown() { }
            public bool IsActive => true;
            public void Poll(List<TransportEvent> events) { }
            public void Send(uint connectionId, ArraySegment<byte> data, SendMode mode) => Delivered++;
            public void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
            {
                Delivered++;
                System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
            }
            public void Broadcast(ArraySegment<byte> data, SendMode mode) => Delivered++;
            public void Disconnect(uint connectionId) { }
            public float GetRoundTripTime(uint connectionId) => 0f;
            public float GetPacketLoss(uint connectionId) => 0f;
            public AssertedIdentity? GetAssertedIdentity(uint connectionId) => null;
            public void SetConnectionToken(uint connectionId, object token) { }
            public object GetConnectionToken(uint connectionId) => null;
            public string TransportName => "CountingTransport";
            public void Dispose() { }
        }

        /// <summary>
        /// Guards the whole file. If the simulator delivered everything instantly and losslessly,
        /// every scenario below would pass while testing nothing - which is exactly how this gap
        /// stayed open for so long. So: assert latency delays delivery, and assert 100% loss stops
        /// it entirely.
        /// </summary>
        [Test]
        public void Simulator_ActuallyDelaysAndDrops()
        {
            var inner = new CountingTransport();

            _simulator.IsEnabled = true;
            _simulator.ApplyInbound = true;
            _simulator.ApplyOutbound = true;
            _simulator.LatencyMs = 100f;
            _simulator.JitterMs = 0f;
            _simulator.PacketLossPercent = 0f;

            var transport = new NetworkConditionSimulatorTransport(
                inner, _simulator, () => _now, new System.Random(1));

            var payload = new byte[] { 1, 2, 3, 4 };
            transport.Send(1, new ArraySegment<byte>(payload), SendMode.Unreliable);

            // 100ms of latency at 20ms per tick is 5 ticks. Nothing may reach the inner transport
            // before then. Poll is what drains the delay queue.
            var events = new List<TransportEvent>();
            for (int i = 0; i < 4; i++)
            {
                _now += TickSeconds;
                transport.Poll(events);
            }
            Assert.AreEqual(0, inner.Delivered,
                "A packet reached the inner transport before its simulated latency had elapsed - the injected clock is not being honoured.");

            for (int i = 0; i < 3; i++)
            {
                _now += TickSeconds;
                transport.Poll(events);
            }
            Assert.AreEqual(1, inner.Delivered,
                "A packet never arrived after its simulated latency elapsed - it is stuck in the delay queue.");

            // And with total loss, nothing may ever arrive.
            _simulator.PacketLossPercent = 100f;
            transport.Send(1, new ArraySegment<byte>(payload), SendMode.Unreliable);
            for (int i = 0; i < 20; i++)
            {
                _now += TickSeconds;
                transport.Poll(events);
            }
            Assert.AreEqual(1, inner.Delivered, "A packet was delivered at 100% simulated loss.");
        }

        // ------------------------------------------------------------------
        // Input cursor: the three bands under loss
        // ------------------------------------------------------------------

        /// <summary>
        /// MaxExtrapolatedInputTicks (4) and MaxConsecutiveInputMisses (8) define three bands as a
        /// client's input goes missing: extrapolate briefly, then stand still, then re-derive the
        /// playout cursor. Under real loss all three are reachable; with a lossless transport only
        /// the first ever is.
        ///
        /// This is the path the GATE 3 Phase A fix changed - the re-arm used to mark
        /// LastProcessedInputTick, which discarded input the peer was already holding. The peer must
        /// come back to executing real input once the client resumes.
        /// </summary>
        [Test]
        public void InputCursor_RecoversAfterSustainedLoss()
        {
            Connect(latencyMs: 40f, lossPercent: 0f, jitterMs: 0f, seed: 11);

            var peer = _server.Connections.GetByConnectionId(1);
            Assert.IsNotNull(peer, "Expected the authenticated client to be connection 1.");

            // Feed clean input so the server locks onto the stream.
            SendInputBurst(count: 12);
            Pump(20);
            uint executedAfterCleanRun = peer.LastExecutedInputTick;

            // Total blackout on the client's uplink. The cursor should advance, starve, and settle
            // rather than spin.
            _simulator.PacketLossPercent = 100f;
            Pump(40);

            // Restore the link and resume sending. The peer must re-derive its cursor onto the new
            // input rather than staying stuck behind the gap.
            _simulator.PacketLossPercent = 0f;
            SendInputBurst(count: 12);

            // Checked immediately after the burst, while input is still flowing. Pumping idle ticks
            // first and then asserting "not buffering" would be asserting the opposite of the
            // settling behaviour the next test pins - the peer re-arms once the stream stops, and
            // that is correct.
            Assert.IsFalse(peer.IsInputBufferBuffering,
                "The peer is still buffering while fresh input is arriving - the bootstrap never fired, " +
                "so it is stuck behind input it already holds.");
            Assert.Greater(peer.LastExecutedInputTick, executedAfterCleanRun,
                "The playout cursor never advanced past where the blackout started: the peer is stuck " +
                "behind input it already holds, which is what the re-arm marker exists to prevent.");
        }

        /// <summary>
        /// A client that goes quiet must come to rest, not stutter forever. The re-arm loop is
        /// self-limiting only because the marker blocks re-bootstrapping onto stale ring slots;
        /// without that this spins between bootstrap and starvation every few ticks.
        /// </summary>
        [Test]
        public void InputCursor_SettlesWhenClientGoesSilent()
        {
            Connect(latencyMs: 20f, lossPercent: 0f, jitterMs: 0f, seed: 13);

            var peer = _server.Connections.GetByConnectionId(1);
            SendInputBurst(count: 8);
            Pump(20);

            // Silence. Not loss - the client simply stops producing input.
            Pump(60);
            uint settledAt = peer.LastExecutedInputTick;
            Pump(60);

            Assert.AreEqual(settledAt, peer.LastExecutedInputTick,
                "The playout cursor kept moving for a client that has sent nothing. It is replaying " +
                "stale ring slots instead of coming to rest.");
        }

        /// <summary>Sends <paramref name="count"/> consecutive input ticks from the client.</summary>
        private void SendInputBurst(int count)
        {
            for (int i = 0; i < count; i++)
            {
                var payload = System.Buffers.ArrayPool<byte>.Shared.Rent(8);
                for (int b = 0; b < 8; b++) payload[b] = (byte)(i + b);
                _client.SendInput(new ArraySegment<byte>(payload, 0, 8));

                _now += TickSeconds;
                _client.PlaybackTick();
                _server.PlaybackTick();
            }
        }

        // ------------------------------------------------------------------
        // Clock control under real drops
        // ------------------------------------------------------------------

        /// <summary>
        /// ClientClockControllerTests already covers 0/60/80/200ms and ±3 ticks of jitter through a
        /// simulated loop. What it cannot do is drop packets: its loop always delivers. This runs the
        /// real client against real loss and asserts the tick-rate scale stays inside its clamp and
        /// never becomes non-finite.
        ///
        /// The clamp matters because the correction is applied per tick: a scale that runs away, or
        /// goes NaN on a divide by a zero delta, desynchronises the client permanently rather than
        /// visibly failing.
        /// </summary>
        [Test]
        public void ClockController_StaysBounded_UnderLossAndJitter()
        {
            Connect(latencyMs: 80f, lossPercent: 20f, jitterMs: 15f, seed: 17);

            float minScale = float.MaxValue, maxScale = float.MinValue;

            for (int i = 0; i < 400; i++)
            {
                Pump(1);
                float scale = _client.Tick.TickRateScale;

                Assert.IsFalse(float.IsNaN(scale), $"TickRateScale became NaN at iteration {i}.");
                Assert.IsFalse(float.IsInfinity(scale), $"TickRateScale became infinite at iteration {i}.");

                if (scale < minScale) minScale = scale;
                if (scale > maxScale) maxScale = scale;
            }

            // MaxTickRateCorrection is 0.05, so the scale is 1 +/- 0.05 by construction. Asserting
            // the bound rather than the constant, so a widened clamp still has to be deliberate.
            Assert.GreaterOrEqual(minScale, 1f - 0.05f - 1e-4f,
                $"TickRateScale fell to {minScale}, outside the +/-5% correction clamp.");
            Assert.LessOrEqual(maxScale, 1f + 0.05f + 1e-4f,
                $"TickRateScale rose to {maxScale}, outside the +/-5% correction clamp.");
        }

        // ------------------------------------------------------------------
        // The loop survives sustained adverse conditions
        // ------------------------------------------------------------------

        /// <summary>
        /// The blunt one: run the whole stack at heavy loss, high latency and heavy jitter for a
        /// sustained period and require it to stay connected and keep processing. Nothing in the
        /// suite previously ran the real server and client against a lossy link at all, so a
        /// regression that only bites under loss had no test that could see it.
        /// </summary>
        [Test]
        public void FullLoop_SurvivesSustainedAdverseConditions()
        {
            Connect(latencyMs: 120f, lossPercent: 30f, jitterMs: 40f, seed: 23);

            Assert.DoesNotThrow(() =>
            {
                for (int round = 0; round < 20; round++)
                {
                    SendInputBurst(count: 5);
                    Pump(10);
                }
            }, "The server/client loop threw under sustained loss, latency and jitter.");

            var peer = _server.Connections.GetByConnectionId(1);
            Assert.IsNotNull(peer, "The client was dropped entirely under adverse conditions.");
            Assert.AreEqual(PeerState.Connected, peer.State,
                "The peer left the Connected state under conditions it is expected to ride out.");
        }

        /// <summary>
        /// Out-of-order arrival is what jitter actually produces. Heavy jitter with no loss must
        /// still deliver every input the client sends - reordered, but never abandoned.
        ///
        /// Asserted on the server's view of the input stream rather than on the client's
        /// LatestServerTickReceived: with no replicated entities the server broadcasts no snapshots,
        /// so that field never moves past the Welcome tick and an assertion on it would fail for a
        /// reason that has nothing to do with jitter.
        /// </summary>
        [Test]
        public void InputStream_KeepsAdvancing_UnderHeavyJitter()
        {
            Connect(latencyMs: 60f, lossPercent: 0f, jitterMs: 50f, seed: 29);

            var peer = _server.Connections.GetByConnectionId(1);
            Assert.IsNotNull(peer);

            SendInputBurst(count: 10);
            Pump(30);
            uint afterFirstBurst = peer.LastProcessedInputTick;
            Assert.Greater(afterFirstBurst, 0u,
                "No input reached the server at all under jitter - the uplink is not delivering.");

            SendInputBurst(count: 10);
            Pump(30);

            Assert.Greater(peer.LastProcessedInputTick, afterFirstBurst,
                "The server stopped accepting input under jitter alone. Reordered packets are being " +
                "discarded without the stream ever recovering.");
        }
    }
}
