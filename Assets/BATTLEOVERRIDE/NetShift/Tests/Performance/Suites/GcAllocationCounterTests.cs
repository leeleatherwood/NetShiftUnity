using System;
using NUnit.Framework;

namespace BATTLEOVERRIDE.NetShift.PerformanceTests
{
    /// <summary>
    /// Why this suite publishes no managed-allocation metric, stated as tests rather than as a
    /// comment someone can delete without noticing.
    ///
    /// <b>What was there.</b> <c>BenchmarkMetricCollector.RecordGcTick</c> published
    /// <c>GcBytesPerTick</c> from <c>GC.GetAllocatedBytesForCurrentThread()</c>, and every scenario
    /// in every suite reported it as <c>0.0000</c> — 58 lines of committed baseline, mean and
    /// median, all exactly zero. It was the one metric exempted from
    /// <see cref="BenchmarkAssertions.AssertScenarioIsNotVacuous"/>, on the reasoning that zero
    /// managed allocation per tick is the desired result rather than a broken measurement. So the
    /// only metric excused from the vacuity guard was the only metric structurally incapable of
    /// failing it — the exact shape that guard exists to catch, one level up.
    ///
    /// <b>Why it read zero.</b> Not because the tick allocates nothing. The counter is a stub.
    /// Mono implements <c>GetAllocatedBytesForCurrentThread</c> only for SGen; under the
    /// Boehm collector it returns a constant 0, and the editor embeds Boehm
    /// (<c>MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll</c>). Measured directly against a
    /// 1,000,000-byte allocation using this editor's own standalone runtimes:
    ///
    /// <list type="bullet">
    /// <item><c>MonoBleedingEdge/bin/mono-bdwgc.exe</c> → delta <b>0</b></item>
    /// <item><c>MonoBleedingEdge/bin/mono-sgen.exe</c> → delta <b>1,000,016</b></item>
    /// </list>
    ///
    /// <b>Why nothing replaced it.</b> There is no API on this runtime that attributes managed
    /// bytes to a synchronous region of code:
    ///
    /// <list type="bullet">
    /// <item><c>GC.GetTotalAllocatedBytes(bool)</c> — not present in Mono's mscorlib at all, and
    ///   would hit the same Boehm stub if it were.</item>
    /// <item><c>Profiler.GetTotalAllocatedMemoryLong()</c> — Unity's <em>native</em> allocator, not
    ///   managed GC. A different quantity wearing the same name.</item>
    /// <item><c>GC.GetTotalMemory</c> / <c>Profiler.GetMonoUsedSizeLong</c> — heap <em>occupancy</em>,
    ///   which falls on collection and rises in block-sized jumps. A per-tick delta from it is
    ///   heap growth, not allocation: zero for most ticks and a spike on the rest.</item>
    /// <item><c>ProfilerRecorder(ProfilerCategory.Memory, "GC Allocated In Frame")</c> — a genuine
    ///   allocation counter, but scoped to the <em>frame</em>. In <c>PumpTicks</c> that frame also
    ///   carries the harness lambda, <c>StatShift.Tick</c> and the NUnit coroutine driver, so the
    ///   figure is dominated by the measuring apparatus. Publishing it as "GcBytesPerTick" next to
    ///   wire-byte counts that are deterministic to 0.02% would be harness noise dressed as a
    ///   product number.</item>
    /// </list>
    ///
    /// <b>The uncompromised version</b> is a per-region allocation counter, which needs a runtime
    /// that has one — SGen, or Unity's CoreCLR backend when it lands. That is what
    /// <see cref="GcCounter_StillCannotAttributeAKnownAllocation"/> watches for.
    /// </summary>
    [TestFixture]
    public class GcAllocationCounterTests
    {
        private const int KnownAllocBytes = 1_000_000;

        private static object _keepAlive;

        /// <summary>
        /// The tripwire. Asserts the counter is <em>still</em> unusable, so that the day the runtime
        /// gains a working one this fails and says what to do about it.
        ///
        /// An inverted assertion is unusual and is the point: the fact this codebase needs to hold
        /// onto is "we cannot measure this here", and a fact worth acting on when it changes belongs
        /// in a test rather than a comment. The bar is half the allocation, not exact equality with
        /// zero, so it fires when the counter becomes <em>useful</em> rather than when it becomes
        /// merely non-zero.
        /// </summary>
        [Test]
        public void GcCounter_StillCannotAttributeAKnownAllocation()
        {
            long before = GC.GetAllocatedBytesForCurrentThread();

            var buf = new byte[KnownAllocBytes];
            buf[0] = 1;
            buf[KnownAllocBytes - 1] = 2;   // touch it so nothing elides the allocation
            _keepAlive = buf;               // and keep it rooted past the second read

            long after = GC.GetAllocatedBytesForCurrentThread();
            long delta = after - before;

            Assert.Less(delta, KnownAllocBytes / 2,
                $"GC.GetAllocatedBytesForCurrentThread() now reports {delta} bytes across a " +
                $"{KnownAllocBytes}-byte allocation (before={before}, after={after}). It used to " +
                "report 0 - the Boehm stub - which is why this suite publishes no allocation " +
                "metric at all.\n" +
                "This is good news, not a regression: the runtime has gained a working per-region " +
                "allocation counter, so a real per-tick allocation metric is now measurable. " +
                "Reinstate one on BenchmarkMetricCollector, give it baseline entries, and delete " +
                "this test - but do NOT exempt it from AssertScenarioIsNotVacuous, which is how the " +
                "previous attempt went unnoticed for four gates.");
        }

        /// <summary>
        /// The committed numbers, held to the same rule <see cref="BenchmarkAssertions.AssertScenarioIsNotVacuous"/>
        /// holds a live run to.
        ///
        /// Reading zero was visible in <c>ci/perf_baseline.txt</c> the whole time — 58 lines of it —
        /// and nothing was looking at the file. This looks. It is also the cheaper half of the guard:
        /// it needs no harness, no server and no ticks, so it fails in milliseconds rather than after
        /// a scenario has run.
        /// </summary>
        [Test]
        public void CommittedBaseline_ContainsNoZeroValuedEntry()
        {
            var baseline = BenchmarkAssertions.Baseline;

            // Not a vacuous pass of its own: this file is committed, so an empty parse means it was
            // emptied, moved, or the parser stopped matching its format.
            Assert.Greater(baseline.Count, 0,
                $"No baseline entries parsed from {BenchmarkAssertions.BaselinePath}. The committed " +
                "baseline is tracked in git, so an empty read is a broken path or a broken parser, " +
                "not a fresh checkout - and every AssertWithinBaseline call silently returns early " +
                "in this state, which disables the entire threshold layer.");

            foreach (var kvp in baseline)
            {
                Assert.AreNotEqual(0.0, kvp.Value,
                    $"Committed baseline entry '{kvp.Key}' is exactly 0.0000. Lower is better for " +
                    "every metric this suite publishes, so a zero baseline is a ceiling no run can " +
                    "exceed - the metric is ratcheted against nothing. Either the counter behind it " +
                    "is dead (this is how GcBytesPerTick survived 58 baseline lines across five " +
                    "suites) or the scenario measured an empty tick.");
            }
        }
    }
}
