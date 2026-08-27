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
    /// Benchmarks for Area-of-Interest (AOI) spatial query performance.
    /// Measures how AOI query cost scales with entity count, observer count,
    /// and AOI range parameters.
    ///
    /// <c>[UnityTest]</c> for the reason given on <see cref="SnapshotBroadcastBenchmarks"/>: ticks
    /// run one per frame so the server's wall clock actually advances.
    ///
    /// <b><c>AoiQueryCpuMs</c> did not measure an AOI query.</b> It read
    /// <c>netshift_server_snapshot_broadcast</c> — the single label wrapping the whole of
    /// <c>ServerSnapshotBroadcaster.Broadcast</c> — which is the same label
    /// <see cref="SnapshotBroadcastBenchmarks"/> publishes, correctly, as <c>BroadcastCpuMs</c>. So
    /// one number appeared in two suites under two names, one of which was false: at 5000x100 it
    /// read 26.8 ms while <c>NetShiftCore/examples/aoi_bench.rs</c> measures the native query at
    /// 2.81 ms in the same configuration. Every scenario here now publishes the full phase
    /// breakdown from <see cref="ServerSnapshotBroadcaster"/>'s phase labels, and
    /// <c>AoiQueryCpuMs</c> reads <see cref="ServerSnapshotBroadcaster.PhaseAoiQuery"/> — the
    /// <c>ComputeAoi</c> FFI call and nothing else.
    ///
    /// <c>GatherPositionsCpuMs</c>, <c>GatherStateCpuMs</c> and <c>MarshalEntitiesCpuMs</c> were
    /// three separate metrics until the broadcaster's three managed entity passes became one; they
    /// are now the single <c>GatherCpuMs</c>. The stale baseline entries for the old three names
    /// are compared against nothing (both this suite's <c>AssertWithinBaseline</c> and
    /// <c>perf_ratchet.sh</c> only ever look up keys that were actually measured) and go on the
    /// next <c>perf_ratchet.sh --update</c>.
    ///
    /// <b><c>BytesSentPerTick</c> is not published by a scenario that runs under a byte budget.</b>
    /// The ratchet reads every metric as lower-is-better and under a cap the total moves the other
    /// way — see the note at its recording site in <c>RunBenchmark</c>. Budgeted scenarios publish
    /// the capped total in <c>config</c> and ratchet <c>EgressBytesPerDeltaRecord</c> instead.
    ///
    /// The one phase not sampled here is <see cref="ServerSnapshotBroadcaster.PhaseAoiFilter"/>:
    /// the harness installs no <c>IAoiLogicFilter</c>, so the broadcaster records no sample for it
    /// and reading it would publish a hard zero for a phase that did not run — exactly the shape
    /// <c>AssertScenarioIsNotVacuous</c> exists to catch. A scenario that wants that number has to
    /// install a filter first.
    /// </summary>
    // Unity's default per-test timeout is three minutes. Now that a tick does real work these
    // scenarios can take longer than that at the top of their parameter sweep, and a timeout reads
    // as a failing benchmark rather than as one that was not given time to run.
    [Timeout(1800000)]
    [TestFixture]
    public class AoiQueryBenchmarks
    {
        private const string SuiteName = "AoiQuery";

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
        public IEnumerator Aoi_1000Entities_1Client()
        {
            yield return RunBenchmark(
                entityCount: 1000,
                clientCount: 1,
                aoiCloseRange: 50f,
                aoiFarRange: 150f,
                testName: "Aoi_1000Entities_1Client"
            );
        }

        [UnityTest, Performance]
        public IEnumerator Aoi_5000Entities_1Client()
        {
            yield return RunBenchmark(
                entityCount: 5000,
                clientCount: 1,
                aoiCloseRange: 50f,
                aoiFarRange: 150f,
                testName: "Aoi_5000Entities_1Client"
            );
        }

        [UnityTest, Performance]
        public IEnumerator Aoi_1000Entities_10Clients()
        {
            yield return RunBenchmark(
                entityCount: 1000,
                clientCount: 10,
                aoiCloseRange: 50f,
                aoiFarRange: 150f,
                testName: "Aoi_1000Entities_10Clients"
            );
        }

        [UnityTest, Performance]
        public IEnumerator Aoi_5000Entities_100Clients()
        {
            yield return RunBenchmark(
                entityCount: 5000,
                clientCount: 100,
                aoiCloseRange: 50f,
                aoiFarRange: 150f,
                testName: "Aoi_5000Entities_100Clients"
            );
        }

        [UnityTest, Performance]
        public IEnumerator Aoi_5000Entities_100Clients_SmallRange()
        {
            yield return RunBenchmark(
                entityCount: 5000,
                clientCount: 100,
                aoiCloseRange: 10f,
                aoiFarRange: 30f,
                testName: "Aoi_5000Entities_100Clients_SmallRange"
            );
        }

        /// <summary>
        /// The product's actual target scale: 200 entities, 100 concurrent clients, 60 Hz. Every
        /// other scenario in this suite is a scaling probe; this one is the shipping configuration,
        /// and it is where the bandwidth policy layer's byte numbers are read from.
        ///
        /// <para>The ranges are the same 50/150 the other scenarios use against the harness's
        /// 250-unit world, so a peer sees a genuine subset and the AOI is doing work.</para>
        /// </summary>
        [UnityTest, Performance]
        public IEnumerator Aoi_200Entities_100Clients()
        {
            yield return RunBenchmark(
                entityCount: 200,
                clientCount: 100,
                aoiCloseRange: 50f,
                aoiFarRange: 150f,
                testName: "Aoi_200Entities_100Clients"
            );
        }

        /// <summary>
        /// The same 200x100 configuration under a per-connection byte budget tight enough to bind.
        ///
        /// <para>Three things are being measured. The BUDGET-BOUND COUNTER says the cap is actually
        /// binding, without which every byte assertion here would pass just as well on a server that
        /// was never near it — it counts peer-ticks that hit the bound, not pairs held back, so read
        /// it against <c>measurementTicks × clients</c>. The CAP ASSERTION says the budget is
        /// honoured. And <c>EgressBytesPerDeltaRecord</c> is the cost signal — what a delivered
        /// entity update costs — because under a cap the byte TOTAL is not one; see the long note at
        /// its recording site in <see cref="RunBenchmark"/>. The property the deferrals have to
        /// satisfy - that nothing starves - is asserted against the real packer in
        /// <c>NetShiftCore/src/core/policy_tests.rs</c>, where the per-(peer, entity) send history is
        /// readable and 400 ticks cost a millisecond instead of a minute.</para>
        ///
        /// <para>6,000 bytes/s per peer at 60 Hz is 100 bytes a tick: the 24-byte snapshot header
        /// plus five or six records, against an unbudgeted ~330. Deliberately tight - a realistic
        /// cap would not bind on 200 entities at these ranges, and a cap that does not bind measures
        /// nothing - but not so tight that the first-record exemption (a budget smaller than one
        /// record still delivers one record, or the peer would never hear anything again) is the
        /// only thing deciding the answer.</para>
        /// </summary>
        [UnityTest, Performance]
        public IEnumerator Aoi_200Entities_100Clients_ByteBudget()
        {
            yield return RunBenchmark(
                entityCount: 200,
                clientCount: 100,
                aoiCloseRange: 50f,
                aoiFarRange: 150f,
                testName: "Aoi_200Entities_100Clients_ByteBudget",
                extraConfig: config => config.MaxSnapshotBytesPerSecondPerPeer = 6000
            );
        }

        private IEnumerator RunBenchmark(
            int entityCount,
            int clientCount,
            float aoiCloseRange,
            float aoiFarRange,
            string testName,
            System.Action<NetShiftServerConfig> extraConfig = null)
        {
            var builder = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(entityCount)
                .WithClientCount(clientCount)
                .WithAoi(true)
                .WithServerConfig(config =>
                {
                    config.AoiCloseRange = aoiCloseRange;
                    config.AoiFarRange = aoiFarRange;
                    config.AoiFarRangeLodRate = 5;
                    config.MaxEntities = entityCount + 100;
                    config.MaxConnections = clientCount + 10;
                    extraConfig?.Invoke(config);
                });

            using (var harness = builder.Build())
            {
                harness.Initialize();

                // Read off the config the harness actually built, NOT off a parameter the caller
                // has to remember to pass. Which metrics are honest here depends on whether a cap
                // is in force, and a scenario that sets one through extraConfig while a separate
                // `requireDeferrals: true` flag says so is two statements of one fact that can
                // disagree - the flag is gone for that reason. Add a budget to any scenario in this
                // file and it gets the budgeted treatment automatically.
                int byteBudgetPerSecond = harness.Server.ServerConfig.MaxSnapshotBytesPerSecondPerPeer;
                bool budgeted = byteBudgetPerSecond > 0;

                int measurementTicks = BenchmarkWindow.MeasurementTicks(entityCount, clientCount);

                var collector = new BenchmarkMetricCollector();
                var aoiQuerySamples = new SampleGroup("AoiQueryCpuMs", SampleUnit.Millisecond);
                var broadcastSamples = new SampleGroup("BroadcastCpuMs", SampleUnit.Millisecond);
                var serverTickSamples = new SampleGroup("ServerTickCpuMs", SampleUnit.Millisecond);
                var bytesSentSamples = new SampleGroup(
                    budgeted ? "CappedBytesSentPerTick" : "BytesSentPerTick", SampleUnit.Byte);

                // The phase breakdown of Broadcast(). Named in the order they execute, so a report
                // reads top to bottom as the method does.
                var phaseGroups = new (string Metric, string Label)[]
                {
                    ("GatherCpuMs",           ServerSnapshotBroadcaster.PhaseGather),
                    ("GatherPeerListsCpuMs",  ServerSnapshotBroadcaster.PhasePeerLists),
                    ("MarshalPeersCpuMs",     ServerSnapshotBroadcaster.PhaseMarshalPeers),
                    ("PackCpuMs",             ServerSnapshotBroadcaster.PhasePack),
                    ("VisibilityDiffCpuMs",   ServerSnapshotBroadcaster.PhaseVisibilityDiff),
                };
                var phaseSampleGroups = new SampleGroup[phaseGroups.Length];
                for (int p = 0; p < phaseGroups.Length; p++)
                {
                    phaseSampleGroups[p] = new SampleGroup(phaseGroups[p].Metric, SampleUnit.Millisecond);
                }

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
                NetShiftCoreNative.QueryPolicyCounters(
                    harness.Server.NativeContext,
                    out ulong dormantBefore, out ulong elidedBefore, out ulong budgetBoundBefore);
                // The denominator of the budgeted scenario's cost metric: entity records the packer
                // actually committed to a packet. Cumulative since process start, so the window is
                // the difference across the pump - the same shape as the policy counters above.
                NetShiftCoreNative.QueryDeltaRecordMix(
                    harness.Server.NativeContext,
                    out ulong deltasAgainstAckBefore, out ulong deltasWithAgeBefore);

                yield return harness.PumpTicks(measurementTicks, _ =>
                {
                    StatShift.Tick();

                    double aoiQueryMs = StatShift.GetTimingLast(ServerSnapshotBroadcaster.PhaseAoiQuery);
                    double broadcastMs = StatShift.GetTimingLast(ServerSnapshotBroadcaster.PhaseTotal);
                    double serverTickMs = StatShift.GetTimingLast("netshift_server_tick_execution");
                    long bytesSent = harness.Server.Stats.BytesSentThisTick;

                    totalBytesSent += bytesSent;
                    for (int j = 0; j < harness.Peers.Length; j++)
                    {
                        totalPeerBytesReceived += harness.Peers[j].BytesReceivedLastPoll;
                    }

                    collector.RecordSample("AoiQueryCpuMs", aoiQueryMs);
                    collector.RecordSample("BroadcastCpuMs", broadcastMs);
                    collector.RecordSample("ServerTickCpuMs", serverTickMs);

                    // ── Total bytes is a COST signal only when nothing is capping it ──
                    //
                    // Everything in `collector` is written to ci/perf/ and compared by
                    // perf_ratchet.sh, which treats every key it holds as lower-is-better. Under
                    // MaxSnapshotBytesPerSecondPerPeer that direction is backwards. The packer
                    // fills each peer's packet to the cap and DEFERS the rest, so the total is
                    // pinned near budget x peers by construction: the budget decides it, not the
                    // encoding. What moves it is how records tile into the budget, and a smaller
                    // record tiles better - value-delta cut the record size and the total ROSE
                    // 10,029.90 -> 10,516.34 (+4.8%) on the same change that cut this scenario's
                    // UNCAPPED twin, Aoi_200Entities_100Clients, by 26% (44,731 -> 33,064). More
                    // entity updates now fit in the same budget. The number rising IS the win.
                    //
                    // So a budgeted scenario keeps the total out of the ratchet - it goes to
                    // `config`, where it is read rather than gated, under a name that says it is
                    // capped - and ratchets EgressBytesPerDeltaRecord instead: bytes on the wire
                    // per entity update actually delivered, which is unpinned and falls when the
                    // encoding improves.
                    //
                    // Dividing the total by anything constant does not rescue it. The suite-wide
                    // PerPeerPerEntityBytesPerTick is total / ticks / entities / clients, and both
                    // denominators are literals here (200, 100) - it is the same pinned number over
                    // 20,000, so it moves +4.8% too. That formula measures cost only where bytes
                    // track demand, which is every scenario in this file EXCEPT this one.
                    if (!budgeted)
                    {
                        collector.RecordSample("BytesSentPerTick", bytesSent);
                    }

                    for (int p = 0; p < phaseGroups.Length; p++)
                    {
                        double phaseMs = StatShift.GetTimingLast(phaseGroups[p].Label);
                        collector.RecordSample(phaseGroups[p].Metric, phaseMs);
                        Measure.Custom(phaseSampleGroups[p], phaseMs);
                    }

                    Measure.Custom(aoiQuerySamples, aoiQueryMs);
                    Measure.Custom(broadcastSamples, broadcastMs);
                    Measure.Custom(serverTickSamples, serverTickMs);
                    Measure.Custom(bytesSentSamples, bytesSent);
                });

                sw.Stop();

                NetShiftCoreNative.QueryPolicyCounters(
                    harness.Server.NativeContext,
                    out ulong dormantAfter, out ulong elidedAfter, out ulong budgetBoundAfter);
                // Peer-ticks that stopped at the size bound, NOT pairs held back - the packer breaks
                // at the bound, so it is one per peer per tick however many pairs are behind it. Its
                // ceiling is therefore the peer-tick count, published beside it so the number is
                // legible rather than merely large.
                ulong peerTicksBudgetBound = budgetBoundAfter - budgetBoundBefore;
                ulong peerTicks = (ulong)measurementTicks * (ulong)clientCount;
                NetShiftCoreNative.QueryDeltaRecordMix(
                    harness.Server.NativeContext,
                    out ulong deltasAgainstAckAfter, out ulong deltasWithAgeAfter);
                ulong deltaRecords = (deltasAgainstAckAfter - deltasAgainstAckBefore)
                                     + (deltasWithAgeAfter - deltasWithAgeBefore);

                var metrics = collector.GetSummaries();
                int visible = harness.ServerPeers[0].VisibleEntityCount;

                // Mean server egress per tick, and the same figure per peer. Computed from the
                // running total rather than read back out of `metrics`, because a budgeted scenario
                // deliberately does not publish a per-tick byte metric to read - and because the
                // cap assertion must not depend on a metric whose presence is conditional.
                double egressBytesPerTick = (double)totalBytesSent / measurementTicks;
                double meanBytesPerPeerPerTick = egressBytesPerTick / clientCount;
                double budgetPerTick = byteBudgetPerSecond * Time.fixedDeltaTime;

                // ── The budgeted scenario's cost signal ──
                //
                // Bytes on the wire per entity update the packer actually committed. Unlike the
                // total this is not pinned by the cap: it is (framing / records) + record size, so
                // it falls both when a record gets cheaper and when more records fit behind the
                // same header. The numerator is ALL server egress - snapshot framing, the odd
                // keyframe, pings - over a denominator counting delta records only, so it reads a
                // few bytes high in absolute terms. It is still monotone in the thing being
                // ratcheted, which is what a ratchet needs.
                //
                // The uncompromised version is a native counter for every record committed
                // (delta AND spawn) plus the framing bytes, so this could be an exact bytes-per-
                // record. That is a ~10-line change in NetShiftCore/src/core/broadcaster.rs and a
                // native rebuild + stamp; it was not taken here because the tree holds another
                // session's uncommitted Rust work.
                double egressBytesPerDeltaRecord = (double)totalBytesSent / deltaRecords;

                var config = new Dictionary<string, object>
                {
                    { "entities", entityCount },
                    { "clients", clientCount },
                    { "aoiCloseRange", aoiCloseRange },
                    { "aoiFarRange", aoiFarRange },
                    { "visibleEntitiesPerPeer", visible },
                    { "warmupTicks", BenchmarkWindow.WarmupTicks },
                    { "measurementTicks", measurementTicks },
                    // The two ways the policy layer decided a (peer, entity) pair cost nothing, and
                    // then how often the budget stopped the loop outright. Reported next to the byte
                    // counts because a byte count on its own cannot say WHY it is what it is, and
                    // every one of these is a lever a reader may want to attribute a number to.
                    { "recordsDormant", dormantAfter - dormantBefore },
                    { "recordsElided", elidedAfter - elidedBefore },
                    // A PEER-TICK count against the peer-tick ceiling beside it, not a record count:
                    // equal values mean every peer hit its cap on every tick. This was published as
                    // `recordsDeferred` and read as pairs held back, which it never was - at 100
                    // peers seeing ~49 entities each it reported ~45x under that number.
                    { "peerTicksBudgetBound", peerTicksBudgetBound },
                    { "peerTicks", peerTicks },
                    { "deltaRecordsCommitted", deltaRecords },
                    { "snapshotByteBudgetPerSecond", byteBudgetPerSecond }
                };

                Dictionary<string, double> derived = null;
                if (budgeted)
                {
                    // Every key here is prefixed `capped` so a reader cannot mistake it for the
                    // free-running egress the other scenarios in this file publish. They live in
                    // `config` rather than in `metrics`/`derived` precisely so perf_ratchet.sh
                    // never sees them - see the note at the recording site.
                    config["cappedBytesSentPerTick"] = egressBytesPerTick;
                    config["cappedBytesPerPeerPerTick"] = meanBytesPerPeerPerTick;
                    config["snapshotByteBudgetPerTickPerPeer"] = budgetPerTick;

                    derived = new Dictionary<string, double>
                    {
                        { "EgressBytesPerDeltaRecord", egressBytesPerDeltaRecord }
                    };
                }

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
                BenchmarkAssertions.AssertWithinBaseline(SuiteName, testName, metrics);
                BenchmarkAssertions.AssertDerivedWithinBaseline(SuiteName, testName, derived);

                // The AOI has to be filtering, not just running. With ranges this much smaller than
                // the 250-unit world, a peer that sees every entity means the query returned the
                // whole registry - which is the same measurement an AOI-off scenario makes, under a
                // name that says otherwise.
                Assert.Less(visible, entityCount,
                    $"{testName}: the peer sees all {entityCount} entities despite a close range of " +
                    $"{aoiCloseRange} and a far range of {aoiFarRange} in a 250-unit world. Nothing " +
                    "is being culled, so this is not measuring an AOI query.");

                if (budgeted)
                {
                    // The vacuity guard for a budgeted scenario. Every byte number above is
                    // consistent with a cap that never bound - which is the same measurement the
                    // unbudgeted scenario makes, under a name that says otherwise.
                    //
                    // Non-zero is all this needs: it asks whether the cap bound at all, and the
                    // counter answers exactly that. HOW MUCH it bound is the byte numbers' job.
                    Assert.Greater(peerTicksBudgetBound, 0UL,
                        $"{testName}: the byte budget did not bind on any of {peerTicks} peer-ticks " +
                        $"({measurementTicks} ticks x {clientCount} clients), so this scenario is " +
                        "not measuring a budget.");

                    // And the cap held. Per peer per tick, against the configured per-second rate
                    // converted the same way the broadcaster converts it, plus the ~11-byte
                    // transport message header the budget deliberately does not cover.
                    //
                    // THIS IS THE ASSERTION THAT PROVES THE BUDGET WORKS. It is the reason the
                    // byte total is still measured at all after leaving the ratchet, and it is the
                    // one thing in this block that must never be relaxed to make a number fit.
                    Assert.LessOrEqual(meanBytesPerPeerPerTick, budgetPerTick + 11.0,
                        $"{testName}: {meanBytesPerPeerPerTick:F1} bytes per peer per tick against a " +
                        $"budget of {budgetPerTick:F1}. The cap is being exceeded, not deferred against.");

                    // EgressBytesPerDeltaRecord needs a denominator. Zero committed delta records
                    // over the window is a packer sending nothing but keyframes, or a native
                    // counter that stopped being written - either way the ratio above is infinite
                    // and BenchmarkReportWriter comments it out of ci/perf/ rather than publishing
                    // a zero, so nothing downstream would notice.
                    Assert.Greater(deltaRecords, 0UL,
                        $"{testName}: the packer committed no delta records across {measurementTicks} " +
                        "ticks, so there is nothing to divide the byte total by and the cost metric " +
                        "is undefined.");

                    // An absolute floor and ceiling, so the metric can fail on a fresh checkout
                    // before ci/perf_baseline.txt has an entry for it - the same reason
                    // AssertPlausibleBandwidth exists. Floor: broadcaster.rs writes a 9-byte record
                    // header (4 entity id, 1 update type, 4 payload length) before any state, and
                    // every packet carries a 24-byte snapshot header on top, so a figure at or
                    // under 9 means the denominator is counting records the numerator did not pay
                    // for. Ceiling: 256 is the same ~9x-expected bound AssertPlausibleBandwidth
                    // uses; an encoder that stopped eliding unchanged fields would not reach it,
                    // one emitting whole state per field would.
                    Assert.Greater(egressBytesPerDeltaRecord, 9.0,
                        $"{testName}: {egressBytesPerDeltaRecord:F2} bytes of egress per committed " +
                        "delta record, which is less than the 9-byte record header alone. The two " +
                        "sides of this ratio are not measuring the same window.");
                    Assert.Less(egressBytesPerDeltaRecord, 256.0,
                        $"{testName}: {egressBytesPerDeltaRecord:F2} bytes of egress per committed " +
                        "delta record. The delta path has stopped eliding unchanged fields, or " +
                        "every record has become a keyframe.");
                }
            }
        }
    }
}
