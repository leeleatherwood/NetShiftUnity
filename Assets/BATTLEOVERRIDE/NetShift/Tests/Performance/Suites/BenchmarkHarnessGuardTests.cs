using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace BATTLEOVERRIDE.NetShift.PerformanceTests
{
    /// <summary>
    /// Guards every benchmark in this assembly, and is the reason the assembly can be trusted at
    /// all.
    ///
    /// This is the same move as <c>Simulator_ActuallyDelaysAndDrops</c> in the network scenario
    /// tests. That test exists because six scenarios would otherwise have passed while testing
    /// nothing — the simulator was never delivering a packet, and every assertion downstream of it
    /// was true of an empty stream. This suite had the identical shape and worse: not one of its
    /// ~2,200 lines contained an <c>Assert.</c>, so <em>every</em> scenario passed while measuring
    /// an empty tick and publishing 29 bytes over 3,600 ticks as a thousand-entity broadcast.
    ///
    /// The scenario suites all call <c>BenchmarkAssertions.AssertHarnessIsReplicating</c> and
    /// <c>AssertScenarioIsNotVacuous</c>, so they carry the same guard inline. This file is the
    /// small, fast, readable statement of it — it runs in a couple of seconds, names each of the
    /// five defects individually, and fails on any one of them alone rather than on their combined
    /// symptom. "The suite reports no traffic" needed a completely different fix depending on
    /// which one it was, which is precisely why it took four gates to find them.
    /// </summary>
    // Unity's default per-test timeout is three minutes. Now that a tick does real work these
    // scenarios can take longer than that at the top of their parameter sweep, and a timeout reads
    // as a failing benchmark rather than as one that was not given time to run.
    [Timeout(1800000)]
    [TestFixture]
    public class BenchmarkHarnessGuardTests
    {
        private const int Entities = 60;
        private const int Clients = 3;
        private const int GuardTicks = 90;

        private static NetShiftBenchmarkHarness BuildHarness()
        {
            return new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(Entities)
                .WithClientCount(Clients)
                .WithSeed(7)
                .WithServerConfig(config =>
                {
                    config.MaxEntities = Entities + 100;
                    config.MaxConnections = Clients + 10;
                })
                .Build();
        }

        /// <summary>
        /// The whole guard in one test: the harness replicates, the wire carries bytes, the metrics
        /// have samples, none of them is exactly zero, and the clock moved.
        /// </summary>
        [UnityTest]
        public IEnumerator Benchmark_ActuallyMeasuresATickThatDidSomething()
        {
            using (var harness = BuildHarness())
            {
                harness.Initialize();

                yield return harness.RunWarmup(30);
                yield return harness.Settle();

                // Defects one, two and three, each named separately.
                BenchmarkAssertions.AssertHarnessIsReplicating(harness);

                var collector = new BenchmarkMetricCollector();
                collector.Begin();

                float unscaledAtStart = Time.unscaledTime;
                long totalServerBytesSent = 0;
                long totalPeerBytesReceived = 0;

                yield return harness.PumpTicks(GuardTicks, _ =>
                {
                    StatShift.Tick();

                    long sent = harness.Server.Stats.BytesSentThisTick;
                    long recv = 0;
                    for (int i = 0; i < harness.Peers.Length; i++) recv += harness.Peers[i].BytesReceivedLastPoll;

                    totalServerBytesSent += sent;
                    totalPeerBytesReceived += recv;

                    collector.RecordSample("ServerBytesSent", sent);
                    collector.RecordSample("ClientBytesReceived", recv);
                    collector.RecordSample("ServerTickCpuMs",
                        StatShift.GetTimingLast("netshift_server_tick_execution"));
                    collector.RecordSample("BroadcastCpuMs",
                        StatShift.GetTimingLast(ServerSnapshotBroadcaster.PhaseTotal));
                });

                var metrics = collector.GetSummaries();

                // Defect four (frozen clock) plus the zero-bytes / zero-samples / exactly-0.0 rules.
                BenchmarkAssertions.AssertScenarioIsNotVacuous(
                    "Benchmark_ActuallyMeasuresATickThatDidSomething",
                    totalServerBytesSent,
                    totalPeerBytesReceived,
                    GuardTicks,
                    metrics,
                    unscaledAtStart);

                // And the thing all of the above is really about: state actually crossed the wire,
                // in the quantity a replicated entity implies rather than a handful of stray
                // handshake bytes. 29 bytes over 3600 ticks passed every check that existed before.
                double perPeerPerEntityPerTick =
                    (double)totalServerBytesSent / GuardTicks / Entities / Clients;
                BenchmarkAssertions.AssertPlausibleBandwidth(
                    "Benchmark_ActuallyMeasuresATickThatDidSomething", perPeerPerEntityPerTick);

                // A wide band, because this guards against "most entities are not being serialized
                // at all" and against "every tick became a keyframe". It does not pin the wire
                // format - the ratchet does that.
                //
                // DERIVATION, and re-derive it whenever the encoding changes rather than nudging
                // the numbers. These bounds were 15/45 until Phase 2.3, derived from a 21-byte
                // delta; value-delta encoding took the payload from 12.04 to 5.03 bytes and the
                // lower bound started failing a green run on an unchanged harness.
                //
                //   record header      9 bytes   (u32 id + u8 type + i32 payload_len)
                //   delta payload     ~5 bytes   (measured; mask + zigzag position + rotation)
                //   => delta record  ~14 bytes   <- measured 14.03-14.59 here
                //
                //   spawn header     ~17 bytes   (varint prefab index + u64 owner + u64 controller)
                //   keyframe state   ~14 bytes   (absolute, not value-deltaed)
                //   => keyframe      ~40 bytes
                //
                // 11 sits above a header-only record (9-10 bytes, which is what "serialized
                // nothing" looks like) and below a real delta. 30 sits above a delta and below a
                // keyframe. Note the harness moves every entity every tick, so Phase 2.2's elision
                // never fires here - an average below a full delta means records are empty, not
                // that entities went quiet.
                Assert.Greater(perPeerPerEntityPerTick, 11.0,
                    $"Only {perPeerPerEntityPerTick:F3} bytes per entity per peer per tick reached " +
                    "the wire. A delta record is ~14 bytes and its header alone is 9, so at this " +
                    "figure the records are empty or most entities are not being serialized.");
                Assert.Less(perPeerPerEntityPerTick, 30.0,
                    $"{perPeerPerEntityPerTick:F3} bytes per entity per peer per tick. A delta " +
                    "record is ~14 bytes and a keyframe ~40; at this figure every tick is being " +
                    "sent as a keyframe, so no peer has a usable delta baseline.");
            }
        }

        /// <summary>
        /// Defect four on its own, stated in the simplest terms available: run the harness's
        /// measurement loop and check that wall-clock time moved.
        ///
        /// Worth its own test because the failure is invisible in the numbers. A frozen
        /// <c>Time.unscaledTime</c> does not make anything read zero — it makes ping traffic fire
        /// once in the entire run and per-second stats never roll over, so the suite quietly
        /// measures a server that never pings anyone and reports the warmup's throughput forever.
        /// </summary>
        [UnityTest]
        public IEnumerator Benchmark_WallClockAdvancesAcrossTheMeasurementLoop()
        {
            using (var harness = BuildHarness())
            {
                harness.Initialize();
                yield return harness.RunWarmup(10);

                float before = Time.unscaledTime;
                int ticks = 40;
                yield return harness.PumpTicks(ticks);
                float after = Time.unscaledTime;

                float elapsed = after - before;
                Assert.Greater(elapsed, 0f,
                    "Time.unscaledTime did not move across 40 ticks. The measurement loop is running " +
                    "inside a single frame, which is exactly what froze ping cadence and the " +
                    "per-second stat rollover for the whole of a 3600-tick run.");

                // PumpTicks paces each tick against the real clock, so wall time and tick time run
                // together. A wide band, because this asserts the two are commensurate, not equal -
                // a tick slower than its own budget legitimately overruns.
                //
                // This is the assertion that caught Time.captureDeltaTime not working: pinning it
                // to fixedDeltaTime advanced Time.unscaledTime by 0.0165s across 40 ticks against
                // 0.668s expected, i.e. it was still plain batchmode frame time. Real pacing
                // replaced it.
                float expected = ticks * Time.fixedDeltaTime;
                Assert.Greater(elapsed, expected * 0.5f,
                    $"{ticks} ticks advanced the clock by {elapsed}s against an expected {expected}s. " +
                    "Wall time is running behind tick time, so anything the server schedules in " +
                    "seconds - ping cadence, the per-second stat rollover - fires at a fraction of " +
                    "the rate it would in a real game. PumpTicks is no longer waiting out its " +
                    "per-tick deadline.");
            }
        }

        /// <summary>
        /// The delta path is the thing most of these scenarios claim to measure, and a peer that
        /// never acknowledges anything never gets one: its baseline stays pinned at 0, so every
        /// snapshot it receives is a full keyframe.
        ///
        /// Asserts both halves — that acknowledgement flows, and that it is actually cheaper than
        /// the keyframe it replaces. Without the second half, "acks are flowing" could be true
        /// while the broadcaster ignored them entirely.
        /// </summary>
        [UnityTest]
        public IEnumerator Benchmark_PeersEstablishADeltaBaseline()
        {
            using (var harness = BuildHarness())
            {
                harness.Initialize();
                yield return harness.RunWarmup(60);
                yield return harness.Settle();

                var peer = harness.ServerPeers[0];
                Assert.Greater(peer.LastAcknowledgedSnapshotTick, 0u,
                    "The server never advanced any peer's acknowledged snapshot tick, so peer.base_tick " +
                    "is 0 and every snapshot sent is a full keyframe.");

                // With SnapshotRate at its default 20 against a 50-60Hz tick, a keyframe goes out
                // every ticksPerSnapshot ticks and deltas fill the gap. Sampling per tick, the
                // cheapest tick must therefore be strictly cheaper than the most expensive one - if
                // every tick costs the same, every tick is a keyframe.
                long min = long.MaxValue, max = 0;
                yield return harness.PumpTicks(60, _ =>
                {
                    long sent = harness.Server.Stats.BytesSentThisTick;
                    if (sent < min) min = sent;
                    if (sent > max) max = sent;
                });

                Assert.Greater(max, 0L, "No tick sent anything.");
                Assert.Less(min, max,
                    $"Every tick sent exactly {max} bytes. Keyframes and deltas cost different " +
                    "amounts, so an invariant per-tick size means one of the two never happens - " +
                    "which is what a peer with no delta baseline looks like.");
            }
        }
    }
}
