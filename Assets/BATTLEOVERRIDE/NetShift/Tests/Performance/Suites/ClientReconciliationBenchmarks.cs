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
    /// Benchmarks for client-side reconciliation and prediction overhead.
    /// These test the server's ability to handle multiple entities with
    /// prediction state replication at scale.
    ///
    /// <c>[UnityTest]</c> for the reason given on <see cref="SnapshotBroadcastBenchmarks"/>.
    /// </summary>
    // Unity's default per-test timeout is three minutes. Now that a tick does real work these
    // scenarios can take longer than that at the top of their parameter sweep, and a timeout reads
    // as a failing benchmark rather than as one that was not given time to run.
    [Timeout(1800000)]
    [TestFixture]
    public class ClientReconciliationBenchmarks
    {
        private const string SuiteName = "ClientReconciliation";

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
        public IEnumerator Reconciliation_1000Entities_10Clients()
        {
            yield return RunBenchmark(1000, 10, false, "Reconciliation_1000Entities_10Clients");
        }

        [UnityTest, Performance]
        public IEnumerator Reconciliation_1000Entities_50Clients()
        {
            yield return RunBenchmark(1000, 50, false, "Reconciliation_1000Entities_50Clients");
        }

        [UnityTest, Performance]
        public IEnumerator Reconciliation_1000Entities_50Clients_AOI()
        {
            yield return RunBenchmark(1000, 50, true, "Reconciliation_1000Entities_50Clients_AOI");
        }

        [UnityTest, Performance]
        public IEnumerator Reconciliation_5000Entities_100Clients_AOI()
        {
            yield return RunBenchmark(5000, 100, true, "Reconciliation_5000Entities_100Clients_AOI");
        }

        private IEnumerator RunBenchmark(int entityCount, int clientCount, bool enableAoi, string testName)
        {
            var builder = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(entityCount)
                .WithClientCount(clientCount)
                .WithAoi(enableAoi);

            builder.WithServerConfig(config =>
            {
                config.MaxEntities = entityCount + 100;
                config.MaxConnections = clientCount + 10;
                if (enableAoi)
                {
                    config.AoiCloseRange = 50f;
                    config.AoiFarRange = 150f;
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

                // Warmup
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

                    totalBytesSent += bytesSent;
                    for (int j = 0; j < harness.Peers.Length; j++)
                    {
                        totalPeerBytesReceived += harness.Peers[j].BytesReceivedLastPoll;
                    }

                    collector.RecordSample("ServerTickCpuMs", serverTickMs);
                    collector.RecordSample("BroadcastCpuMs", broadcastMs);
                    collector.RecordSample("BytesSentPerTick", bytesSent);

                    Measure.Custom(serverTickSamples, serverTickMs);
                    Measure.Custom(broadcastSamples, broadcastMs);
                    Measure.Custom(bytesSentSamples, bytesSent);
                });

                sw.Stop();

                var metrics = collector.GetSummaries();

                // Egress and per-peer-per-entity are different questions - see the same split in
                // SnapshotBroadcastBenchmarks. The per-entity figure must carry the peer term or it
                // simply scales with client count.
                double serverEgressBytesPerTick = (double)totalBytesSent / measurementTicks;
                double perPeerPerEntityBytesPerTick = serverEgressBytesPerTick / entityCount / clientCount;
                var derived = new Dictionary<string, double>
                {
                    { "PerPeerPerEntityBytesPerTick", perPeerPerEntityBytesPerTick },
                    { "ServerEgressBytesPerTick", serverEgressBytesPerTick }
                };

                var config = new Dictionary<string, object>
                {
                    { "entities", entityCount },
                    { "clients", clientCount },
                    { "aoiEnabled", enableAoi },
                    { "perPeerPerEntityBytesPerTick", perPeerPerEntityBytesPerTick },
                    { "serverEgressBytesPerTick", serverEgressBytesPerTick },
                    { "warmupTicks", BenchmarkWindow.WarmupTicks },
                    { "measurementTicks", measurementTicks }
                };

                // ── Record, THEN assert ──
                //
                // Every assertion below throws, and this call used to sit under all of them, so a
                // regressing scenario wrote no numbers at all - see BenchmarkReportWriter.AddResult
                // for what that cost. The measurements are facts about the run and do not depend on
                // whether they pass.
                _reportWriter.AddResult(new BenchmarkReportWriter.BenchmarkResult
                {
                    TestName = testName,
                    Config = config,
                    DurationTicks = measurementTicks,
                    WallTimeMs = sw.Elapsed.TotalMilliseconds,
                    Metrics = metrics,
                    DerivedMetrics = derived
                }, harness.Server != null ? harness.Server.NativeContext : 0UL);

                BenchmarkAssertions.AssertScenarioIsNotVacuous(
                    testName, totalBytesSent, totalPeerBytesReceived, measurementTicks, metrics, unscaledAtStart);
                BenchmarkAssertions.AssertPlausibleBandwidth(testName, perPeerPerEntityBytesPerTick);

                // Every peer here replicates the same entity set, so the total the server sends has
                // to scale with peer count. If it does not, one peer is receiving everything and the
                // rest are receiving nothing - which reads as a cheap, well-scaling server.
                Assert.Greater(totalPeerBytesReceived, totalBytesSent / 2,
                    $"{testName}: the server accounted for {totalBytesSent} bytes but the peers only " +
                    $"received {totalPeerBytesReceived} across {clientCount} clients.");

                BenchmarkAssertions.AssertWithinBaseline(SuiteName, testName, metrics);
                BenchmarkAssertions.AssertDerivedWithinBaseline(SuiteName, testName, derived);
            }
        }
    }
}
