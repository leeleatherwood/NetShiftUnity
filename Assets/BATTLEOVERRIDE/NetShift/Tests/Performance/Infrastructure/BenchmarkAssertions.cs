using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using NUnit.Framework;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.PerformanceTests
{
    /// <summary>
    /// The assertions every benchmark scenario runs, and the committed baselines they compare
    /// against.
    ///
    /// <b>Why this exists.</b> Before it, not one of the ~2,200 lines in this suite contained an
    /// <c>Assert.</c>. Every scenario ran, wrote a JSON report, and passed — including the ones
    /// reporting 29 bytes of traffic across 3,600 ticks of what was supposed to be a
    /// thousand-entity broadcast. A benchmark that cannot fail is not a measurement, it is a
    /// timer around an empty loop, and that is precisely what the suite turned out to be.
    ///
    /// Two layers, deliberately separate:
    ///
    /// <list type="bullet">
    /// <item><b>Vacuity</b> (<see cref="AssertScenarioIsNotVacuous"/> and
    ///   <see cref="AssertHarnessIsReplicating"/>) — absolute, baseline-free, and impossible to
    ///   satisfy by accident. Zero bytes, zero samples, or a metric sitting at exactly 0.0 fails
    ///   here. This is the layer modelled on <c>Simulator_ActuallyDelaysAndDrops</c>, which exists
    ///   because six network scenarios would otherwise have passed while testing nothing.</item>
    /// <item><b>Thresholds</b> (<see cref="AssertWithinBaseline"/>) — relative to
    ///   <c>ci/perf_baseline.txt</c>, and skipped when the baseline has no entry for a metric so a
    ///   fresh checkout is not blocked before it has ever produced numbers. <c>scripts/perf_ratchet.sh</c>
    ///   is the same comparison outside the editor, and is what locks improvements in.</item>
    /// </list>
    /// </summary>
    public static class BenchmarkAssertions
    {
        /// <summary>
        /// Multiplier a metric may exceed its committed baseline by before the scenario fails.
        ///
        /// Split by what the metric actually is. Byte counts are deterministic given the harness's
        /// fixed seed — the same entities move the same way and encode to the same widths — so
        /// they get a tight bound and will catch a single field falling out of the delta encoder.
        /// Wall-clock timings on a developer machine routinely vary by tens of percent between
        /// runs, so a tight bound there would just be a flaky gate; 2x only catches a genuine
        /// order-of-change, which is what a ratchet on a noisy signal can honestly claim.
        /// </summary>
        public static double ToleranceFor(string metricKey)
        {
            if (metricKey.IndexOf("Bytes", StringComparison.Ordinal) >= 0) return 0.02;
            if (metricKey.IndexOf("Ms", StringComparison.Ordinal) >= 0) return 1.00;
            if (metricKey.IndexOf("Pct", StringComparison.Ordinal) >= 0) return 1.00;
            return 0.50;
        }

        // ────────────────────────── Vacuity ──────────────────────────

        /// <summary>
        /// Asserts the harness is genuinely replicating before a single measurement is taken.
        ///
        /// Each of these was individually true at some point and each on its own reduced the whole
        /// suite to zero bytes, so they are asserted separately: "no traffic" needs a completely
        /// different fix depending on which one it was.
        /// </summary>
        public static unsafe void AssertHarnessIsReplicating(NetShiftBenchmarkHarness harness)
        {
            Assert.IsNotNull(harness.Server, "Harness has no server.");
            Assert.IsTrue(harness.Server.IsRunning, "Harness server is not running.");

            Assert.AreEqual(harness.ClientCount, harness.Server.Connections.AuthenticatedCount,
                "The server does not hold one authenticated peer per simulated client. Either a " +
                "connection was never accepted, or one was registered twice and the duplicate-id " +
                "path tore the original down along with its visibility set and delta baseline.");

            // A serializer function pointer per entity. This is defect one: with no
            // NetShiftPredictedBehaviour attached, EntityPrediction is null and the broadcaster
            // registers each entity with a null pointer - nothing to serialize, nothing sent.
            Assert.Greater(harness.EntityCount, 0, "Scenario spawned no entities.");
            var firstEntity = harness.Entities[0];
            Assert.IsNotNull(firstEntity.EntityPrediction,
                "Entity 0 has no INetShiftEntityPrediction. The broadcaster will register it with a " +
                "null serializer and send nothing - this is the defect that made the suite report " +
                "29 bytes over 3600 ticks.");

            var info = firstEntity.EntityPrediction.GetStateHistoryInfo();
            Assert.IsTrue(info.SerializeKeyframeRaw.IsCreated,
                "Entity 0's keyframe serializer function pointer was never compiled. The generated " +
                "codec for this assembly did not register.");
            Assert.IsTrue(info.SerializeDeltaRaw.IsCreated,
                "Entity 0's delta serializer function pointer was never compiled.");
            Assert.Greater(info.Stride, 0, "Entity 0's state stride is zero - the state buffer is empty.");

            // Defect two: observers. The AOI always runs; "AOI off" only widens the ranges. A peer
            // with no observer queries a zero-size box at the origin and sees nothing.
            for (int i = 0; i < harness.ServerPeers.Length; i++)
            {
                var peer = harness.ServerPeers[i];
                Assert.IsNotNull(peer, $"Server peer {i} is missing.");
                Assert.Greater(peer.ObserverEntityIds.Count, 0,
                    $"Peer {peer.ConnectionId} observes nothing, so the AOI queries around no " +
                    "position and its visible set is empty regardless of range.");
                Assert.Greater(peer.VisibleEntityCount, 0,
                    $"Peer {peer.ConnectionId} sees zero entities after warmup. Nothing will be " +
                    "broadcast to it, and every byte metric below would be measuring silence.");
            }

            // Defect three's observable consequence: a peer whose baseline never advances receives
            // full keyframes forever, so any scenario claiming to measure delta replication is not.
            Assert.Greater(harness.ServerPeers[0].LastAcknowledgedSnapshotTick, 0u,
                "No peer ever acknowledged a snapshot, so every peer's delta baseline is pinned at " +
                "0 and every snapshot sent is a full keyframe.");
        }

        /// <summary>
        /// The vacuous-pass guard, run at the end of every scenario.
        /// </summary>
        /// <param name="unscaledTimeAtStart">
        /// <c>Time.unscaledTime</c> sampled immediately before the measurement loop. Defect four
        /// was that this never moved across a synchronous loop, freezing ping cadence and the
        /// per-second stat rollover for the entire run.
        /// </param>
        public static void AssertScenarioIsNotVacuous(
            string testName,
            long totalServerBytesSent,
            long totalPeerBytesReceived,
            int expectedSamples,
            Dictionary<string, BenchmarkMetricCollector.MetricSummary> metrics,
            float unscaledTimeAtStart)
        {
            Assert.Greater(totalServerBytesSent, 0L,
                $"{testName}: the server sent zero bytes across {expectedSamples} ticks. The " +
                "scenario measured an empty tick.");
            Assert.Greater(totalPeerBytesReceived, 0L,
                $"{testName}: the server reported bytes sent but no peer received any. The " +
                "snapshot never left the managed transport.");

            Assert.IsNotNull(metrics, $"{testName}: no metrics were collected at all.");
            Assert.Greater(metrics.Count, 0, $"{testName}: no metrics were collected at all.");

            float elapsed = Time.unscaledTime - unscaledTimeAtStart;
            Assert.Greater(elapsed, 0f,
                $"{testName}: Time.unscaledTime did not advance across the measurement window, so " +
                "no frame elapsed. Ping traffic fires once per second of wall time and per-second " +
                "stats roll over on the same clock - with it frozen, neither ever runs and the " +
                "measurement is of a server that never pings anyone.");

            foreach (var kvp in metrics)
            {
                var m = kvp.Value;
                Assert.Greater(m.SampleCount, 0,
                    $"{testName}: metric '{kvp.Key}' has zero samples. It was declared and never recorded.");
                Assert.AreEqual(expectedSamples, m.SampleCount,
                    $"{testName}: metric '{kvp.Key}' recorded {m.SampleCount} samples across " +
                    $"{expectedSamples} measured ticks. A metric that skips ticks is summarising a " +
                    "different window from the one it is reported against.");

                AssertFinite(testName, kvp.Key, "mean", m.Mean);
                AssertFinite(testName, kvp.Key, "max", m.Max);
                AssertFinite(testName, kvp.Key, "p95", m.P95);

                // No exemptions, deliberately. There used to be one - GcBytesPerTick, excused on the
                // reasoning that zero managed allocation per tick is the desired result rather than a
                // broken measurement. It was a broken measurement: the counter behind it,
                // GC.GetAllocatedBytesForCurrentThread(), is a stub returning 0 under Mono's Boehm
                // collector, so the one metric excused from this guard was the one metric that could
                // not fail it. The metric is gone (see GcAllocationCounterTests) and so is the
                // mechanism, because an allow-list is exactly how a guard erodes back into the thing
                // it replaced. A metric that can legitimately read 0.0 needs a redesign, not an entry.
                Assert.AreNotEqual(0.0, m.Mean,
                    $"{testName}: metric '{kvp.Key}' has a mean of exactly 0.0. Either it is never " +
                    "written, or the thing it measures never ran.");
                Assert.AreNotEqual(0.0, m.Max,
                    $"{testName}: metric '{kvp.Key}' never recorded a non-zero sample.");
            }
        }

        private static void AssertFinite(string testName, string metric, string stat, double value)
        {
            Assert.IsFalse(double.IsNaN(value), $"{testName}: metric '{metric}' {stat} is NaN.");
            Assert.IsFalse(double.IsInfinity(value), $"{testName}: metric '{metric}' {stat} is infinite.");
        }

        /// <summary>
        /// Absolute sanity ceiling on what one entity costs one peer for one tick.
        ///
        /// <b>This must be a PER-PEER figure.</b> It was first written against
        /// <c>totalBytesSent / ticks / entities</c>, which is server egress across all peers and so
        /// carries no peer term at all: the 100-client scenarios reported 2837 bytes "per entity"
        /// and blew the ceiling, while the same workload at one client reported 28.4. The ceiling
        /// was right and the denominator was wrong. Callers divide by client count.
        ///
        /// <b>The ceiling is derived, not guessed, and the measurement agrees with it to 0.2%.</b>
        /// <see cref="BenchmarkState"/> encodes as:
        ///
        /// <list type="bullet">
        /// <item>Position — <c>[NetShiftPosition(-2000, 2000, 0.01)]</c> is 400,000 steps per axis,
        ///   so 19 bits each: <b>57 bits</b>.</item>
        /// <item>Rotation — smallest-three, 2 index bits plus 3x10: <b>32 bits</b>.</item>
        /// <item>Health — a plain float, no attribute, so raw: <b>32 bits</b>.</item>
        /// </list>
        ///
        /// Around that, <c>broadcaster.rs</c> writes a fixed <b>9-byte</b> per-entity record header
        /// (4 entity id, 1 update type, 4 payload length), and a keyframe record additionally
        /// carries an <b>18-byte</b> spawn header (2 prefab id, 8 owner id, 8 controller id). So:
        ///
        /// <list type="bullet">
        /// <item><b>Delta</b> = 9 + ceil((3 dirty-mask bits + 57 + 32) / 8) = 9 + 12 = <b>21 bytes</b>.
        ///   Health is constant, so it costs its mask bit and nothing else — which is the property
        ///   this whole assertion is really guarding.</item>
        /// <item><b>Keyframe</b> = 9 + 18 + ceil((57 + 32 + 32) / 8) = 9 + 18 + 16 = <b>43 bytes</b>.</item>
        /// <item>At 60/20 the broadcaster keyframes every third tick for every peer, so the mean is
        ///   (43 + 21 + 21) / 3 = <b>28.33 bytes</b>.</item>
        /// </list>
        ///
        /// Measured on the first green run: <b>28.37</b>, flat across 1, 10, 50 and 100 clients. The
        /// 0.04 residue is the per-datagram envelope amortised over a thousand entities plus the
        /// once-a-second ping. The 256 ceiling is therefore ~9x the expected figure — loose enough
        /// not to be a tripwire, tight enough that losing the delta elision (which would put every
        /// tick at 43) or losing delta encoding altogether would not reach it, but a genuinely
        /// broken encoder emitting whole state per field would.
        ///
        /// Worth noting what the decomposition exposes: a keyframe spends <b>16 bytes on state and
        /// 27 on framing</b>. Phase 2.1's removal of the synchronised all-peer keyframe is aimed
        /// squarely at the largest term here.
        /// </summary>
        public static void AssertPlausibleBandwidth(string testName, double perPeerPerEntityBytesPerTick)
        {
            Assert.Greater(perPeerPerEntityBytesPerTick, 0.0,
                $"{testName}: per-entity bandwidth is zero - no entity state reached the wire.");
            Assert.Less(perPeerPerEntityBytesPerTick, 256.0,
                $"{testName}: {perPeerPerEntityBytesPerTick:F2} bytes per entity per peer per tick, " +
                "against a derived expectation of 28.33 (see this method's remarks for the " +
                "decomposition). The delta path has stopped eliding unchanged fields, every " +
                "snapshot has become a keyframe, or the denominator has lost its peer term again.");
        }

        /// <summary>
        /// The tick budget assertion the scalability suite never had.
        /// <c>TickBudgetUtilizationPct</c> was computed against a 16.67 ms budget and compared to
        /// nothing at all.
        ///
        /// The absolute bound here is deliberately loose — the extreme scenarios in this suite are
        /// meant to blow the budget, that is what makes them a scale test — so it only catches a
        /// tick that has stopped being a tick at all. The real bound is the committed baseline.
        /// </summary>
        public static void AssertTickBudgetIsMeasurable(string testName, double medianUtilizationPct)
        {
            Assert.Greater(medianUtilizationPct, 0.0,
                $"{testName}: tick budget utilisation is 0% - the tick was never timed.");
            Assert.Less(medianUtilizationPct, 10_000.0,
                $"{testName}: median tick took {medianUtilizationPct / 100.0 * 16.667:F0} ms against a " +
                "16.67 ms budget. That is not a slow tick, it is a hang.");
        }

        // ────────────────────────── Baselines ──────────────────────────

        private static Dictionary<string, double> _baseline;

        /// <summary>Absolute path to the committed baseline, resolved relative to the project.</summary>
        public static string BaselinePath =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", "ci", "perf_baseline.txt"));

        /// <summary>Directory the per-suite ratchet inputs are written to.</summary>
        public static string ResultsDirectory =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", "ci", "perf"));

        /// <summary>
        /// Committed baselines, keyed <c>Suite/Test/Metric.stat</c>. Empty (never null) when the
        /// file is absent or has not been seeded yet.
        /// </summary>
        public static Dictionary<string, double> Baseline
        {
            get
            {
                if (_baseline != null) return _baseline;
                _baseline = new Dictionary<string, double>();

                string path = BaselinePath;
                if (!File.Exists(path)) return _baseline;

                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;

                    int split = line.LastIndexOf(' ');
                    if (split <= 0) continue;

                    string key = line.Substring(0, split).Trim();
                    string value = line.Substring(split + 1).Trim();
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                    {
                        _baseline[key] = parsed;
                    }
                }
                return _baseline;
            }
        }

        /// <summary>
        /// Fails if any metric has regressed past its tolerance against the committed baseline.
        ///
        /// Silent on metrics the baseline does not know about: a new scenario, or a checkout whose
        /// baseline has not been seeded yet, is not a regression. <c>scripts/perf_ratchet.sh</c>
        /// reports those separately, and is where they get locked in.
        ///
        /// Lower is better for every metric this suite publishes (bytes, milliseconds, allocated
        /// bytes, percent of tick budget), so one direction covers all of them.
        /// </summary>
        public static void AssertWithinBaseline(
            string suite,
            string testName,
            Dictionary<string, BenchmarkMetricCollector.MetricSummary> metrics)
        {
            var baseline = Baseline;
            if (baseline.Count == 0) return;

            foreach (var kvp in metrics)
            {
                CheckAgainstBaseline(baseline, suite, testName, kvp.Key, "mean", kvp.Value.Mean);
                CheckAgainstBaseline(baseline, suite, testName, kvp.Key, "median", kvp.Value.Median);
            }
        }

        /// <summary>
        /// Baseline check for a scenario's derived scalars — the aggregates computed once at the
        /// end rather than sampled per tick, such as per-entity bandwidth.
        /// </summary>
        public static void AssertDerivedWithinBaseline(
            string suite, string testName, Dictionary<string, double> derived)
        {
            var baseline = Baseline;
            if (baseline.Count == 0 || derived == null) return;

            foreach (var kvp in derived)
            {
                CheckAgainstBaseline(baseline, suite, testName, kvp.Key, "value", kvp.Value);
            }
        }

        private static void CheckAgainstBaseline(
            Dictionary<string, double> baseline,
            string suite, string testName, string metric, string stat, double actual)
        {
            string key = RatchetKey(suite, testName, metric, stat);
            if (!baseline.TryGetValue(key, out double expected)) return;

            double tolerance = ToleranceFor(metric);
            double ceiling = expected * (1.0 + tolerance);

            // An absolute noise floor, added on top of the percentage ceiling.
            //
            // A percentage alone cannot bound a small timing. ServerTickCpuMs sits at ~0.014 ms, so
            // even a 100% tolerance is 0.014 ms of headroom - well inside batchmode run-to-run
            // variance, and it duly failed a run on a metric nothing had touched. A ratchet that
            // cries wolf gets re-baselined out of habit, which is how a real regression is absorbed.
            //
            // 0.05 ms is the observed spread of the sub-millisecond phase timings across repeat runs.
            // Byte counts are deterministic and keep the old hairline floor.
            //
            // MUST MATCH scripts/perf_ratchet.sh's noise_floor(). These are two implementations of
            // one rule - they have already diverged once, and the shell side was fixed first while
            // this one silently kept the old value and failed two scenarios for it.
            double noiseFloor = metric.IndexOf("Ms", StringComparison.Ordinal) >= 0 ? 0.05 : 1e-3;
            if (ceiling < expected + noiseFloor) ceiling = expected + noiseFloor;

            Assert.LessOrEqual(actual, ceiling,
                $"{key}: {actual:F4} against a committed baseline of {expected:F4} " +
                $"(+{tolerance * 100:F0}% tolerance = {ceiling:F4}).\n" +
                "Fix the regression, or if it is genuinely acceptable run\n" +
                "  scripts/perf_ratchet.sh --update --force\n" +
                "and justify the raise in the commit message.");
        }

        /// <summary>The key both the in-editor assertion and the shell ratchet address a number by.</summary>
        public static string RatchetKey(string suite, string testName, string metric, string stat)
            => $"{suite}/{testName}/{metric}.{stat}";
    }
}
