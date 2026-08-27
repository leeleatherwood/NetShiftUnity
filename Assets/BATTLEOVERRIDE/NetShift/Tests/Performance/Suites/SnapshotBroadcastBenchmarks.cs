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
    /// Benchmarks for the server snapshot broadcast pipeline — the hottest path in NetShift.
    /// Measures how broadcast throughput scales with entity count, client count and AOI filtering.
    ///
    /// <b>These are <c>[UnityTest]</c>, not <c>[Test]</c>, and that is not cosmetic.</b> Ticks are
    /// driven one per frame because <c>Time.unscaledTime</c> only advances between frames, and the
    /// server reads it for ping cadence and the per-second stat rollover. Run synchronously — as
    /// this suite used to — 3,600 ticks elapse inside one frame, so the clock is frozen: pings fire
    /// once for the whole run and per-second stats never roll over. See
    /// <c>NetShiftBenchmarkHarness.PumpTicks</c>.
    ///
    /// The two "Encrypted" scenarios that used to sit here are gone. <c>WithEncryption(true)</c> was
    /// assigned and never read, so they were byte-identical reruns published under
    /// <c>"encryption": true</c> — and there is nothing to wire them to: the library has no
    /// encryption path at all, in either the managed side or the Rust core (see the note on
    /// <c>NetShiftBenchmarkHarness</c>). Two scenarios claiming a property that does not exist are
    /// worse than none.
    /// </summary>
    // Unity's default per-test timeout is three minutes. Now that a tick does real work these
    // scenarios can take longer than that at the top of their parameter sweep, and a timeout reads
    // as a failing benchmark rather than as one that was not given time to run.
    [Timeout(1800000)]
    [TestFixture]
    public class SnapshotBroadcastBenchmarks
    {
        private const string SuiteName = "SnapshotBroadcast";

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

        // ─────────────────────── Test Methods ───────────────────────

        [UnityTest, Performance]
        public IEnumerator Broadcast_100Entities_1Client()
        {
            var harness = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(100)
                .WithClientCount(1)
                .WithServerConfig(config =>
                {
                    config.MaxEntities = 200;
                    config.MaxConnections = 11;
                })
                .Build();

            yield return RunBenchmark(harness, "Broadcast_100Entities_1Client", new Dictionary<string, object>
            {
                { "entities", 100 },
                { "clients", 1 },
                { "aoi", false }
            });
        }

        [UnityTest, Performance]
        public IEnumerator Broadcast_100Entities_1Client_AOI_QuadTree()
        {
            var harness = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(100)
                .WithClientCount(1)
                .WithAoi(true)
                .WithServerConfig(config =>
                {
                    config.DimensionMode = AoiDimensionMode.QuadTree3D;
                    config.AoiCloseRange = 30f;
                    config.AoiFarRange = 100f;
                    config.MaxEntities = 200;
                    config.MaxConnections = 11;
                })
                .Build();

            yield return RunBenchmark(harness, "Broadcast_100Entities_1Client_AOI_QuadTree", new Dictionary<string, object>
            {
                { "entities", 100 },
                { "clients", 1 },
                { "aoi", true },
                { "aoiCloseRange", 30f },
                { "aoiFarRange", 100f }
            });
        }

        [UnityTest, Performance]
        public IEnumerator Broadcast_1000Entities_1Client()
        {
            var harness = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(1000)
                .WithClientCount(1)
                .WithServerConfig(config =>
                {
                    config.MaxEntities = 1100;
                    config.MaxConnections = 11;
                })
                .Build();

            yield return RunBenchmark(harness, "Broadcast_1000Entities_1Client", new Dictionary<string, object>
            {
                { "entities", 1000 },
                { "clients", 1 },
                { "aoi", false }
            });
        }

        [UnityTest, Performance]
        public IEnumerator Broadcast_1000Entities_1Client_AOI_QuadTree()
        {
            var harness = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(1000)
                .WithClientCount(1)
                .WithAoi(true)
                .WithServerConfig(config =>
                {
                    config.DimensionMode = AoiDimensionMode.QuadTree3D;
                    config.AoiCloseRange = 30f;
                    config.AoiFarRange = 100f;
                    config.MaxEntities = 1100;
                    config.MaxConnections = 11;
                })
                .Build();

            yield return RunBenchmark(harness, "Broadcast_1000Entities_1Client_AOI_QuadTree", new Dictionary<string, object>
            {
                { "entities", 1000 },
                { "clients", 1 },
                { "aoi", true },
                { "aoiCloseRange", 30f },
                { "aoiFarRange", 100f }
            });
        }

        [UnityTest, Performance]
        public IEnumerator Broadcast_5000Entities_1Client()
        {
            var harness = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(5000)
                .WithClientCount(1)
                .WithServerConfig(config =>
                {
                    config.MaxFragmentChunkSize = 1048576; // 1 MB buffer for high entity counts
                    config.MaxEntities = 5100;
                    config.MaxConnections = 11;
                })
                .Build();

            yield return RunBenchmark(harness, "Broadcast_5000Entities_1Client", new Dictionary<string, object>
            {
                { "entities", 5000 },
                { "clients", 1 },
                { "aoi", false }
            });
        }

        [UnityTest, Performance]
        public IEnumerator Broadcast_1000Entities_10Clients()
        {
            var harness = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(1000)
                .WithClientCount(10)
                .WithServerConfig(config =>
                {
                    config.MaxEntities = 1100;
                    config.MaxConnections = 20;
                })
                .Build();

            yield return RunBenchmark(harness, "Broadcast_1000Entities_10Clients", new Dictionary<string, object>
            {
                { "entities", 1000 },
                { "clients", 10 },
                { "aoi", false }
            });
        }

        [UnityTest, Performance]
        public IEnumerator Broadcast_1000Entities_10Clients_AOI_QuadTree()
        {
            var harness = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(1000)
                .WithClientCount(10)
                .WithAoi(true)
                .WithServerConfig(config =>
                {
                    config.DimensionMode = AoiDimensionMode.QuadTree3D;
                    config.AoiCloseRange = 30f;
                    config.AoiFarRange = 100f;
                    config.MaxEntities = 1100;
                    config.MaxConnections = 20;
                })
                .Build();

            yield return RunBenchmark(harness, "Broadcast_1000Entities_10Clients_AOI_QuadTree", new Dictionary<string, object>
            {
                { "entities", 1000 },
                { "clients", 10 },
                { "aoi", true },
                { "aoiCloseRange", 30f },
                { "aoiFarRange", 100f }
            });
        }

        [UnityTest, Performance]
        public IEnumerator Broadcast_1000Entities_100Clients()
        {
            var harness = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(1000)
                .WithClientCount(100)
                .WithServerConfig(config =>
                {
                    config.MaxEntities = 1100;
                    config.MaxConnections = 110;
                })
                .Build();

            yield return RunBenchmark(harness, "Broadcast_1000Entities_100Clients", new Dictionary<string, object>
            {
                { "entities", 1000 },
                { "clients", 100 },
                { "aoi", false }
            });
        }

        [UnityTest, Performance]
        public IEnumerator Broadcast_1000Entities_100Clients_AOI_QuadTree()
        {
            var harness = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(1000)
                .WithClientCount(100)
                .WithAoi(true)
                .WithServerConfig(config =>
                {
                    config.DimensionMode = AoiDimensionMode.QuadTree3D;
                    config.AoiCloseRange = 30f;
                    config.AoiFarRange = 100f;
                    config.MaxEntities = 1100;
                    config.MaxConnections = 110;
                })
                .Build();

            yield return RunBenchmark(harness, "Broadcast_1000Entities_100Clients_AOI_QuadTree", new Dictionary<string, object>
            {
                { "entities", 1000 },
                { "clients", 100 },
                { "aoi", true },
                { "aoiCloseRange", 30f },
                { "aoiFarRange", 100f }
            });
        }

        [UnityTest, Performance]
        public IEnumerator Broadcast_5000Entities_1Client_AOI_QuadTree()
        {
            var harness = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(5000)
                .WithClientCount(1)
                .WithAoi(true)
                .WithServerConfig(config =>
                {
                    config.DimensionMode = AoiDimensionMode.QuadTree3D;
                    config.MaxFragmentChunkSize = 1048576; // 1 MB buffer for high entity counts
                    config.AoiCloseRange = 30f;
                    config.AoiFarRange = 100f;
                    config.MaxEntities = 5100;
                    config.MaxConnections = 10;
                })
                .Build();

            yield return RunBenchmark(harness, "Broadcast_5000Entities_1Client_AOI_QuadTree", new Dictionary<string, object>
            {
                { "entities", 5000 },
                { "clients", 1 },
                { "aoi", true },
                { "aoiCloseRange", 30f },
                { "aoiFarRange", 100f }
            });
        }

        [UnityTest, Performance]
        public IEnumerator Broadcast_5000Entities_100Clients_AOI_QuadTree()
        {
            var harness = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(5000)
                .WithClientCount(100)
                .WithAoi(true)
                .WithServerConfig(config =>
                {
                    config.DimensionMode = AoiDimensionMode.QuadTree3D;
                    config.MaxFragmentChunkSize = 1048576; // 1 MB buffer for high entity counts
                    config.AoiCloseRange = 30f;
                    config.AoiFarRange = 100f;
                    config.MaxEntities = 5100;
                    config.MaxConnections = 110;
                })
                .Build();

            yield return RunBenchmark(harness, "Broadcast_5000Entities_100Clients_AOI_QuadTree", new Dictionary<string, object>
            {
                { "entities", 5000 },
                { "clients", 100 },
                { "aoi", true },
                { "aoiCloseRange", 30f },
                { "aoiFarRange", 100f }
            });
        }

        // ─────────────────────── Octree 3D Benchmarks ───────────────────────

        [UnityTest, Performance]
        public IEnumerator Broadcast_1000Entities_10Clients_AOI_Octree()
        {
            var harness = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(1000)
                .WithClientCount(10)
                .WithAoi(true)
                .WithServerConfig(config =>
                {
                    config.DimensionMode = AoiDimensionMode.Octree3D;
                    config.AoiCloseRange = 30f;
                    config.AoiFarRange = 100f;
                    config.MaxEntities = 1100;
                    config.MaxConnections = 20;
                })
                .Build();

            yield return RunBenchmark(harness, "Broadcast_1000Entities_10Clients_AOI_Octree", new Dictionary<string, object>
            {
                { "entities", 1000 },
                { "clients", 10 },
                { "aoi", true },
                { "aoiCloseRange", 30f },
                { "aoiFarRange", 100f },
                { "octree", true }
            });
        }

        [UnityTest, Performance]
        public IEnumerator Broadcast_5000Entities_1Client_AOI_Octree()
        {
            var harness = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(5000)
                .WithClientCount(1)
                .WithAoi(true)
                .WithServerConfig(config =>
                {
                    config.MaxFragmentChunkSize = 1048576; // 1 MB buffer for high entity counts
                    config.DimensionMode = AoiDimensionMode.Octree3D;
                    config.AoiCloseRange = 30f;
                    config.AoiFarRange = 100f;
                    config.MaxEntities = 5100;
                    config.MaxConnections = 10;
                })
                .Build();

            yield return RunBenchmark(harness, "Broadcast_5000Entities_1Client_AOI_Octree", new Dictionary<string, object>
            {
                { "entities", 5000 },
                { "clients", 1 },
                { "aoi", true },
                { "aoiCloseRange", 30f },
                { "aoiFarRange", 100f },
                { "octree", true }
            });
        }

        // ─────────────────────── Shared Runner ───────────────────────

        /// <summary>
        /// Runs a complete benchmark scenario: initialize, warmup, prove the harness is actually
        /// replicating, measure, feed Unity Performance Testing, record, assert.
        ///
        /// Record before assert, in that order and deliberately — see
        /// <see cref="BenchmarkReportWriter.AddResult"/>.
        /// </summary>
        private IEnumerator RunBenchmark(
            NetShiftBenchmarkHarness harness,
            string testName,
            Dictionary<string, object> config)
        {
            using (harness)
            {
                harness.Initialize();

                int measurementTicks = BenchmarkWindow.MeasurementTicks(harness.EntityCount, harness.ClientCount);

                // Unity Performance Testing sample groups
                var serverTickSamples = new SampleGroup("ServerTickCpuMs", SampleUnit.Millisecond);
                var broadcastSamples = new SampleGroup("BroadcastCpuMs", SampleUnit.Millisecond);
                var sBytesSentSamples = new SampleGroup("ServerBytesSent", SampleUnit.Byte);
                var sBytesRecvSamples = new SampleGroup("ServerBytesReceived", SampleUnit.Byte);
                var cBytesSentSamples = new SampleGroup("ClientBytesSent", SampleUnit.Byte);
                var cBytesRecvSamples = new SampleGroup("ClientBytesReceived", SampleUnit.Byte);

                var collector = new BenchmarkMetricCollector();

                // ── Warmup ──
                yield return harness.RunWarmup(BenchmarkWindow.WarmupTicks);
                yield return harness.Settle();

                // Nothing below this line means anything if the harness is not replicating, and
                // every one of these was false at some point. Assert before measuring, so a broken
                // fixture fails as a fixture rather than as a suspiciously small number.
                BenchmarkAssertions.AssertHarnessIsReplicating(harness);

                // Flush StatShift queue from warmup ticks
                StatShift.Tick();

                // ── Measurement ──
                collector.Begin();
                float unscaledAtStart = Time.unscaledTime;
                var sw = Stopwatch.StartNew();
                long totalBytesSent = 0;
                long totalPeerBytesReceived = 0;

                yield return harness.PumpTicks(measurementTicks, _ =>
                {
                    StatShift.Tick();

                    // Sample StatShift timing metrics (last raw value, not EMA)
                    double serverTickMs = StatShift.GetTimingLast("netshift_server_tick_execution");
                    // The same constant AoiQueryBenchmarks reads. Both suites used to name this
                    // label by literal, which is how it ended up published as "BroadcastCpuMs" here
                    // and "AoiQueryCpuMs" there - one measurement, two names, one of them untrue.
                    double broadcastMs = StatShift.GetTimingLast(ServerSnapshotBroadcaster.PhaseTotal);

                    long sBytesSent = harness.Server.Stats.BytesSentThisTick;
                    long sBytesRecv = harness.Server.Stats.BytesReceivedThisTick;

                    long cBytesSent = 0;
                    long cBytesRecv = 0;
                    for (int j = 0; j < harness.Peers.Length; j++)
                    {
                        var peer = harness.Peers[j];
                        if (peer == null) continue;
                        cBytesRecv += peer.BytesReceivedLastPoll;
                        cBytesSent += peer.BytesSentLastPoll;
                    }

                    totalBytesSent += sBytesSent;
                    totalPeerBytesReceived += cBytesRecv;

                    // Record into collector for statistical summaries
                    collector.RecordSample("ServerTickCpuMs", serverTickMs);
                    collector.RecordSample("BroadcastCpuMs", broadcastMs);
                    collector.RecordSample("ServerBytesSent", sBytesSent);
                    collector.RecordSample("ServerBytesReceived", sBytesRecv);
                    collector.RecordSample("ClientBytesSent", cBytesSent);
                    collector.RecordSample("ClientBytesReceived", cBytesRecv);

                    // Feed raw samples into Unity Performance Testing runner
                    Measure.Custom(serverTickSamples, serverTickMs);
                    Measure.Custom(broadcastSamples, broadcastMs);
                    Measure.Custom(sBytesSentSamples, sBytesSent);
                    Measure.Custom(sBytesRecvSamples, sBytesRecv);
                    Measure.Custom(cBytesSentSamples, cBytesSent);
                    Measure.Custom(cBytesRecvSamples, cBytesRecv);
                });

                sw.Stop();

                // ── Derived metrics ──
                //
                // Two different questions, and conflating them is what made five scenarios fail:
                //
                //   ServerEgressBytesPerTick  - everything the server puts on the wire in a tick,
                //                               summed over all peers. This is the number that says
                //                               whether a 100-player server saturates a NIC.
                //   PerPeerPerEntityBytesPerTick - what ONE entity costs ONE peer for one tick.
                //                               This is the number a 256-byte ceiling bounds, and
                //                               it must carry the peer term or it scales with client
                //                               count and means nothing.
                int entityCount = harness.EntityCount;
                int clientCount = harness.ClientCount;
                double serverEgressBytesPerTick = (double)totalBytesSent / measurementTicks;
                double perPeerPerEntityBytesPerTick = serverEgressBytesPerTick / entityCount / clientCount;

                // Feed per-entity bandwidth as a single aggregate sample
                var perEntityBwSamples = new SampleGroup("PerPeerPerEntityBytesPerTick", SampleUnit.Byte);
                Measure.Custom(perEntityBwSamples, perPeerPerEntityBytesPerTick);

                var egressSamples = new SampleGroup("ServerEgressBytesPerTick", SampleUnit.Byte);
                Measure.Custom(egressSamples, serverEgressBytesPerTick);

                var metrics = collector.GetSummaries();
                var derived = new Dictionary<string, double>
                {
                    { "PerPeerPerEntityBytesPerTick", perPeerPerEntityBytesPerTick },
                    { "ServerEgressBytesPerTick", serverEgressBytesPerTick }
                };

                // ── Report ──
                //
                // Recorded BEFORE the assertions below, all of which throw. This call used to sit
                // under all of them, so a regressing scenario wrote no numbers at all - see
                // BenchmarkReportWriter.AddResult for what that cost. The measurements are facts
                // about the run and do not depend on whether they pass.
                config["warmupTicks"] = BenchmarkWindow.WarmupTicks;
                config["measurementTicks"] = measurementTicks;
                config["wallTimeMs"] = sw.Elapsed.TotalMilliseconds;
                config["perPeerPerEntityBytesPerTick"] = perPeerPerEntityBytesPerTick;
                config["serverEgressBytesPerTick"] = serverEgressBytesPerTick;

                _reportWriter.AddResult(new BenchmarkReportWriter.BenchmarkResult
                {
                    TestName = testName,
                    Config = config,
                    DurationTicks = measurementTicks,
                    WallTimeMs = sw.Elapsed.TotalMilliseconds,
                    Metrics = metrics,
                    DerivedMetrics = derived
                }, harness.Server != null ? harness.Server.NativeContext : 0UL);

                // ── Assertions ──
                BenchmarkAssertions.AssertScenarioIsNotVacuous(
                    testName, totalBytesSent, totalPeerBytesReceived, measurementTicks, metrics, unscaledAtStart);
                BenchmarkAssertions.AssertPlausibleBandwidth(testName, perPeerPerEntityBytesPerTick);

                // What the server counted as sent has to arrive. The two are measured at opposite
                // ends of the FFI boundary - the server's figure comes from the native
                // broadcaster's own QueryStats, the peers' from bytes actually handed to them by
                // MemoryTransport - so a large gap means packets are being produced and dropped
                // somewhere in DrainNativeSends. Loose bound because the two are sampled a tick
                // apart and the managed side adds handshake and ping traffic of its own.
                Assert.Greater(totalPeerBytesReceived, totalBytesSent / 2,
                    $"{testName}: the server accounted for {totalBytesSent} bytes but the peers only " +
                    $"received {totalPeerBytesReceived}. Snapshots are being built and then lost " +
                    "between the native broadcaster and the managed transport.");

                BenchmarkAssertions.AssertWithinBaseline(SuiteName, testName, metrics);
                BenchmarkAssertions.AssertDerivedWithinBaseline(SuiteName, testName, derived);
            }
        }
    }
}
