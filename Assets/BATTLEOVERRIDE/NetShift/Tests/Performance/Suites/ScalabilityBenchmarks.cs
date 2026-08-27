using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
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
    /// Scalability stress tests — "how far can we push it" benchmarks.
    /// Each test creates a dedicated harness with extreme entity/client counts
    /// and measures per-tick CPU cost, bandwidth, GC pressure, and tick budget utilization.
    ///
    /// Tick budget = 1000/60 ≈ 16.67ms. <c>TickBudgetUtilizationPct</c> is tick execution PLUS
    /// snapshot broadcast over that budget — see the note at the sampling site for why the second
    /// term was missing and what it was hiding — and it is now asserted against, rather than
    /// computed and compared to nothing at all, which is what it did for its entire life.
    ///
    /// These scenarios are EXPECTED to blow the budget at the top end; that is the point of a scale
    /// test. The in-test bound is only a hang detector, and the real bound is the committed baseline
    /// in <c>ci/perf_baseline.txt</c> plus <c>scripts/perf_ratchet.sh</c>.
    /// </summary>
    // Unity's default per-test timeout is three minutes. Now that a tick does real work these
    // scenarios can take longer than that at the top of their parameter sweep, and a timeout reads
    // as a failing benchmark rather than as one that was not given time to run.
    [Timeout(1800000)]
    [TestFixture]
    public class ScalabilityBenchmarks
    {
        private const string SuiteName = "Scalability";
        private const double TickBudgetMs = 1000.0 / 60.0; // ~16.667ms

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

        // ─────────────────────── Test Cases ───────────────────────

        [UnityTest, Performance]
        public IEnumerator Scale_10000Entities_1Client()
        {
            yield return RunScalabilityBenchmark(
                entityCount: 10000,
                clientCount: 1,
                enableAoi: false,
                aoiClose: 0f,
                aoiFar: 0f,
                testName: "Scale_10000Entities_1Client"
            );
        }

        [UnityTest, Performance]
        public IEnumerator Scale_1000Entities_500Clients()
        {
            yield return RunScalabilityBenchmark(
                entityCount: 1000,
                clientCount: 500,
                enableAoi: false,
                aoiClose: 0f,
                aoiFar: 0f,
                testName: "Scale_1000Entities_500Clients"
            );
        }

        [UnityTest, Performance]
        public IEnumerator Scale_5000Entities_200Clients_AOI()
        {
            yield return RunScalabilityBenchmark(
                entityCount: 5000,
                clientCount: 200,
                enableAoi: true,
                aoiClose: 50f,
                aoiFar: 200f,
                testName: "Scale_5000Entities_200Clients_AOI"
            );
        }

        [UnityTest, Performance]
        public IEnumerator Scale_1000Entities_1000Clients()
        {
            yield return RunScalabilityBenchmark(
                entityCount: 1000,
                clientCount: 1000,
                enableAoi: false,
                aoiClose: 0f,
                aoiFar: 0f,
                testName: "Scale_1000Entities_1000Clients"
            );
        }

        // ─────────────────────── Core Runner ───────────────────────

        private IEnumerator RunScalabilityBenchmark(
            int entityCount, int clientCount, bool enableAoi,
            float aoiClose, float aoiFar, string testName)
        {
            var builder = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(entityCount)
                .WithClientCount(clientCount)
                .WithAoi(enableAoi);

            builder.WithServerConfig(config =>
            {
                config.MaxEntities = entityCount + 100;
                config.MaxConnections = clientCount + 10;
                config.MaxFragmentChunkSize = 1048576; // 1 MB; these scenarios produce large snapshots

                if (enableAoi)
                {
                    config.AoiCloseRange = aoiClose;
                    config.AoiFarRange = aoiFar;
                    config.AoiFarRangeLodRate = 5;
                }
            });

            using (var harness = builder.Build())
            {
                harness.Initialize();

                int measurementTicks = BenchmarkWindow.MeasurementTicks(entityCount, clientCount);

                var collector = new BenchmarkMetricCollector();
                var serverTickSamples = new SampleGroup("ServerTickCpuMs", SampleUnit.Millisecond);
                var broadcastSamples = new SampleGroup("BroadcastCpuMs", SampleUnit.Millisecond);
                var bytesSentSamples = new SampleGroup("BytesSentPerTick", SampleUnit.Byte);
                var budgetSamples = new SampleGroup("TickBudgetUtilizationPct", SampleUnit.Undefined);

                // Warmup — let caches, JIT, and EMA stabilize
                yield return harness.RunWarmup(BenchmarkWindow.WarmupTicks);
                yield return harness.Settle();

                BenchmarkAssertions.AssertHarnessIsReplicating(harness);

                // Measurement
                collector.Begin();
                float unscaledAtStart = Time.unscaledTime;
                var sw = Stopwatch.StartNew();
                long totalBytesSent = 0;
                long totalPeerBytesReceived = 0;

                yield return harness.PumpTicks(measurementTicks, _ =>
                {
                    StatShift.Tick();

                    double serverTickMs = StatShift.GetTimingLast("netshift_server_tick_execution");
                    double broadcastMs = StatShift.GetTimingLast(ServerSnapshotBroadcaster.PhaseTotal);
                    long bytesSent = harness.Server.Stats.BytesSentThisTick;

                    // Both terms, and this is a correction, not a definition change.
                    //
                    // TickBudgetUtilizationPct was serverTickMs alone. But
                    // netshift_server_tick_execution scopes NetShiftPeer.ExecuteTick, and the
                    // snapshot broadcast runs in PostTick - AFTER that scope closes. The two are
                    // disjoint, and PlaybackTick and FixedUpdate both call them back to back, so
                    // "the tick" is their sum.
                    //
                    // The size of the omission: at 1000 entities x 1000 peers this reported 6.83%
                    // of budget while the broadcast it excluded took 342 ms against a 16.67 ms
                    // budget. The metric was leaving out 98% of the tick and would have reported a
                    // server that cannot hold 60 Hz at all as using a fifteenth of its budget.
                    // Asserting on that number would have been the vacuous pass again, one level up.
                    //
                    // ServerTickCpuMs and BroadcastCpuMs stay separate metrics, so the split is
                    // still visible.
                    double budgetPct = ((serverTickMs + broadcastMs) / TickBudgetMs) * 100.0;

                    totalBytesSent += bytesSent;
                    for (int j = 0; j < harness.Peers.Length; j++)
                    {
                        totalPeerBytesReceived += harness.Peers[j].BytesReceivedLastPoll;
                    }

                    // Feed the collector for report generation
                    collector.RecordSample("ServerTickCpuMs", serverTickMs);
                    collector.RecordSample("BroadcastCpuMs", broadcastMs);
                    collector.RecordSample("BytesSentPerTick", bytesSent);
                    collector.RecordSample("TickBudgetUtilizationPct", budgetPct);

                    // Feed Unity Performance Testing for Test Runner reporting
                    Measure.Custom(serverTickSamples, serverTickMs);
                    Measure.Custom(broadcastSamples, broadcastMs);
                    Measure.Custom(bytesSentSamples, bytesSent);
                    Measure.Custom(budgetSamples, budgetPct);
                });

                sw.Stop();

                var metrics = collector.GetSummaries();

                // Report
                var config = new Dictionary<string, object>
                {
                    { "entities", entityCount },
                    { "clients", clientCount },
                    { "aoiEnabled", enableAoi },
                    { "aoiCloseRange", aoiClose },
                    { "aoiFarRange", aoiFar },
                    { "tickBudgetMs", TickBudgetMs },
                    { "warmupTicks", BenchmarkWindow.WarmupTicks },
                    { "measurementTicks", measurementTicks }
                };

                // ── Record, THEN assert ──
                //
                // Every assertion below throws, and this call used to sit under all of them, so a
                // regressing scenario wrote no numbers at all - see BenchmarkReportWriter.AddResult
                // for what that cost. It matters most here: these are the scenarios that take
                // minutes each and hold the most memory, so they are the most expensive numbers in
                // the suite to have to measure twice.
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
                BenchmarkAssertions.AssertTickBudgetIsMeasurable(
                    testName, metrics["TickBudgetUtilizationPct"].Median);
                BenchmarkAssertions.AssertWithinBaseline(SuiteName, testName, metrics);
            }
        }
    }
}
