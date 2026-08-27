using System;
using NUnit.Framework;

namespace BATTLEOVERRIDE.StatShiftTests
{
    /// <summary>
    /// Why <see cref="StatShift.MeasureScope"/> no longer publishes a <c>&lt;label&gt;_gc_bytes</c>
    /// gauge, stated as tests rather than as a comment someone can delete without noticing.
    ///
    /// <b>What was there.</b> <c>MeasureScope</c> read <c>GC.GetAllocatedBytesForCurrentThread()</c>
    /// at both ends of every scope and published the delta as <c>"&lt;label&gt;_gc_bytes"</c> - a
    /// gauge that reached the Prometheus exporter (<see cref="StatShift.GenerateMetricsPayload"/>)
    /// and a live HUD (<c>BenchmarkUI.DrawStatsBox</c>'s "Tick GC" / "Bcast GC" readouts).
    ///
    /// <b>Why it read zero.</b> The counter is a stub. Mono implements
    /// <c>GetAllocatedBytesForCurrentThread</c> only for its SGen collector; under Boehm - the one
    /// the Unity Editor embeds as <c>MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll</c> - it
    /// returns a constant 0. Measured directly against a 1,000,000-byte allocation using this
    /// editor's own standalone runtimes:
    ///
    /// <list type="bullet">
    /// <item><c>MonoBleedingEdge/bin/mono-bdwgc.exe</c> → delta <b>0</b></item>
    /// <item><c>MonoBleedingEdge/bin/mono-sgen.exe</c> → delta <b>1,000,016</b></item>
    /// </list>
    ///
    /// Every <c>_gc_bytes</c> gauge this library ever published was therefore 0 regardless of what
    /// the scope actually allocated - the identical defect NetShift's own benchmark suite carried
    /// under the name <c>GcBytesPerTick</c>; see
    /// <c>Assets/BATTLEOVERRIDE/NetShift/Tests/Performance/Suites/GcAllocationCounterTests.cs</c>
    /// for the same measurement and the reasoning for why nothing on this runtime replaces it
    /// (<c>GC.GetTotalAllocatedBytes</c> is absent from Mono's mscorlib; <c>Profiler.GetTotalAllocatedMemoryLong</c>
    /// counts native allocations, not managed ones; <c>GC.GetTotalMemory</c> is heap occupancy, not
    /// a per-region delta).
    /// </summary>
    [TestFixture]
    public class StatShiftGcGaugeTests
    {
        private const int KnownAllocBytes = 1_000_000;

        private static object _keepAlive;

        /// <summary>
        /// The tripwire. Asserts the counter is <em>still</em> unusable, so that the day the
        /// runtime gains a working one this fails and says what to do about it, rather than the
        /// fix quietly staying undiscovered.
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
                "report 0 - the Boehm stub - which is why MeasureScope no longer publishes a " +
                "\"<label>_gc_bytes\" gauge.\n" +
                "This is good news, not a regression: the runtime has gained a working per-region " +
                "allocation counter, so MeasureScope can measure a real per-scope allocation figure " +
                "again. Reinstate it, and reinstate the BenchmarkUI \"Tick GC\"/\"Bcast GC\" readouts " +
                "this test's sibling change removed - but do not publish it unconditionally as this " +
                "codebase already did once; give it its own guard that fails on a stub 0, the same " +
                "shape as this test.");
        }

        /// <summary>
        /// The other half of the old defect: even where the counter is dead, <see cref="StatShift.MeasureScope"/>
        /// must still record the timing it exists for. A gauge silently reading 0 is a much smaller
        /// problem than a scope that stops timing because someone "fixed" the allocation half by
        /// throwing an exception instead of just not publishing it.
        /// </summary>
        [Test]
        public void MeasureScope_StillRecordsTimingWithNoGcGauge()
        {
            const string label = "gc_gauge_removed_timing_test";

            using (StatShift.Measure(label))
            {
                System.Threading.Thread.Sleep(2);
            }
            StatShift.Tick();

            Assert.Greater(StatShift.GetTimingLast(label), 0.0,
                $"{label}: MeasureScope recorded no timing. Removing the dead GC gauge must not " +
                "have touched the timing half of the scope.");
        }
    }
}
