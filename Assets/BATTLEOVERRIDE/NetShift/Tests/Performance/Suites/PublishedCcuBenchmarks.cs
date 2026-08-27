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
    /// The published concurrency figure and the scaling curve it is read off.
    ///
    /// <para><b>This suite exists to be refuted.</b> Every other suite here measures a component;
    /// this one makes a product claim — "N concurrent clients at this tick rate on this hardware" —
    /// and a claim of that shape is only worth making if a sceptic can rerun it. So it fixes one
    /// game shape, sweeps the peer count against it, and publishes the configuration next to the
    /// number: tick rate, entity count, visible entities per client, world size, AOI radii, core
    /// count, machine, bandwidth per client and total egress. The scaling curve is the evidence;
    /// the headline is just the last row of it.</para>
    ///
    /// <b>The shape, and why each part of it is the conservative choice.</b>
    ///
    /// <list type="bullet">
    /// <item><b>30 Hz.</b> The shooter tick rate a 1000-player server would actually ship at, and
    ///   the rate <c>CLAUDE.md</c> names in the claim this suite is built to support. The 60 Hz
    ///   variant is measured too, in the same run, so the cost of the other choice is visible
    ///   rather than argued.</item>
    /// <item><b>1000 replicated entities, held fixed across the sweep.</b> At the top of the sweep
    ///   that is one player entity per connected client and nothing else. Holding it fixed while
    ///   the peer count varies is what makes the curve read as cost-per-peer: entity density —
    ///   and therefore what any one client can see — does not move, so the only term changing
    ///   between rows is the number of peers.</item>
    /// <item><b>AOI on, close 30 m / far 60 m, in a 250 m cube.</b> Calibrated in
    ///   <c>NetShiftCore/examples/aoi_bench.rs</c> (scenario <c>Ccu1000_far60</c>) to land at
    ///   ~35 visible entities per client, inside the 20-50 band a shooter wants. Measured, not
    ///   assumed: <see cref="VisibleBandLow"/> fails the scenario if the real figure leaves the
    ///   band, because the published number is meaningless without the visible count beside it.</item>
    /// <item><b><c>AoiFarRangeLodRate = 1</c>, so there is no rate throttling at all.</b> The
    ///   shipped default is 5, which would send far-band entities on one tick in five and cut both
    ///   CPU and bytes by a large factor. A four-figure CCU number that quietly leans on that is
    ///   refutable. Every visible entity here is a candidate for an update on every tick.</item>
    /// <item><b>No per-peer byte budget.</b> <c>MaxSnapshotBytesPerSecondPerPeer</c> stays 0, so
    ///   nothing is deferred and the bandwidth figures are demand, not a cap being reported back.</item>
    /// <item><b>Boundary hysteresis at its shipped 0.1.</b> Note that this needs
    ///   <c>close &lt; far</c> to do anything: <c>PeerBands::classify</c> tests
    ///   <c>dist_sq &lt;= radius_sq[0]</c> first and slot 0 is <c>close_range^2</c>, so a peer
    ///   configured with close == far classifies every candidate into band 0 and never reaches the
    ///   annulus. 30/60 keeps the shipped damping live; equal radii would silently switch it off
    ///   and this scenario would be measuring spawn/despawn churn that a shipping server does not
    ///   have.</item>
    /// </list>
    ///
    /// <b>What this does NOT measure, stated up front.</b> The harness runs on
    /// <c>MemoryTransport</c>, so these are server CPU and wire-byte figures with the UDP socket,
    /// the kernel and the network taken out. <c>TokioTransport::new_server</c> builds its runtime
    /// with <c>worker_threads(1)</c> and 1000 peers of real datagram I/O has never been exercised
    /// on this repo's transport; the CCU figure below is therefore a claim about the replication
    /// pipeline, not about the socket. Say so wherever it is published.
    /// </summary>
    // Same 30-minute allowance the other scale suites take: Unity's default is three minutes and a
    // 1000-peer scenario builds 1000 entities and 1000 transports before it measures anything.
    [Timeout(1800000)]
    [TestFixture]
    public class PublishedCcuBenchmarks
    {
        private const string SuiteName = "PublishedCcu";

        /// <summary>Replicated entities across the peer-count sweep. See the class remarks.</summary>
        private const int Entities = 1000;

        /// <summary>
        /// Side of the cube the entities are scattered through, in metres, for
        /// <see cref="Entities"/> of them. <see cref="WorldSideFor"/> scales it so entity DENSITY -
        /// and therefore what a client can see - is the same at every entity count.
        /// </summary>
        private const float WorldSide = 250f;

        /// <summary>AOI radii, calibrated in <c>aoi_bench.rs</c> to ~35 visible per client.</summary>
        private const float AoiClose = 30f;
        private const float AoiFar = 60f;

        /// <summary>
        /// The band the measured visible-per-client figure must land in for the published claim to
        /// mean what it says.
        ///
        /// <para>Derived, not tuned to pass: uniform density in the harness's 250 m cube is
        /// 1000 / 250^3 = 6.4e-5 entities/m^3, so an unclipped 60 m sphere holds 57.9 and edge
        /// clipping plus the 0.1 entry-radius hysteresis brings the Rust harness's measured figure
        /// to 35.2. The band is that value +/- ~20 absolute, wide enough to absorb the difference
        /// between the two harnesses' movement integration and narrow enough that a config change
        /// which quietly emptied or flooded a client's view fails here instead of being published.</para>
        /// </summary>
        private const double VisibleBandLow = 15.0;
        private const double VisibleBandHigh = 60.0;

        /// <summary>
        /// Ticks measured per scenario, and deliberately not <see cref="BenchmarkWindow.MeasurementTicks"/>.
        ///
        /// <para>That budget sizes a window from <c>min(entities, 1024) * clients</c> pairs, which
        /// assumes no AOI: here a client sees ~35 of 1000 entities, so it over-estimates the real
        /// per-tick work by ~29x and clamps every row of this sweep to the same
        /// <c>MinTicks</c> floor regardless of peer count. 300 ticks is 10 s of simulated time at
        /// 30 Hz — ten per-second stat rollovers, ten ping rounds per peer, and enough samples that
        /// the p95 of a phase timing means something. At the top of the sweep it is 300 x 1000 x ~35
        /// = ~10.5M pair-serializations, the same order as <see cref="BenchmarkWindow.PairTickBudget"/>.</para>
        /// </summary>
        private const int MeasurementTicks = 300;

        private BenchmarkReportWriter _reportWriter;
        private float _originalFixedDeltaTime;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            _reportWriter = new BenchmarkReportWriter(SuiteName);
            // Restored in teardown. Every other fixture in this assembly runs in the same process
            // and reads Time.fixedDeltaTime for its tick pacing, its entity integration and its
            // server-side tick-rate check - leaving it at 30 Hz would silently re-time them.
            _originalFixedDeltaTime = Time.fixedDeltaTime;
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            Time.fixedDeltaTime = _originalFixedDeltaTime;
            _reportWriter.WriteReport();
            _reportWriter.WriteMarkdown(
                "ccu_scaling.md",
                "NetShift concurrency: measured scaling curve",
                "scripts/playmode_gate.sh iterate BATTLEOVERRIDE.NetShift.PerformanceTests " +
                "'BATTLEOVERRIDE.NetShift.PerformanceTests.PublishedCcuBenchmarks'");
        }

        // ─────────────────────── The sweep ───────────────────────
        //
        // Four peer counts against one fixed world, so the only term moving between rows is the
        // peer count and the curve reads as cost per peer. NUnit runs a fixture's tests in
        // alphabetical order, which is why the names carry a zero-padded peer count: the report
        // then comes out in sweep order without the reader having to sort it.

        [UnityTest, Performance]
        public IEnumerator Ccu_0100Clients_30Hz() => Run(100, 30);

        [UnityTest, Performance]
        public IEnumerator Ccu_0250Clients_30Hz() => Run(250, 30);

        [UnityTest, Performance]
        public IEnumerator Ccu_0500Clients_30Hz() => Run(500, 30);

        [UnityTest, Performance]
        public IEnumerator Ccu_1000Clients_30Hz() => Run(1000, 30);

        /// <summary>
        /// The same top-of-sweep configuration at 60 Hz, so the cost of the tick rate the shooter
        /// core actually targets is measured rather than extrapolated from the 30 Hz row. Per-tick
        /// CPU is not identical between the two — at 30 Hz an entity moves twice as far per tick,
        /// which changes what the delta encoder has to write — so halving the budget is not the
        /// whole story and this row is how much of the rest there is.
        /// </summary>
        [UnityTest, Performance]
        public IEnumerator Ccu_1000Clients_60Hz() => Run(1000, 60);

        // ─────────────────────── The ceiling probe ───────────────────────
        //
        // 2000 players, one entity each, in a world scaled to hold entity density - and therefore
        // visible-entities-per-client - exactly where the sweep above holds it. These two rows are
        // NOT points on the peer-scaling curve: they move the entity count and the peer count
        // together, which is what a bigger match actually does. They are here because "the ceiling
        // is about twice the top of the sweep" is an extrapolation and this is a measurement, and
        // a run of this fixture costs ninety seconds.

        [UnityTest, Performance]
        public IEnumerator Ccu_2000Clients_30Hz() => Run(2000, 30, 2000);

        [UnityTest, Performance]
        public IEnumerator Ccu_2000Clients_60Hz() => Run(2000, 60, 2000);

        // ─────────────────────── The MMO tier ───────────────────────
        //
        // 10 Hz, which is where large-world MMOs actually run, against the shooter core's 30 and 60.
        //
        // These rows exist because the arithmetic answer is not good enough. Per-tick CPU looks
        // rate-independent across the 30/60 pair - 11.09 ms vs 10.92 ms at 1000 clients - which
        // invites dividing by a bigger budget and declaring victory. It is not that simple: at a
        // third of the tick rate an entity moves three times as far between snapshots, so the delta
        // encoder writes more per record, and the 30-vs-60 pair already shows that effect at 605 vs
        // 563 bytes per client per tick. Whether it stays small at 10 Hz is a measurement, not an
        // inference, and this is the measurement.
        //
        // 4000 is the ceiling probe for this tier, on the same basis as the 2000 rows: peers and
        // entities move together, because that is what a bigger world actually does.

        [UnityTest, Performance]
        public IEnumerator Ccu_1000Clients_10Hz() => Run(1000, 10);

        [UnityTest, Performance]
        public IEnumerator Ccu_2000Clients_10Hz() => Run(2000, 10, 2000);

        [UnityTest, Performance]
        public IEnumerator Ccu_4000Clients_10Hz() => Run(4000, 10, 4000);

        // ─────────────────────── Runner ───────────────────────

        /// <summary>
        /// World side that keeps entity density equal to <see cref="Entities"/> in a
        /// <see cref="WorldSide"/> cube, so a client sees the same number of entities however many
        /// exist. Volume scales linearly with the count, so the side scales with its cube root.
        /// </summary>
        private static float WorldSideFor(int entityCount)
            => WorldSide * Mathf.Pow((float)entityCount / Entities, 1f / 3f);

        /// <summary>
        /// Keyframe cadence: as close to one snapshot in three ticks as the tick rate allows,
        /// without ever asking for a rate the tick rate cannot divide by.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This was <c>tickRateHz / 3</c>, which is exact at 30 and 60 Hz and silently broken
        /// anywhere else: <c>StartServer</c> refuses to run unless the tick rate divides evenly by
        /// the snapshot rate, and 10 Hz yields 3, which it does not. The server would never start
        /// and the harness's connection check would report it as a hard failure with no hint that
        /// the cause was an arithmetic assumption three hundred lines away.
        /// </para>
        /// <para>
        /// 30 and 60 Hz resolve to 10 and 20 — one in three exactly, as before — so no published row
        /// moves. 10 Hz cannot express one-in-three at all (its divisors give cadences of 1, 2, 5 or
        /// 10 ticks), so it takes the nearest, which is one in two.
        /// </para>
        /// <para>
        /// <b>Nearest, and on ties the denser one, is a deliberate bias and not a rounding
        /// convenience.</b> The first version of this walked down from <c>tickRateHz / 3</c> to the
        /// first divisor, which at 10 Hz lands on one snapshot every FIVE ticks — sparser than the
        /// rest of the sweep, so the 10 Hz row would have been measured doing materially less work
        /// than the rows it is printed beside and read as a better result than it earned. Erring
        /// dense means the number can only understate the tier, which is the only direction a
        /// published figure is allowed to be wrong in.
        /// </para>
        /// </remarks>
        private static int SnapshotRateFor(int tickRateHz)
        {
            const int TargetCadenceTicks = 3;
            int best = 1;
            double bestDistance = double.MaxValue;

            for (int candidate = 1; candidate <= tickRateHz; candidate++)
            {
                if (tickRateHz % candidate != 0) continue;

                double cadenceTicks = (double)tickRateHz / candidate;
                double distance = System.Math.Abs(cadenceTicks - TargetCadenceTicks);

                // Strictly-less keeps the FIRST candidate on a tie, and candidates are walked from
                // sparse to dense, so a tie would keep the sparse one. Bias the tie the other way.
                if (distance < bestDistance || (distance == bestDistance && candidate > best))
                {
                    bestDistance = distance;
                    best = candidate;
                }
            }

            return best;
        }

        private IEnumerator Run(int clientCount, int tickRateHz, int entityCount = Entities)
        {
            // Set before the harness builds anything: NetShiftServer.StartServer reads
            // Time.fixedDeltaTime to derive the tick rate, and NetShiftBenchmarkHarness.PumpTicks
            // paces against it.
            Time.fixedDeltaTime = 1f / tickRateHz;
            double tickBudgetMs = 1000.0 / tickRateHz;
            float worldSide = WorldSideFor(entityCount);

            var builder = new NetShiftBenchmarkHarness.Builder()
                .WithEntityCount(entityCount)
                .WithClientCount(clientCount)
                .WithAoi(true)
                .WithWorldBounds(new Vector3(worldSide, worldSide, worldSide))
                .WithServerConfig(config =>
                {
                    config.AoiCloseRange = AoiClose;
                    config.AoiFarRange = AoiFar;
                    // 1, not the shipped 5. See the class remarks: no rate throttling is the
                    // conservative choice and the only one a published figure can defend.
                    config.AoiFarRangeLodRate = 1;
                    // StartServer refuses to run unless the tick rate divides evenly by this, and
                    // 30 % 20 != 0 would leave the server never started - which the harness's own
                    // connection check turns into a hard failure rather than a silent zero. 10 at
                    // 30 Hz and 20 at 60 Hz are the same keyframe cadence in ticks (one in three)
                    // as every other suite here runs at.
                    config.SnapshotRate = SnapshotRateFor(tickRateHz);
                    config.MaxEntities = entityCount + 100;
                    config.MaxConnections = clientCount + 10;
                    config.MaxFragmentChunkSize = 1048576; // 1 MB; snapshots here are large
                });

            using (var harness = builder.Build())
            {
                harness.Initialize();

                var collector = new BenchmarkMetricCollector();

                // Every phase of Broadcast(), in execution order, so the report reads top to bottom
                // as the method does and the ceiling is identifiable by inspection rather than by
                // subtraction. PhaseAoiFilter is absent for the reason AoiQueryBenchmarks gives:
                // the harness installs no IAoiLogicFilter, so it records no sample and reading it
                // would publish a hard zero for a phase that did not run.
                var phases = new (string Metric, string Label)[]
                {
                    ("GatherCpuMs",          ServerSnapshotBroadcaster.PhaseGather),
                    ("GatherPeerListsCpuMs", ServerSnapshotBroadcaster.PhasePeerLists),
                    ("MarshalPeersCpuMs",    ServerSnapshotBroadcaster.PhaseMarshalPeers),
                    ("AoiQueryCpuMs",        ServerSnapshotBroadcaster.PhaseAoiQuery),
                    ("PackCpuMs",            ServerSnapshotBroadcaster.PhasePack),
                    ("VisibilityDiffCpuMs",  ServerSnapshotBroadcaster.PhaseVisibilityDiff),
                };
                var phaseGroups = new SampleGroup[phases.Length];
                for (int p = 0; p < phases.Length; p++)
                {
                    phaseGroups[p] = new SampleGroup(phases[p].Metric, SampleUnit.Millisecond);
                }

                var broadcastGroup = new SampleGroup("BroadcastCpuMs", SampleUnit.Millisecond);
                var serverTickGroup = new SampleGroup("ServerTickCpuMs", SampleUnit.Millisecond);
                var bytesGroup = new SampleGroup("BytesSentPerTick", SampleUnit.Byte);
                var budgetGroup = new SampleGroup("TickBudgetUtilizationPct", SampleUnit.Undefined);

                yield return harness.RunWarmup(BenchmarkWindow.WarmupTicks);
                yield return harness.Settle();

                BenchmarkAssertions.AssertHarnessIsReplicating(harness);
                StatShift.Tick();

                // ── Per-peer accumulators ──
                //
                // AssertScenarioIsNotVacuous checks the SUM of bytes peers received, which one peer
                // receiving everything satisfies just as well as a thousand peers each receiving
                // their share. A CCU claim is exactly the claim that cannot be made on a sum, so
                // these are per peer and the assertion below is on the minimum.
                var peerBytes = new long[clientCount];
                long visibleSampleTotal = 0;
                long visibleSampleCount = 0;
                int visibleMinAcrossPeers = int.MaxValue;

                collector.Begin();
                float unscaledAtStart = Time.unscaledTime;
                var sw = Stopwatch.StartNew();
                long totalBytesSent = 0;
                long totalPeerBytesReceived = 0;

                NetShiftCoreNative.QueryPolicyCounters(
                    harness.Server.NativeContext,
                    out ulong dormantBefore, out ulong elidedBefore, out ulong budgetBoundBefore);

                yield return harness.PumpTicks(MeasurementTicks, _ =>
                {
                    StatShift.Tick();

                    double broadcastMs = StatShift.GetTimingLast(ServerSnapshotBroadcaster.PhaseTotal);
                    double serverTickMs = StatShift.GetTimingLast("netshift_server_tick_execution");
                    long bytesSent = harness.Server.Stats.BytesSentThisTick;

                    // Both terms. netshift_server_tick_execution scopes ExecuteTick and the
                    // broadcast runs in PostTick, after that scope closes - see the long note in
                    // ScalabilityBenchmarks for what leaving the second one out reported.
                    double budgetPct = ((serverTickMs + broadcastMs) / tickBudgetMs) * 100.0;

                    totalBytesSent += bytesSent;
                    for (int j = 0; j < clientCount; j++)
                    {
                        long received = harness.Peers[j].BytesReceivedLastPoll;
                        peerBytes[j] += received;
                        totalPeerBytesReceived += received;

                        int visible = harness.ServerPeers[j].VisibleEntityCount;
                        visibleSampleTotal += visible;
                        visibleSampleCount++;
                        if (visible < visibleMinAcrossPeers) visibleMinAcrossPeers = visible;
                    }

                    collector.RecordSample("BroadcastCpuMs", broadcastMs);
                    collector.RecordSample("ServerTickCpuMs", serverTickMs);
                    collector.RecordSample("BytesSentPerTick", bytesSent);
                    collector.RecordSample("TickBudgetUtilizationPct", budgetPct);

                    Measure.Custom(broadcastGroup, broadcastMs);
                    Measure.Custom(serverTickGroup, serverTickMs);
                    Measure.Custom(bytesGroup, bytesSent);
                    Measure.Custom(budgetGroup, budgetPct);

                    for (int p = 0; p < phases.Length; p++)
                    {
                        double phaseMs = StatShift.GetTimingLast(phases[p].Label);
                        collector.RecordSample(phases[p].Metric, phaseMs);
                        Measure.Custom(phaseGroups[p], phaseMs);
                    }
                });

                sw.Stop();

                NetShiftCoreNative.QueryPolicyCounters(
                    harness.Server.NativeContext,
                    out ulong dormantAfter, out ulong elidedAfter, out ulong budgetBoundAfter);

                var metrics = collector.GetSummaries();

                // ── The published derivations ──
                //
                // A CPU number with no bandwidth beside it is not a shipping configuration: a
                // server that holds its tick budget while asking for 10 Gbit/s cannot be deployed.
                // These are the three figures a reader needs to check that.
                double egressBytesPerTick = (double)totalBytesSent / MeasurementTicks;
                double bytesPerClientPerTick = egressBytesPerTick / clientCount;
                double clientKilobitsPerSecond = bytesPerClientPerTick * tickRateHz * 8.0 / 1000.0;
                double serverEgressMegabitsPerSecond = egressBytesPerTick * tickRateHz * 8.0 / 1e6;

                double meanVisiblePerClient = (double)visibleSampleTotal / visibleSampleCount;

                long minPeerBytes = long.MaxValue;
                long maxPeerBytes = 0;
                for (int j = 0; j < clientCount; j++)
                {
                    if (peerBytes[j] < minPeerBytes) minPeerBytes = peerBytes[j];
                    if (peerBytes[j] > maxPeerBytes) maxPeerBytes = peerBytes[j];
                }

                var broadcast = metrics["BroadcastCpuMs"];
                var budget = metrics["TickBudgetUtilizationPct"];

                var config = new Dictionary<string, object>
                {
                    { "clients", clientCount },
                    { "entities", entityCount },
                    { "tickRateHz", tickRateHz },
                    { "tickBudgetMs", tickBudgetMs },
                    { "aoiEnabled", true },
                    { "aoiCloseRange", AoiClose },
                    { "aoiFarRange", AoiFar },
                    { "aoiFarRangeLodRate", 1 },
                    { "aoiHysteresis", harness.Server.ServerConfig.AoiHysteresis },
                    { "dimensionMode", harness.Server.ServerConfig.DimensionMode.ToString() },
                    { "worldCubeMetres", worldSide },
                    { "entityDensityPerCubicMetre", entityCount / (worldSide * worldSide * (double)worldSide) },
                    { "snapshotByteBudgetPerSecond", harness.Server.ServerConfig.MaxSnapshotBytesPerSecondPerPeer },
                    { "maxVisibleEntitiesPerPeer", harness.Server.ServerConfig.MaxVisibleEntitiesPerPeer },
                    { "visibleEntitiesPerClientMean", meanVisiblePerClient },
                    { "visibleEntitiesPerClientMin", visibleMinAcrossPeers },
                    { "warmupTicks", BenchmarkWindow.WarmupTicks },
                    { "measurementTicks", MeasurementTicks },
                    { "broadcastMedianMs", broadcast.Median },
                    { "broadcastP95Ms", broadcast.P95 },
                    { "tickBudgetMedianPct", budget.Median },
                    { "tickBudgetP95Pct", budget.P95 },
                    { "clientKilobitsPerSecond", clientKilobitsPerSecond },
                    { "serverEgressMegabitsPerSecond", serverEgressMegabitsPerSecond },
                    { "recordsDormant", dormantAfter - dormantBefore },
                    { "recordsElided", elidedAfter - elidedBefore },
                    { "peerTicksBudgetBound", budgetBoundAfter - budgetBoundBefore },
                    { "processorCount", SystemInfo.processorCount },
                    { "processorType", SystemInfo.processorType }
                };

                var derived = new Dictionary<string, double>
                {
                    { "BytesPerClientPerTick", bytesPerClientPerTick },
                    { "ClientKilobitsPerSecond", clientKilobitsPerSecond },
                    { "ServerEgressMegabitsPerSecond", serverEgressMegabitsPerSecond }
                };

                // Record, THEN assert - every assertion below throws, and the measurements are
                // facts about the run whether or not they clear a threshold. See
                // BenchmarkReportWriter.AddResult.
                _reportWriter.AddResult(new BenchmarkReportWriter.BenchmarkResult
                {
                    TestName = TestName(clientCount, tickRateHz),
                    Config = config,
                    DurationTicks = MeasurementTicks,
                    WallTimeMs = sw.Elapsed.TotalMilliseconds,
                    Metrics = metrics,
                    DerivedMetrics = derived
                }, harness.Server != null ? harness.Server.NativeContext : 0UL);

                string testName = TestName(clientCount, tickRateHz);

                BenchmarkAssertions.AssertScenarioIsNotVacuous(
                    testName, totalBytesSent, totalPeerBytesReceived, MeasurementTicks, metrics, unscaledAtStart);

                // ── The three guards a CCU claim specifically needs ──

                // 1. Every peer, not the sum. A thousand connections of which one is receiving
                //    snapshots is not a thousand CCU, and no metric above can tell the difference.
                Assert.Greater(minPeerBytes, 0L,
                    $"{testName}: the quietest of {clientCount} peers received zero bytes across " +
                    $"{MeasurementTicks} ticks while the loudest received {maxPeerBytes}. The server " +
                    "is replicating to some of its connections, not to all of them, and every " +
                    "aggregate above would read the same either way.");

                // 2. Every peer sees something, on every tick of the window - not just once after
                //    warmup, which is all AssertHarnessIsReplicating can check.
                Assert.Greater(visibleMinAcrossPeers, 0,
                    $"{testName}: at least one peer had an empty visible set on at least one of " +
                    $"{MeasurementTicks} ticks. A peer that sees nothing costs nothing, so it would " +
                    "flatter every timing here while contributing no work.");

                // 3. The published visible-per-client figure is the one that was measured. This is
                //    the number the whole claim is quoted against, and a config drift that changed
                //    it would otherwise publish a different game under the same headline.
                Assert.Less(meanVisiblePerClient, (double)entityCount,
                    $"{testName}: a client sees all {entityCount} entities, so the AOI is not culling " +
                    "and this is an AOI-off measurement under a name that says otherwise.");
                Assert.GreaterOrEqual(meanVisiblePerClient, VisibleBandLow,
                    $"{testName}: {meanVisiblePerClient:F1} visible entities per client, below the " +
                    $"{VisibleBandLow:F0}-{VisibleBandHigh:F0} band this configuration is published " +
                    "against. The AOI radii or the world size have moved; the number is no longer " +
                    "the one the claim describes.");
                Assert.LessOrEqual(meanVisiblePerClient, VisibleBandHigh,
                    $"{testName}: {meanVisiblePerClient:F1} visible entities per client, above the " +
                    $"{VisibleBandLow:F0}-{VisibleBandHigh:F0} band this configuration is published " +
                    "against.");

                BenchmarkAssertions.AssertTickBudgetIsMeasurable(testName, budget.Median);
                BenchmarkAssertions.AssertWithinBaseline(SuiteName, testName, metrics);
                BenchmarkAssertions.AssertDerivedWithinBaseline(SuiteName, testName, derived);

                // Deliberately NOT asserted: that the tick budget is met. Whether a given row of
                // this sweep fits inside its budget is the RESULT, and a scenario that fails when
                // it does not would make the honest answer unreportable - the suite would only ever
                // be able to publish rows that already passed. The ceiling is read off the numbers
                // in ci/benchmarks/ccu_scaling.md, and ci/perf_baseline.txt is what stops it moving.
                UnityEngine.Debug.Log(
                    $"[NetShift CCU] {testName}: {clientCount} clients x {entityCount} entities in a " +
                    $"{worldSide:F0} m cube at " +
                    $"{tickRateHz} Hz - broadcast median {broadcast.Median:F2} ms / p95 " +
                    $"{broadcast.P95:F2} ms against a {tickBudgetMs:F2} ms budget " +
                    $"({budget.Median:F1}% median, {budget.P95:F1}% p95); " +
                    $"{meanVisiblePerClient:F1} visible per client; " +
                    $"{clientKilobitsPerSecond:F1} kbit/s per client, " +
                    $"{serverEgressMegabitsPerSecond:F1} Mbit/s total egress.");
            }
        }

        private static string TestName(int clientCount, int tickRateHz)
            => $"Ccu_{clientCount:D4}Clients_{tickRateHz}Hz";
    }
}
