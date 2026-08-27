using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace BATTLEOVERRIDE
{
    public static class StatShift
    {
        public enum MetricType
        {
            Timing,
            Counter,
            Gauge
        }

        public struct MetricEvent
        {
            public MetricType Type;
            public string Label;
            public double Value;
        }

        private static MetricEvent[] _metricQueue = new MetricEvent[10000];
        private static int _head = 0;
        private static int _tail = 0;
        private static int _queueCount = 0;
        private static readonly object _queueLock = new object();

        private static readonly Dictionary<string, double> _counters = new Dictionary<string, double>();
        private static readonly Dictionary<string, double> _gauges = new Dictionary<string, double>();
        private static readonly Dictionary<string, (long count, double sum, double ema, double last)> _timings = new Dictionary<string, (long count, double sum, double ema, double last)>();
        private static readonly object _lockObj = new object();

        private static PrometheusExporter _exporter;

        public static void SetMaxQueueSize(int size)
        {
            lock (_queueLock)
            {
                if (size != _metricQueue.Length)
                {
                    var newQueue = new MetricEvent[size];
                    int copyCount = Math.Min(_queueCount, size);
                    for (int i = 0; i < copyCount; i++)
                    {
                        newQueue[i] = _metricQueue[(_head + i) % _metricQueue.Length];
                    }
                    _metricQueue = newQueue;
                    _head = 0;
                    _tail = copyCount % size;
                    _queueCount = copyCount;
                }
            }
        }

        private static void Enqueue(MetricEvent ev)
        {
            lock (_queueLock)
            {
                if (_queueCount >= _metricQueue.Length) return;
                _metricQueue[_tail] = ev;
                _tail = (_tail + 1) % _metricQueue.Length;
                _queueCount++;
            }
        }

        private static bool TryDequeue(out MetricEvent ev)
        {
            lock (_queueLock)
            {
                if (_queueCount == 0)
                {
                    ev = default;
                    return false;
                }
                ev = _metricQueue[_head];
                _metricQueue[_head] = default;
                _head = (_head + 1) % _metricQueue.Length;
                _queueCount--;
                return true;
            }
        }

        public static void RecordTiming(string label, double elapsedMs)
        {
            Enqueue(new MetricEvent { Type = MetricType.Timing, Label = label, Value = elapsedMs });
        }

        public static void RecordCounter(string label, double value)
        {
            Enqueue(new MetricEvent { Type = MetricType.Counter, Label = label, Value = value });
        }

        public static void SetGauge(string label, double value)
        {
            Enqueue(new MetricEvent { Type = MetricType.Gauge, Label = label, Value = value });
        }

        public static double GetGauge(string label)
        {
            lock (_lockObj)
            {
                if (_gauges.TryGetValue(label, out double val)) return val;
                return 0.0;
            }
        }

        public static double GetCounter(string label)
        {
            lock (_lockObj)
            {
                if (_counters.TryGetValue(label, out double val)) return val;
                return 0.0;
            }
        }

        public static double GetTimingAverage(string label)
        {
            lock (_lockObj)
            {
                if (_timings.TryGetValue(label, out var val)) return val.ema;
                return 0.0;
            }
        }

        public static double GetTimingLast(string label)
        {
            lock (_lockObj)
            {
                if (_timings.TryGetValue(label, out var val)) return val.last;
                return 0.0;
            }
        }

        public static void Tick()
        {
            lock (_lockObj)
            {
                while (TryDequeue(out var ev))
                {
                    switch (ev.Type)
                    {
                        case MetricType.Counter:
                            if (!_counters.ContainsKey(ev.Label)) _counters[ev.Label] = 0;
                            _counters[ev.Label] += ev.Value;
                            break;
                        case MetricType.Gauge:
                            _gauges[ev.Label] = ev.Value;
                            break;
                        case MetricType.Timing:
                            if (!_timings.ContainsKey(ev.Label)) 
                                _timings[ev.Label] = (1, ev.Value, ev.Value, ev.Value);
                            else
                            {
                                var current = _timings[ev.Label];
                                double newEma = (current.ema * 0.95) + (ev.Value * 0.05);
                                _timings[ev.Label] = (current.count + 1, current.sum + ev.Value, newEma, ev.Value);
                            }
                            break;
                    }
                }
            }
        }

        public static string GenerateMetricsPayload()
        {
            var sb = new StringBuilder();
            lock (_lockObj)
            {
                foreach (var kvp in _counters)
                {
                    sb.AppendLine($"# TYPE {kvp.Key} counter");
                    sb.AppendLine($"{kvp.Key} {kvp.Value}");
                }

                foreach (var kvp in _gauges)
                {
                    sb.AppendLine($"# TYPE {kvp.Key} gauge");
                    sb.AppendLine($"{kvp.Key} {kvp.Value}");
                }

                foreach (var kvp in _timings)
                {
                    sb.AppendLine($"# TYPE {kvp.Key}_ms summary");
                    sb.AppendLine($"{kvp.Key}_ms_sum {kvp.Value.sum}");
                    sb.AppendLine($"{kvp.Key}_ms_count {kvp.Value.count}");
                }
            }
            return sb.ToString();
        }

        public static void EnablePrometheusEndpoint(int port = 9000)
        {
            if (_exporter == null)
            {
                _exporter = new PrometheusExporter(port);
                _exporter.Start();
                LogShift.Log($"[StatShift] Prometheus Exporter started on http://localhost:{port}/metrics/");
            }
        }

        public static void DisablePrometheusEndpoint()
        {
            if (_exporter != null)
            {
                _exporter.Stop();
                _exporter = null;
                LogShift.Log("[StatShift] Prometheus Exporter stopped.");
            }
        }

        // MeasureScope used to also publish a "<label>_gc_bytes" gauge built on
        // GC.GetAllocatedBytesForCurrentThread(). That counter is a stub returning a constant 0
        // under Mono's Boehm collector - the one the Unity Editor embeds as mono-2.0-bdwgc.dll - so
        // every gauge it ever produced was 0, including through GenerateMetricsPayload's Prometheus
        // export and the "Tick GC" / "Bcast GC" readouts in BenchmarkUI. Verified directly: a
        // 1,000,000-byte allocation reads a delta of 0 under this editor's own
        // MonoBleedingEdge/bin/mono-bdwgc.exe and 1,000,016 under mono-sgen.exe. See
        // StatShiftGcGaugeTests for the measurement and the tripwire that fires if the runtime ever
        // gains a working per-region counter. NetShift's own benchmark suite carried the identical
        // dead metric under the name GcBytesPerTick; see
        // Assets/BATTLEOVERRIDE/NetShift/Tests/Performance/Suites/GcAllocationCounterTests.cs.
        public struct MeasureScope : IDisposable
        {
            private string _label;
            private long _startTimestamp;
            private bool _active;

            public MeasureScope(string label)
            {
                _label = label;
                _startTimestamp = Stopwatch.GetTimestamp();
                _active = true;
            }

            public void Dispose()
            {
                if (!_active) return;
                _active = false;
                long endTimestamp = Stopwatch.GetTimestamp();

                double elapsedMs = (endTimestamp - _startTimestamp) * 1000.0 / Stopwatch.Frequency;
                StatShift.RecordTiming(_label, elapsedMs);
            }
        }

        public static MeasureScope Measure(string label)
        {
            return new MeasureScope(label);
        }
    }
}
