using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using BATTLEOVERRIDE;

namespace BATTLEOVERRIDE.NetShift.PerformanceTests
{
    /// <summary>
    /// Per-tick metric sampler. Records raw samples during the measurement window
    /// so we can compute min/max/percentiles (StatShift EMA smoothing loses this data).
    /// </summary>
    public class BenchmarkMetricCollector
    {
        public struct MetricSummary
        {
            public string Name;
            public double Min;
            public double Max;
            public double Mean;
            public double Median;
            public double P95;
            public double P99;
            public double StdDev;
            public int SampleCount;
        }

        private readonly Dictionary<string, List<double>> _samples = new Dictionary<string, List<double>>();

        /// <summary>
        /// Call at the start of the measurement window to reset state.
        /// </summary>
        public void Begin()
        {
            _samples.Clear();
        }

        /// <summary>
        /// Record a sample for a named metric (call once per tick per metric).
        /// </summary>
        public void RecordSample(string name, double value)
        {
            if (!_samples.TryGetValue(name, out var list))
            {
                list = new List<double>(4096);
                _samples[name] = list;
            }
            list.Add(value);
        }

        // There is deliberately no GC-allocation sampler here. RecordGcTick() used to publish a
        // "GcBytesPerTick" metric built on GC.GetAllocatedBytesForCurrentThread(), which is a stub
        // returning a constant 0 under Mono's Boehm collector - the one this editor embeds as
        // mono-2.0-bdwgc.dll. Every figure it ever produced was 0.0000, in every scenario of every
        // suite, and it was exempted from the vacuity guard on the reasoning that zero allocation is
        // the desired result. See GcAllocationCounterTests for the measurement and for the tripwire
        // that will fire if the runtime ever gains a working per-region counter.

        /// <summary>
        /// Computes statistical summaries for all recorded metrics.
        /// </summary>
        public Dictionary<string, MetricSummary> GetSummaries()
        {
            var result = new Dictionary<string, MetricSummary>();
            foreach (var kvp in _samples)
            {
                result[kvp.Key] = ComputeSummary(kvp.Key, kvp.Value);
            }
            return result;
        }

        /// <summary>
        /// Gets the summary for a specific metric.
        /// </summary>
        public MetricSummary GetSummary(string name)
        {
            if (_samples.TryGetValue(name, out var list))
            {
                return ComputeSummary(name, list);
            }
            return new MetricSummary { Name = name, SampleCount = 0 };
        }


        private static MetricSummary ComputeSummary(string name, List<double> samples)
        {
            if (samples.Count == 0)
            {
                return new MetricSummary { Name = name, SampleCount = 0 };
            }

            // Sort a copy for percentile calculations
            var sorted = new List<double>(samples);
            sorted.Sort();

            double sum = 0;
            double min = double.MaxValue;
            double max = double.MinValue;

            for (int i = 0; i < sorted.Count; i++)
            {
                double v = sorted[i];
                sum += v;
                if (v < min) min = v;
                if (v > max) max = v;
            }

            double mean = sum / sorted.Count;

            // Variance
            double sumSqDiff = 0;
            for (int i = 0; i < sorted.Count; i++)
            {
                double diff = sorted[i] - mean;
                sumSqDiff += diff * diff;
            }
            double stdDev = Math.Sqrt(sumSqDiff / sorted.Count);

            return new MetricSummary
            {
                Name = name,
                Min = min,
                Max = max,
                Mean = mean,
                Median = Percentile(sorted, 50),
                P95 = Percentile(sorted, 95),
                P99 = Percentile(sorted, 99),
                StdDev = stdDev,
                SampleCount = sorted.Count
            };
        }

        private static double Percentile(List<double> sorted, double percentile)
        {
            if (sorted.Count == 0) return 0;
            if (sorted.Count == 1) return sorted[0];

            double rank = (percentile / 100.0) * (sorted.Count - 1);
            int lower = (int)Math.Floor(rank);
            int upper = (int)Math.Ceiling(rank);

            if (lower == upper || upper >= sorted.Count)
                return sorted[lower];

            double fraction = rank - lower;
            return sorted[lower] + (sorted[upper] - sorted[lower]) * fraction;
        }
    }
}
