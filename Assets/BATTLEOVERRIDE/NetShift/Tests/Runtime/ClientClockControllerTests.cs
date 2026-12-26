using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// Coverage for the client clock shim: NetShiftClient.UpdateClockEstimate, the accumulator-driven
    /// FixedUpdate pump that consumes its output, and the DesiredLeadTicks formula that stayed in C#.
    ///
    /// <b>The control law itself is no longer tested here.</b> It lives in
    /// <c>NetShiftCore/src/timing/clock.rs</c> and is covered by that module's own tests, which run in
    /// under a second against Unity's ~60-90 s floor per invocation. What is left here is everything a
    /// Rust test cannot see: that the shim passes the right arguments in the right order, applies the
    /// answer to the right fields, and resets the estimate where the estimate has been invalidated.
    ///
    /// Two of these are argument-order proofs rather than behaviour proofs, and they are the reason
    /// the file is not shorter. <c>netshift_clock_configure</c> takes six bare floats;
    /// <see cref="RateCorrection_IsClampedToFivePercent"/> and
    /// <see cref="Estimate_SmoothsSingleOutlierSample"/> between them pin <c>estimate_alpha</c> and
    /// <c>max_tick_rate_correction</c> to the right slots, which no amount of Rust-side testing can.
    ///
    /// One closed-loop test is kept for the same reason: swapping the <c>server_tick</c> and
    /// <c>client_tick</c> arguments inverts the whole loop, and running it to convergence is the
    /// cheapest thing that says so unambiguously.
    ///
    /// The controller is driven directly rather than through a live handshake on purpose. Its only
    /// inputs are (accepted server tick, RoundTripTime) and its only outputs are CurrentTick,
    /// TickRateScale and the accumulator, so driving those directly tests the shim rather than the
    /// packet plumbing that happens to deliver its input.
    /// </summary>
    [TestFixture]
    public class ClientClockControllerTests
    {
        private const float FixedDelta = 1f / 60f;

        // Mirrored from NetShiftClient, which is where these are declared and from where they are
        // pushed across to the core. Duplicated deliberately: if the constants there are retuned,
        // these assertions should fail and force a conscious re-read of the tests rather than
        // silently re-deriving the expected behaviour from the implementation.
        private const float MaxTickRateCorrection = 0.05f;
        private const int ClockHardSnapTicks = 30;
        private const float ClockEstimateAlpha = 0.1f;
        private const float ClockCorrectionGain = 0.02f;

        /// <summary>Null transport whose only job is to report a settable round-trip time.</summary>
        private sealed class RttTransport : ITransport
        {
            public float Rtt;

            public void StartServer() { }
            public void ConnectClient() { }
            public void Shutdown() { }
            public bool IsActive => true;
            public void Poll(List<TransportEvent> events) { }

            public void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
            }

            public void Send(uint connectionId, ArraySegment<byte> data, SendMode mode) { }
            public void Broadcast(ArraySegment<byte> data, SendMode mode) { }
            public void Disconnect(uint connectionId) { }
            public float GetRoundTripTime(uint connectionId) => Rtt;
            public float GetPacketLoss(uint connectionId) => 0f;
            public AssertedIdentity? GetAssertedIdentity(uint connectionId) => null;
            public void SetConnectionToken(uint connectionId, object token) { }
            public object GetConnectionToken(uint connectionId) => null;
            public string TransportName => "RttTransport";
            public void Dispose() { }
        }

        private static readonly MethodInfo UpdateClockEstimateMethod =
            typeof(NetShiftClient).GetMethod("UpdateClockEstimate", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly MethodInfo DesiredLeadTicksMethod =
            typeof(NetShiftClient).GetMethod("DesiredLeadTicks", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly MethodInfo FixedUpdateMethod =
            typeof(NetShiftClient).GetMethod("FixedUpdate", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly MethodInfo OnPeerDisconnectedMethod =
            typeof(NetShiftClient).GetMethod("OnPeerDisconnected", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly PropertyInfo RoundTripTimeProperty =
            typeof(NetShiftClient).GetProperty("RoundTripTime");
        private static readonly PropertyInfo IsRunningProperty =
            typeof(NetShiftPeer).GetProperty("IsRunning");
        private static readonly FieldInfo TickAccumulatorField =
            typeof(NetShiftClient).GetField("_tickAccumulator", BindingFlags.NonPublic | BindingFlags.Instance);

        private GameObject _go;
        private NetShiftClient _client;
        private RttTransport _transport;
        private NetShiftClientConfig _config;
        private float _originalFixedDelta;

        [SetUp]
        public void SetUp()
        {
            // Reflection is load-bearing here, so fail loudly and specifically if the shim was
            // renamed rather than silently passing a test that no longer touches anything.
            Assert.IsNotNull(UpdateClockEstimateMethod, "NetShiftClient.UpdateClockEstimate not found.");
            Assert.IsNotNull(DesiredLeadTicksMethod, "NetShiftClient.DesiredLeadTicks not found.");
            Assert.IsNotNull(FixedUpdateMethod, "NetShiftClient.FixedUpdate not found.");
            Assert.IsNotNull(OnPeerDisconnectedMethod, "NetShiftClient.OnPeerDisconnected not found.");
            Assert.IsNotNull(RoundTripTimeProperty, "NetShiftClient.RoundTripTime not found.");
            Assert.IsNotNull(IsRunningProperty, "NetShiftPeer.IsRunning not found.");
            Assert.IsNotNull(TickAccumulatorField, "NetShiftClient._tickAccumulator not found.");

            _originalFixedDelta = Time.fixedDeltaTime;
            Time.fixedDeltaTime = FixedDelta;

            _go = new GameObject("ClockControllerClient");
            _client = _go.AddComponent<NetShiftClient>();
            _transport = new RttTransport();
            _config = new NetShiftClientConfig();

            // Initialize is what pushes the tuning across to the process-global native controller and
            // resets its estimate, so every test starts from a known, freshly configured core.
            _client.Initialize(_transport, _config);
        }

        [TearDown]
        public void TearDown()
        {
            Time.fixedDeltaTime = _originalFixedDelta;
            if (_go != null) GameObject.DestroyImmediate(_go);
        }

        // --- helpers -----------------------------------------------------------------------

        private void SetRtt(float seconds)
        {
            _transport.Rtt = seconds;
            RoundTripTimeProperty.SetValue(_client, seconds);
        }

        private void FeedServerTick(uint acceptedServerTick)
        {
            UpdateClockEstimateMethod.Invoke(_client, new object[] { acceptedServerTick });
        }

        private float DesiredLead() => (float)DesiredLeadTicksMethod.Invoke(_client, null);

        private static float RttTicks(float rttSeconds) => rttSeconds / FixedDelta;

        /// <summary>
        /// Drives the offset estimate to convergence against a held (client tick, server tick) pair,
        /// so a test can assert on the steady-state response to a known displacement rather than on
        /// one filtered sample. Only valid for displacements inside the snap band.
        /// </summary>
        private void SettleAt(uint serverTick, int samples = 200)
        {
            for (int i = 0; i < samples; i++) FeedServerTick(serverTick);
        }

        // --- the shim is actually reaching the core ----------------------------------------

        /// <summary>
        /// The three controller internals must arrive intact and self-consistent. This is the test
        /// that fails if the 24-byte ClockUpdate mirror ever drifts from the Rust struct: a layout
        /// mismatch reinterprets these fields as each other's bytes, and the identity below stops
        /// holding long before anything else looks wrong.
        ///
        /// It is also the observability contract. The control law is closed source, so an integrator
        /// diagnosing a drifting client has exactly these three numbers to work with; they are
        /// published on the client and written to the verbose log. If this test cannot read them,
        /// neither can a studio.
        /// </summary>
        [Test]
        public void ClockUpdate_PublishesOffsetLeadAndError_Consistently()
        {
            SetRtt(0.060f);

            _client.Tick.SetTick(5000);
            FeedServerTick(4990);

            var u = _client.LastClockUpdate;

            // A first sample seeds the offset exactly: server is 10 ticks behind the client's clock,
            // plus one one-way trip of catch-up.
            float expectedOffset = -10f + (RttTicks(0.060f) * 0.5f);
            Assert.That(u.OffsetTicks, Is.EqualTo(expectedOffset).Within(0.01f),
                "The published offset is not the offset the core was handed the inputs for - either " +
                "the ClockUpdate mirror has drifted from the Rust struct, or the arguments are swapped.");

            Assert.That(u.DesiredLeadTicks, Is.EqualTo(DesiredLead()).Within(0.01f),
                "The core's desired lead disagrees with NetShiftClient.DesiredLeadTicks. Those two " +
                "formulas are deliberately duplicated - HandleWelcome needs the lead before any " +
                "sample exists - so this is the only thing stopping them being edited apart.");

            // error = -(offset + lead), by construction. Nothing else needs to be re-derived here;
            // the point is that all three fields describe the same sample.
            Assert.That(u.ErrorTicks, Is.EqualTo(-(u.OffsetTicks + u.DesiredLeadTicks)).Within(0.01f),
                "offset, lead and error do not describe the same sample.");
        }

        /// <summary>
        /// The estimate must be dropped when the session it was measured against ends. Observable
        /// because a re-seeded controller takes its next sample whole instead of blending 10% of it
        /// into a stale value - so the difference between "reset happened" and "reset did not" is a
        /// factor of ten in the reported offset, not a rounding error.
        /// </summary>
        [Test]
        public void Disconnect_DropsTheEstimate_SoTheNextSampleReseeds()
        {
            SetRtt(0f);

            _client.Tick.SetTick(1000);
            SettleAt(1000);
            Assert.That(_client.LastClockUpdate.OffsetTicks, Is.EqualTo(0f).Within(0.01f),
                "Precondition: a converged controller sitting level with the server has a ~0 offset.");

            OnPeerDisconnectedMethod.Invoke(_client, new object[] { 0u });

            // A 10-tick displacement. Blended in at alpha=0.1 it would read as ~1; re-seeded it reads
            // as the whole 10.
            FeedServerTick(1010);

            Assert.That(_client.LastClockUpdate.OffsetTicks, Is.EqualTo(10f).Within(0.01f),
                "The offset was blended rather than re-seeded, so netshift_clock_reset never ran on " +
                "disconnect and the next session inherits an estimate of the last one's timeline.");
        }

        /// <summary>
        /// A reliable payload released from a send backlog arrives now but carries the tick it was
        /// written at. It must not steer the clock: 500 ticks is far past the snap band, so a client
        /// that believed it would jump backwards and then forwards again on the next fresh ping.
        /// </summary>
        [Test]
        public void StaleEnvelope_DoesNotMoveTheClock()
        {
            var handleFrame = typeof(NetShiftClient).GetMethod("HandleFrameReceived", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(handleFrame, "NetShiftClient.HandleFrameReceived not found.");
            SetRtt(0f);

            _client.Tick.SetTick(1003);
            handleFrame.Invoke(_client, new object[] { 1000u });
            var fresh = _client.LastClockUpdate;
            Assert.That(fresh.OffsetTicks, Is.EqualTo(-3f).Within(0.01f), "Precondition: a fresh envelope feeds the clock.");

            handleFrame.Invoke(_client, new object[] { 500u });
            Assert.AreEqual(1003u, _client.Tick.CurrentTick, "A stale envelope snapped the clock.");
            Assert.AreEqual(fresh.OffsetTicks, _client.LastClockUpdate.OffsetTicks, "A stale envelope fed the estimate.");
            Assert.AreEqual(1000u, _client.LatestServerTickReceived);

            _client.Tick.SetTick(1014);
            handleFrame.Invoke(_client, new object[] { 1001u });
            Assert.That(_client.LastClockUpdate.OffsetTicks, Is.EqualTo(-4f).Within(0.01f),
                "The next newer envelope must still feed the estimate (-3 blended with -13 at alpha 0.1).");
        }

        // --- the answer is applied to the right things -------------------------------------

        [Test]
        public void ClientBehindServer_RunsFaster()
        {
            SetRtt(0f);
            _client.Tick.SetTick((uint)(1000 + DesiredLead()) - 10);
            SettleAt(1000);

            Assert.Greater(_client.Tick.TickRateScale, 1f,
                "A client behind the server must run its tick pump faster to catch up.");
        }

        [Test]
        public void ClientAheadOfServer_RunsSlower()
        {
            SetRtt(0f);
            _client.Tick.SetTick((uint)(1000 + DesiredLead()) + 10);
            SettleAt(1000);

            Assert.Less(_client.Tick.TickRateScale, 1f,
                "A client ahead of the server must run its tick pump slower to fall back.");
        }

        /// <summary>
        /// Pins <c>max_tick_rate_correction</c> to the fourth slot of netshift_clock_configure. Six
        /// consecutive floats is an argument order nothing on the Rust side can validate.
        /// </summary>
        [Test]
        public void RateCorrection_IsClampedToFivePercent()
        {
            SetRtt(0f);

            // Sweep the sub-snap error band in both directions. Nothing in here may exceed the clamp:
            // a rate correction large enough to read as a speed change is the failure this bound
            // exists to prevent. Stops one short of the threshold on each side so a float error of a
            // few ULPs cannot tip an assertion into the snap path and make this flaky; the boundary
            // itself is covered by SmallError_DoesNotSnap.
            for (int offset = -(ClockHardSnapTicks - 1); offset <= ClockHardSnapTicks - 1; offset++)
            {
                // SettleAt fully re-converges the filter on each displacement, so the fixture does not
                // need rebuilding between iterations.
                _client.Tick.SetTick((uint)((5000 + DesiredLead()) + offset));
                SettleAt(5000);

                Assert.That(_client.Tick.TickRateScale,
                    Is.InRange(1f - MaxTickRateCorrection, 1f + MaxTickRateCorrection),
                    $"TickRateScale escaped the +/-{MaxTickRateCorrection:P0} clamp at an error of {offset} ticks.");
            }
        }

        /// <summary>
        /// A snap must land the clock on the target AND drop the pump's accumulator.
        ///
        /// The accumulator holds up to one tick of time measured against the clock the snap is
        /// abandoning. Carrying it across hands the pump that fraction of a tick on top of the
        /// snapped clock, so it steps once more than the snap intended - in the very frame the snap
        /// was meant to put the clock exactly where it belongs.
        /// </summary>
        [Test]
        public void ErrorBeyondSnapThreshold_HardSnaps_ResetsRate_AndClearsTheAccumulator()
        {
            SetRtt(0f);

            // Simulate a resume-from-sleep: the client wakes far behind the server. The first sample
            // seeds the offset exactly, so the full displacement reaches the snap test immediately.
            _client.Tick.SetTick(1000);
            _client.Tick.TickRateScale = 1f + MaxTickRateCorrection;

            // Just under a full step, so it is real owed time the pump has not yet delivered.
            TickAccumulatorField.SetValue(_client, FixedDelta * 0.9f);

            FeedServerTick(2000);

            uint expected = (uint)(2000 + DesiredLead());
            Assert.That(_client.Tick.CurrentTick, Is.EqualTo(expected).Within(1),
                "An error past the snap threshold must jump the clock straight onto the target.");
            Assert.AreEqual(1f, _client.Tick.TickRateScale,
                "The rate correction must reset to neutral after a snap, or the clock keeps sliding past the target.");
            Assert.AreEqual(0f, (float)TickAccumulatorField.GetValue(_client),
                "The snap left time in the accumulator that was measured against the abandoned clock. " +
                "The next FixedUpdate delivers it on top of the snapped tick.");
        }

        /// <summary>Pins <c>hard_snap_ticks</c> to the fifth configure slot.</summary>
        [Test]
        public void SmallError_DoesNotSnap()
        {
            SetRtt(0f);

            uint before = (uint)(2000 + DesiredLead()) - (ClockHardSnapTicks - 2);
            _client.Tick.SetTick(before);
            FeedServerTick(2000);

            Assert.AreEqual(before, _client.Tick.CurrentTick,
                "Errors inside the snap band must be eased out by the rate correction, not snapped.");
            Assert.AreNotEqual(1f, _client.Tick.TickRateScale,
                "An error inside the snap band must still produce a rate correction.");
        }

        /// <summary>Pins <c>estimate_alpha</c> to the third configure slot and the gain to the sixth.</summary>
        [Test]
        public void Estimate_SmoothsSingleOutlierSample()
        {
            SetRtt(0f);

            uint stable = (uint)(3000 + DesiredLead());
            _client.Tick.SetTick(stable);
            SettleAt(3000);
            Assert.AreEqual(1f, _client.Tick.TickRateScale, 0.0001f,
                "Precondition: a converged controller sitting on target should ask for no correction.");

            // One wildly late sample - a reordered or delayed datagram. The EWMA must absorb it.
            FeedServerTick(3000 - 20);

            // alpha = 0.1, so a 20-tick outlier moves the estimate ~2 ticks, giving an error of ~2
            // and a correction of ~2 * 0.02 = 0.04 - inside the clamp and invisible to a player.
            float expectedCorrection = 20f * ClockEstimateAlpha * ClockCorrectionGain;
            float correction = Mathf.Abs(_client.Tick.TickRateScale - 1f);

            Assert.Less(correction, MaxTickRateCorrection,
                "A single outlier sample must not saturate the rate correction - that is what the EWMA is for.");
            Assert.That(correction, Is.EqualTo(expectedCorrection).Within(0.005f),
                "The outlier response should match the EWMA weight, not the raw sample.");
        }

        /// <summary>
        /// DesiredLeadTicks stayed in C# - HandleWelcome needs it before any sample exists and there
        /// is no export that reports it standalone. So it gets its own coverage here, and
        /// <see cref="ClockUpdate_PublishesOffsetLeadAndError_Consistently"/> checks it still agrees
        /// with the core's copy.
        /// </summary>
        [Test]
        public void DesiredLead_ScalesWithRoundTripTime()
        {
            SetRtt(0f);
            float leadAtZeroRtt = DesiredLead();
            Assert.That(leadAtZeroRtt, Is.EqualTo(_config.TargetInputLeadTicks).Within(0.001f),
                "With no latency the lead is just the configured input-buffer depth.");

            // 60 ms is a normal competitive-FPS RTT and the exact value the RTT unit bug used to
            // inflate to 60 seconds. If units ever regress, this assertion moves by 1000x.
            SetRtt(0.060f);
            float leadAt60Ms = DesiredLead();
            float expected = (RttTicks(0.060f) * 0.5f) + _config.TargetInputLeadTicks;

            Assert.That(leadAt60Ms, Is.EqualTo(expected).Within(0.001f),
                "The lead must be one one-way trip plus the configured input buffer depth.");
            Assert.Greater(leadAt60Ms, leadAtZeroRtt, "Higher latency must produce a larger lead.");
        }

        // --- closed loop -------------------------------------------------------------------

        /// <summary>
        /// Runs the real loop: the server advances one tick per frame, the client sees a tick delayed
        /// by one one-way trip, and the client pump advances at whatever rate the shim asks for.
        /// Returns the settled lead - positive means the client is correctly running ahead.
        ///
        /// One survivor of what used to be five. The control law is Rust's to prove now; what this
        /// still catches is a shim that hands the core its arguments the wrong way round, which
        /// inverts the sign of the whole loop and drives the clock away from the target rather than
        /// onto it.
        /// </summary>
        private float RunClosedLoop(float rttSeconds, int startOffsetTicks, int frames)
        {
            SetRtt(rttSeconds);

            uint serverTick = 10000;
            float oneWayTicks = RttTicks(rttSeconds) * 0.5f;

            // Seed the filter from a correctly-placed clock, then displace the clock. This mirrors a
            // client that connected cleanly and later drifted.
            _client.Tick.SetTick((uint)(serverTick + DesiredLead()));
            FeedServerTick((uint)(serverTick - oneWayTicks));
            _client.Tick.SetTick((uint)((serverTick + DesiredLead()) + startOffsetTicks));

            float accumulator = 0f;

            for (int frame = 0; frame < frames; frame++)
            {
                serverTick++;

                // The client can only ever learn about a tick the server executed one trip ago.
                FeedServerTick((uint)Mathf.Max(1f, serverTick - oneWayTicks));

                // Mirror of NetShiftClient.FixedUpdate's accumulator, which is what consumes TickRateScale.
                accumulator += FixedDelta * Mathf.Max(0.5f, _client.Tick.TickRateScale);
                int steps = 0;
                while (accumulator >= FixedDelta && steps < _config.MaxTicksPerFrame)
                {
                    accumulator -= FixedDelta;
                    _client.Tick.Advance();
                    steps++;
                }
            }

            return (float)_client.Tick.CurrentTick - serverTick;
        }

        [Test]
        public void ClosedLoop_ConvergesOnDesiredLead_FromInsideSnapBand()
        {
            // 20 ticks behind: inside the snap band, so this proves the proportional term alone closes
            // the gap. At the +5% ceiling that is ~3 ticks/sec, so 10 seconds is ample.
            float finalLead = RunClosedLoop(0.060f, startOffsetTicks: -20, frames: 600);
            float expectedLead = DesiredLead();

            Assert.That(finalLead, Is.EqualTo(expectedLead).Within(2f),
                $"Controller failed to converge: settled at a lead of {finalLead:F1} ticks, wanted {expectedLead:F1}.");
            Assert.Greater(finalLead, 0f,
                "The client must settle AHEAD of the server. Settling behind starves the server's input buffer, " +
                "which is the exact failure the lead exists to prevent.");
        }

        // --- tick pump ---------------------------------------------------------------------
        //
        // The pump stays in C# and always will: it is the engine's fixed-step callback. These are the
        // only tests in this file that are not about the FFI boundary.

        [Test]
        public void Pump_AtNeutralRate_StepsExactlyOneTickPerFixedUpdate()
        {
            IsRunningProperty.SetValue(_client, true);
            _client.Tick.SetTick(0);
            _client.Tick.TickRateScale = 1f;

            for (int i = 0; i < 120; i++) FixedUpdateMethod.Invoke(_client, null);

            Assert.AreEqual(120u, _client.Tick.CurrentTick,
                "At a neutral rate the client pump must behave exactly like the old one-tick-per-FixedUpdate pump.");
        }

        [Test]
        public void Pump_AtFasterRate_DeliversMoreTicks()
        {
            IsRunningProperty.SetValue(_client, true);
            _client.Tick.SetTick(0);
            _client.Tick.TickRateScale = 1f + MaxTickRateCorrection;

            for (int i = 0; i < 200; i++) FixedUpdateMethod.Invoke(_client, null);

            // 200 frames at +5% owes 210 ticks.
            Assert.That(_client.Tick.CurrentTick, Is.EqualTo(210u).Within(1),
                "A +5% rate must actually deliver ~5% more ticks, or the correction is cosmetic.");
        }

        [Test]
        public void Pump_AtSlowerRate_DeliversFewerTicks()
        {
            IsRunningProperty.SetValue(_client, true);
            _client.Tick.SetTick(0);
            _client.Tick.TickRateScale = 1f - MaxTickRateCorrection;

            for (int i = 0; i < 200; i++) FixedUpdateMethod.Invoke(_client, null);

            Assert.That(_client.Tick.CurrentTick, Is.EqualTo(190u).Within(1),
                "A -5% rate must actually deliver ~5% fewer ticks.");
        }

        [Test]
        public void Pump_DropsBacklogRatherThanSpiralling()
        {
            IsRunningProperty.SetValue(_client, true);
            _client.Tick.SetTick(0);
            _client.Tick.TickRateScale = 1f;

            // Hand the pump a backlog far past MaxTicksPerFrame, as a long stall would.
            TickAccumulatorField.SetValue(_client, FixedDelta * 100f);

            FixedUpdateMethod.Invoke(_client, null);

            Assert.AreEqual((uint)_config.MaxTicksPerFrame, _client.Tick.CurrentTick,
                "The pump must cap catch-up at MaxTicksPerFrame in a single frame.");
            Assert.AreEqual(0f, (float)TickAccumulatorField.GetValue(_client),
                "Leftover backlog must be discarded, not carried into the next frame where it compounds.");
        }

        [Test]
        public void Pump_DoesNotAdvanceWhileStopped()
        {
            IsRunningProperty.SetValue(_client, false);
            _client.Tick.SetTick(77);

            for (int i = 0; i < 10; i++) FixedUpdateMethod.Invoke(_client, null);

            Assert.AreEqual(77u, _client.Tick.CurrentTick, "A stopped client must not step its clock.");
        }
    }
}
