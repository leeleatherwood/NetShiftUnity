using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using Unity.PerformanceTesting;
using UnityEngine;
using UnityEngine.TestTools;

namespace BATTLEOVERRIDE.NetShift.PerformanceTests
{
    /// <summary>
    /// Benchmarks for lag compensation recording overhead.
    /// Measures the cost of <c>HitboxRewinder.RecordTick()</c> during normal server ticks at
    /// various entity scales, including history buffer wrapping.
    ///
    /// <b>It used to measure nothing.</b> The harness attached only a <c>NetShiftEntity</c> and
    /// never a <c>HitboxTimeline</c>, so <c>registeredTimelines</c> was empty and
    /// <c>RecordTick</c> was a zero-iteration loop — which is why the 1000-entity and 5000-entity
    /// cases reported the same number, invariant in the one parameter they differ by.
    /// <c>WithHitboxes(true)</c> gives every entity a real timeline with one box part, and
    /// <see cref="AssertHitboxesAreRegistered"/> refuses to let that silently stop being true.
    /// </summary>
    // Unity's default per-test timeout is three minutes. Now that a tick does real work these
    // scenarios can take longer than that at the top of their parameter sweep, and a timeout reads
    // as a failing benchmark rather than as one that was not given time to run.
    [Timeout(1800000)]
    [TestFixture]
    public class LagCompensationBenchmarks
    {
        private const string SuiteName = "LagCompensation";

        private BenchmarkReportWriter _reportWriter;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            _reportWriter = new BenchmarkReportWriter(SuiteName);
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            _reportWriter.WriteReport();
        }

        [UnityTest, Performance]
        public IEnumerator LagComp_ServerTick_1000Entities()
        {
            yield return RunBenchmark(
                entityCount: 1000,
                clientCount: 1,
                tickMultiplier: 1,
                testName: "LagComp_ServerTick_1000Entities"
            );
        }

        [UnityTest, Performance]
        public IEnumerator LagComp_ServerTick_5000Entities()
        {
            yield return RunBenchmark(
                entityCount: 5000,
                clientCount: 1,
                tickMultiplier: 1,
                testName: "LagComp_ServerTick_5000Entities"
            );
        }

        /// <summary>
        /// Doubles the window so the native history ring (<c>MaxHitboxHistoryTicks</c>, 128 by
        /// default) wraps many times over and the benchmark includes the steady-state eviction
        /// cost rather than only the fill.
        /// </summary>
        [UnityTest, Performance]
        public IEnumerator LagComp_ServerTick_1000Entities_FullHistory()
        {
            yield return RunBenchmark(
                entityCount: 1000,
                clientCount: 1,
                tickMultiplier: 2,
                testName: "LagComp_ServerTick_1000Entities_FullHistory"
            );
        }

        private IEnumerator RunBenchmark(
            int entityCount,
            int clientCount,
            int tickMultiplier,
            string testName)
        {
            var builder = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(entityCount)
                .WithClientCount(clientCount)
                .WithAoi(false)
                .WithHitboxes(true)
                .WithServerConfig(config =>
                {
                    config.MaxEntities = entityCount + 100;
                    config.MaxConnections = clientCount + 10;
                });

            using (var harness = builder.Build())
            {
                harness.Initialize();

                int measurementTicks = BenchmarkWindow.MeasurementTicks(entityCount, clientCount) * tickMultiplier;

                var collector = new BenchmarkMetricCollector();
                var lagCompRecordSamples = new SampleGroup("LagCompRecordCpuMs", SampleUnit.Millisecond);
                var serverTickSamples = new SampleGroup("ServerTickCpuMs", SampleUnit.Millisecond);

                // Warmup
                yield return harness.RunWarmup(BenchmarkWindow.WarmupTicks);
                yield return harness.Settle();

                BenchmarkAssertions.AssertHarnessIsReplicating(harness);
                AssertHitboxesAreRegistered(harness, testName);

                // Measurement
                collector.Begin();
                float unscaledAtStart = Time.unscaledTime;
                var sw = Stopwatch.StartNew();
                long totalBytesSent = 0;
                long totalPeerBytesReceived = 0;

                yield return harness.PumpTicks(measurementTicks, _ =>
                {
                    StatShift.Tick();

                    double lagCompRecordMs = StatShift.GetTimingLast("netshift_server_hitbox_capture");
                    double serverTickMs = StatShift.GetTimingLast("netshift_server_tick_execution");

                    totalBytesSent += harness.Server.Stats.BytesSentThisTick;
                    for (int j = 0; j < harness.Peers.Length; j++)
                    {
                        totalPeerBytesReceived += harness.Peers[j].BytesReceivedLastPoll;
                    }

                    collector.RecordSample("LagCompRecordCpuMs", lagCompRecordMs);
                    collector.RecordSample("ServerTickCpuMs", serverTickMs);

                    Measure.Custom(lagCompRecordSamples, lagCompRecordMs);
                    Measure.Custom(serverTickSamples, serverTickMs);
                });

                sw.Stop();

                var metrics = collector.GetSummaries();

                var config = new Dictionary<string, object>
                {
                    { "entities", entityCount },
                    { "clients", clientCount },
                    { "hitboxTimelines", harness.Server.Rewinder.RegisteredCount },
                    { "warmupTicks", BenchmarkWindow.WarmupTicks },
                    { "measurementTicks", measurementTicks }
                };

                // ── Record, THEN assert ──
                //
                // Both assertions below throw, and this call used to sit under them, so a
                // regressing scenario wrote no numbers at all - see BenchmarkReportWriter.AddResult
                // for what that cost. The measurements are facts about the run and do not depend on
                // whether they pass.
                _reportWriter.AddResult(new BenchmarkReportWriter.BenchmarkResult
                {
                    TestName = testName,
                    Config = config,
                    DurationTicks = measurementTicks,
                    WallTimeMs = sw.Elapsed.TotalMilliseconds,
                    Metrics = metrics
                }, harness.Server != null ? harness.Server.NativeContext : 0UL);

                BenchmarkAssertions.AssertScenarioIsNotVacuous(
                    testName, totalBytesSent, totalPeerBytesReceived, measurementTicks, metrics, unscaledAtStart);
                BenchmarkAssertions.AssertWithinBaseline(SuiteName, testName, metrics);
            }
        }

        /// <summary>
        /// The guard that makes this suite's entity-count parameter mean something. An empty
        /// rewinder times an empty loop, and an empty loop is invariant in entity count — exactly
        /// the shape that let 1000 and 5000 report identical figures.
        /// </summary>
        private static void AssertHitboxesAreRegistered(NetShiftBenchmarkHarness harness, string testName)
        {
            Assert.IsNotNull(harness.Server.Rewinder, $"{testName}: the server has no HitboxRewinder.");
            Assert.AreEqual(harness.EntityCount, harness.Server.Rewinder.RegisteredCount,
                $"{testName}: {harness.Server.Rewinder.RegisteredCount} hitbox timelines registered for " +
                $"{harness.EntityCount} entities. RecordTick iterates the registered timelines, so a " +
                "short count means the benchmark is timing a loop over fewer entities than it reports.");

            Assert.Greater(StatShift.GetTimingLast("netshift_server_hitbox_capture"), 0.0,
                $"{testName}: hitbox capture recorded no time on the last warmup tick. RecordTick ran " +
                "over an empty list - this is the defect that made the two entity counts identical.");
        }
    }
}
