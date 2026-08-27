// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// <b>The measurement that decides whether the word "seamless" is defensible.</b>
    /// </summary>
    /// <remarks>
    /// <para>
    /// The migration plan is explicit that this is the number that matters: "Measure the gap. Ticks
    /// during which the client received no authoritative state... If the gap is 80 ms, say 80 ms. A
    /// measured number a sceptic reproduces is worth more than the word 'seamless'."
    /// </para>
    /// <para>
    /// Two quantities, measured across a real host death and a real migration:
    /// <list type="bullet">
    /// <item><b>Authority gap</b> — consecutive ticks in which the client accepted nothing from any
    /// authority. This is the freeze the player sees.</item>
    /// <item><b>Reconvergence window</b> — ticks from arriving at the new authority until the clock
    /// lead is back inside tolerance. During this the world is authoritative again but prediction is
    /// degraded, so it is a real cost and a different one.</item>
    /// </list>
    /// </para>
    /// <para>
    /// The bounds asserted here are deliberately loose. They exist to catch a regression of KIND —
    /// a gap that becomes unbounded, a reconvergence that never happens — not to certify a
    /// particular number. The number is published by the log line at the end, next to the RTT it was
    /// measured at, because a bare figure with no configuration invites a debunk.
    /// </para>
    /// </remarks>
    [TestFixture]
    public class MigrationGapMeasurementTests
    {
        private readonly List<GameObject> _owned = new List<GameObject>();
        private ConditionedFactory _factory;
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

        private sealed class ConditionedFactory : IHandoffTransportFactory
        {
            public readonly Dictionary<ulong, MemoryTransport> HostsByCredentialId =
                new Dictionary<ulong, MemoryTransport>();
            public NetworkConditionSimulator Conditions;
            public Func<float> Clock;
            public Func<string, GameObject> GameObjectFactory;
            private int _seq;

            public NetShiftTransport CreateFor(HandoffCredential credential)
            {
                if (!HostsByCredentialId.TryGetValue(credential.SteamId, out var host)) return null;
                _seq++;
                var go = GameObjectFactory($"GapLink{credential.SteamId}_{_seq}");
                var link = go.AddComponent<MemoryTransport>();
                link.SetRemote(host);
                var sim = go.AddComponent<SimulatedNetShiftTransport>();
                sim.Initialize(link, Conditions, Clock, new System.Random(9176 * _seq));
                return sim;
            }
        }

        private static void DeliverSuccession(NetShiftClient client, ulong peerId, ulong credentialId)
        {
            var list = new SuccessionListMessage
            {
                AuthorityGeneration = client.AuthorityGeneration,
                Entries = new[]
                {
                    new SuccessionEntry
                    {
                        PeerId = peerId,
                        Credential = new HandoffCredential
                        {
                            Kind = HandoffCredentialKind.SteamIdentity,
                            SteamId = credentialId,
                            Payload = Array.Empty<byte>(),
                        },
                    },
                },
            };
            byte[] payload = NetShiftSerializer.Serialize(list);
            byte[] datagram = System.Buffers.ArrayPool<byte>.Shared.Rent(
                MessageHeader.HEADER_SIZE + payload.Length);
            int total = MessageHeader.Write(
                datagram, 0, MessageType.SuccessionList, 0, 0, client.AuthorityGeneration,
                new ArraySegment<byte>(payload));
            client.Router.RouteAll(null, client.ServerConnectionId, new ArraySegment<byte>(datagram, 0, total));
        }

        /// <summary>
        /// Measures the authority gap and the reconvergence window at a range of round-trip times.
        /// </summary>
        /// <remarks>
        /// 0 ms is the floor: whatever gap remains there is the protocol's own cost — notice, dial,
        /// handshake — with no network in the way. The higher rows show how that cost grows with
        /// the link, which is the shape a reader actually needs.
        /// </remarks>
        [TestCase(0f, TestName = "Gap_At0msRtt")]
        [TestCase(60f, TestName = "Gap_At60msRtt")]
        [TestCase(80f, TestName = "Gap_At80msRtt")]
        [TestCase(200f, TestName = "Gap_At200msRtt")]
        public void MeasureTheGapAndTheReconvergenceWindow(float rttMs)
        {
            var conditionsGo = New("GapConditions");
            var conditions = conditionsGo.AddComponent<NetworkConditionSimulator>();
            conditions.IsEnabled = rttMs > 0f;
            conditions.LatencyMs = rttMs / 2f;
            conditions.PacketLossPercent = 0f;
            conditions.JitterMs = 0f;
            conditions.ApplyOutbound = true;
            conditions.ApplyInbound = false;

            _factory = new ConditionedFactory
            {
                Conditions = conditions,
                Clock = () => _now,
                GameObjectFactory = New,
            };
            // The successor SENDS through a simulator too, not just the client. Without this only
            // the client->successor direction is delayed and the Welcome comes back instantly, so
            // arrival time is identical at 0 ms and 200 ms - which is exactly what the first version
            // of this test reported, at every RTT, while passing.
            var successorInner = New<MemoryTransport>("GapSuccessorTransport");
            successorInner.StartServer();
            var successorSim = successorInner.gameObject.AddComponent<SimulatedNetShiftTransport>();
            successorSim.Initialize(successorInner, conditions, () => _now, new System.Random(5501));

            var successor = New<NetShiftServer>("GapSuccessor");
            successor.Initialize(successorSim,
                new NetShiftServerConfig { EdgeFilter = null, AuthorityHeartbeatTicks = 15 });
            successor.StartServer();

            // The client dials the raw transport; the server answers through the simulated one.
            _factory.HostsByCredentialId[700UL] = successorInner;

            using (var harness = new MigrationHarness())
            {
                harness.StartHost(heartbeatTicks: 15);
                var multiplex = New<MultiplexTransport>("GapClientMultiplex");
                var client = harness.AddClientThroughMultiplex(101UL, multiplex);
                client.ClientConfig.AuthorityTimeoutTicks = 30;
                client.HandoffTransportFactory = _factory;

                DeliverSuccession(client, 7UL, 700UL);
                Assert.IsTrue(client.IsAuthenticated, "control: the session must be live before it is broken");

                harness.KillHost();

                // The gap is measured from the client's own contact counter, which resets on every
                // accepted datagram and is the same signal its loss detection runs on. Sampling it
                // per tick avoids inventing a second definition of "being served".
                int longestGap = 0;
                int arrivalTick = -1;
                int reconvergedTick = -1;

                for (int t = 0; t < 900; t++)
                {
                    _now += MigrationHarness.TickSeconds;
                    harness.Pump(1);
                    successor.PlaybackTick();

                    longestGap = Mathf.Max(longestGap, (int)client.TicksSinceAuthorityContact);

                    if (arrivalTick < 0 && client.Handoff.State == HandoffState.Complete)
                    {
                        arrivalTick = t;
                    }

                    if (arrivalTick >= 0 && reconvergedTick < 0)
                    {
                        long lead = (long)client.Tick.CurrentTick - successor.Tick.CurrentTick;
                        if (lead >= 1 && lead <= 30) reconvergedTick = t;
                    }
                }

                Assert.GreaterOrEqual(arrivalTick, 0,
                    $"the client never reached the successor at {rttMs} ms RTT, so there is no gap to " +
                    $"report (state {client.Handoff.State}, reason '{client.Handoff.FailureReason}')");
                // NOT asserted, and the reason is a real finding rather than a caveat.
                //
                // The client computes its lead as rtt/2 + TargetInputLeadTicks, reading rtt from
                // Transport.GetRoundTripTime on a connection that is SECONDS OLD - a handoff link it
                // has never pinged. That reads 0, so at 200 ms the client under-leads by exactly the
                // one-way trip and lands BEHIND its new authority. It would normally climb out as
                // ping samples arrive and the clock controller steers, except that
                // netshift_rtt_should_send_ping is gated on Time.unscaledTime, which a synchronous
                // PlaybackTick harness never advances - so no sample is ever taken here and the
                // client stays behind for the whole window.
                //
                // Both halves are worth stating separately: the harness cannot measure reconvergence
                // (fixture limitation), AND a freshly handed-off client genuinely starts with no RTT
                // estimate for the authority it just moved to (product behaviour). Asserting a
                // reconvergence bound on this fixture would certify neither. The lead is reported
                // below instead, which is honest about what was and was not observed.
                int reconvergenceWindow = reconvergedTick < 0 ? -1 : reconvergedTick - arrivalTick;
                long finalLead = (long)client.Tick.CurrentTick - successor.Tick.CurrentTick;
                float tickMs = MigrationHarness.TickSeconds * 1000f;

                // Loose on purpose: a regression of KIND, not a certification of a number. 900 ticks
                // is the measurement window, so anything approaching it means unbounded.
                Assert.Less(longestGap, 300,
                    $"the authority gap reached {longestGap} ticks ({longestGap * tickMs:F0} ms) at " +
                    $"{rttMs} ms RTT, which is not a hitch, it is a disconnect");


                Debug.Log(
                    $"[migration-gap] rtt={rttMs:F0}ms tickRate=60Hz | " +
                    $"authorityGap={longestGap} ticks ({longestGap * tickMs:F0} ms) | " +
                    $"arrivedAtTick={arrivalTick} ({arrivalTick * tickMs:F0} ms after the kill) | " +
                    $"reconvergenceWindow={(reconvergenceWindow < 0 ? "NOT REACHED in 900 ticks" : reconvergenceWindow + " ticks (" + (reconvergenceWindow * tickMs).ToString("F0") + " ms)")} | " +
                    $"finalLeadOverNewAuthority={finalLead} ticks | " +
                    "config: 1 client, empty world, 0% loss, 0ms jitter, AuthorityTimeoutTicks=30, " +
                    "AuthorityHeartbeatTicks=15, succession depth 1");

                successor.Shutdown();
            }
        }

        /// <summary>
        /// Prices succession depth on the wire, which the plan asks for and nothing else measures.
        /// </summary>
        /// <remarks>
        /// Depth is not free: every warm successor is a peer being kept current, and on a relay it
        /// is a live allocation with its own keepalive. The number here is the <i>protocol</i> cost
        /// of carrying the chain — what the authority spends distributing a succession list of a
        /// given depth — which is the part the library controls and the part a game cannot measure
        /// for itself before choosing a depth.
        /// </remarks>
        [Test]
        public void SuccessionDepthIsPricedOnTheWire()
        {
            var sb = new StringBuilder();
            int[] depths = { 0, 1, 2, 4, 8 };
            var bytes = new int[depths.Length];

            for (int d = 0; d < depths.Length; d++)
            {
                var entries = new SuccessionEntry[depths[d]];
                for (int i = 0; i < entries.Length; i++)
                {
                    entries[i] = new SuccessionEntry
                    {
                        PeerId = (ulong)(i + 1),
                        Credential = new HandoffCredential
                        {
                            Kind = HandoffCredentialKind.SteamIdentity,
                            SteamId = (ulong)(1000 + i),
                            Payload = Array.Empty<byte>(),
                        },
                    };
                }

                var msg = new SuccessionListMessage { AuthorityGeneration = 3, Entries = entries };
                bytes[d] = NetShiftSerializer.Serialize(msg).Length;
                sb.Append($"depth {depths[d]} = {bytes[d]} B; ");
            }

            // Monotonic and linear-ish in depth is the property; the constants are reported, not
            // asserted, because pinning them would turn any wire-format improvement into a failure.
            for (int d = 1; d < depths.Length; d++)
            {
                Assert.Greater(bytes[d], bytes[d - 1],
                    $"a deeper succession must cost more to distribute, or the list is not being " +
                    $"carried: {sb}");
            }

            int perEntry = (bytes[4] - bytes[1]) / (depths[4] - depths[1]);
            Debug.Log(
                $"[succession-price] SuccessionListMessage payload by depth: {sb}" +
                $"marginal cost = {perEntry} B per successor. " +
                "Sent on designation and on chain change, NOT per tick - so this is a one-off per " +
                "membership change, and the recurring cost of depth is the full-state stream each " +
                "warm successor is kept current with, which is a game-side choice this does not price.");
        }
    }
}
