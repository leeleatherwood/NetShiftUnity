using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.PerformanceTests
{
    /// <summary>
    /// Collects benchmark results and writes them to disk in two shapes:
    ///
    /// <list type="bullet">
    /// <item>A full JSON report under <c>Application.persistentDataPath/Benchmarks/</c>, for
    ///   reading — every statistic of every metric, plus the environment it ran on.</item>
    /// <item>A flat <c>key value</c> file under <c>ci/perf/</c>, for
    ///   <c>scripts/perf_ratchet.sh</c> — the subset of numbers that are ratcheted, in a form a
    ///   shell script can diff against <c>ci/perf_baseline.txt</c> without a JSON parser.</item>
    /// </list>
    ///
    /// Only <c>mean</c> and <c>median</c> are ratcheted. <c>max</c> and <c>p99</c> on a wall-clock
    /// timing are dominated by whatever else the machine was doing during the window, so gating on
    /// them produces a gate that fails for reasons unrelated to the change under test — which is
    /// how gates get switched off.
    /// </summary>
    public class BenchmarkReportWriter
    {
        public struct BenchmarkResult
        {
            public string TestName;
            public Dictionary<string, object> Config;
            public int DurationTicks;
            public double WallTimeMs;
            public Dictionary<string, BenchmarkMetricCollector.MetricSummary> Metrics;

            /// <summary>
            /// Scalars that are not per-tick samples but should still be ratcheted — the derived
            /// aggregates a scenario computes once at the end, like per-entity bandwidth. Emitted
            /// with the stat name <c>value</c>. Optional; may be null.
            /// </summary>
            public Dictionary<string, double> DerivedMetrics;
        }

        private readonly List<BenchmarkResult> _results = new List<BenchmarkResult>();
        private readonly string _suiteName;

        public BenchmarkReportWriter(string suiteName)
        {
            _suiteName = suiteName;
        }

        /// <summary>
        /// Records a completed benchmark result and flushes the ratchet file to disk.
        ///
        /// <b>Call this before the scenario's assertions, never after.</b> Every suite used to
        /// assert first, and <see cref="BenchmarkAssertions.AssertWithinBaseline"/> throws on a
        /// regression — so the one run whose numbers you actually need, the failing one, was the
        /// only run that recorded nothing. A 26-regression run left every
        /// <c>ci/perf/&lt;Suite&gt;.txt</c> holding its header comment and not one metric, and the
        /// phase breakdown had to be recovered by parsing <c>##performancetestresult2:</c> blocks
        /// out of <c>ci/playmode_results.xml</c>. The measurements are facts about the run; whether
        /// they clear a threshold is a separate question asked afterwards.
        ///
        /// The flush is per-result rather than only at <c>OneTimeTearDown</c> for the same reason
        /// one step further out: a fixture that never reaches teardown — a native crash inside a
        /// 10,000-entity scenario, an editor OOM, a killed run — takes every scenario that had
        /// already completed with it. A record that only exists in a <see cref="List{T}"/> is not
        /// yet evidence.
        ///
        /// <b>Nothing here may throw.</b> An I/O failure at the recording site would replace the
        /// assertion that was supposed to fail, which moves the defect rather than closing it. So a
        /// failed flush is logged and swallowed; <see cref="WriteReport"/> writes the same file
        /// unguarded at teardown, so a real disk problem still fails the fixture — just not in
        /// place of the measurement's own verdict.
        /// </summary>
        /// <param name="nativeContext">
        /// The scenario server's native context, whose delta-record counters this logs. 0 skips the
        /// log line rather than reading someone else's numbers.
        /// </param>
        public void AddResult(BenchmarkResult result, ulong nativeContext)
        {
            _results.Add(result);
            LogDeltaRecordMix(result.TestName, nativeContext);

            try
            {
                WriteRatchetMetrics();
            }
            catch (Exception e)
            {
                Debug.LogError(
                    $"[NetShift Benchmark] Could not flush ratchet metrics after '{result.TestName}'. " +
                    $"The result is still held in memory and will be retried at OneTimeTearDown. {e}");
            }
        }

        /// <summary>
        /// Logs how this scenario's delta records split between the two delta encodings: those whose
        /// baseline is the frame the packet's ack hint names and which carry no baseline field on
        /// the wire, and those carrying a LEB128 baseline age.
        ///
        /// <para>Not a ratcheted metric. The ratchet is "lower is better" for everything it holds,
        /// and this is a share where higher is better — publishing it there would gate it in the
        /// wrong direction. It is a log line because the claim it settles ("the no-varint type
        /// covers the close-range majority") is a justification for the wire format, and a
        /// justification with no measurement next to it is how a design note outlives the thing it
        /// described.</para>
        ///
        /// <para>The window is the whole life of the scenario's native context, warmup included -
        /// which is deliberate: warmup is where the keyframes are, and a share quoted over the
        /// measured window alone would flatter itself.</para>
        /// </summary>
        private static void LogDeltaRecordMix(string testName, ulong nativeContext)
        {
            if (nativeContext == 0) return;

            // Read straight out of the scenario's own context, with no subtraction. These used to
            // be process-global counters that every scenario in the session added to, so this had
            // to hold the previous scenario's readings in a pair of statics and difference against
            // them. A context is created per scenario server, so its counters START at zero and the
            // window is exactly this scenario - the statics would now underflow rather than help.
            NetShiftCoreNative.QueryDeltaRecordMix(nativeContext, out ulong dAgainst, out ulong dWithAge);

            ulong total = dAgainst + dWithAge;
            if (total == 0) return;

            double share = 100.0 * dAgainst / total;
            Debug.Log(
                $"[NetShift Benchmark] {testName}: delta records {total:N0} — " +
                $"{share:F2}% carried no baseline field ({dAgainst:N0}), " +
                $"{dWithAge:N0} named a baseline age.");
        }

        /// <summary>
        /// Writes all collected results to a JSON file on disk.
        /// Returns the full path of the written file.
        /// </summary>
        public string WriteReport()
        {
            string dir = Path.Combine(Application.persistentDataPath, "Benchmarks");
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd_HH-mm-ss");
            string fileName = $"{SanitizeFileName(_suiteName)}_{timestamp}.json";
            string filePath = Path.Combine(dir, fileName);

            string json = BuildJson();
            File.WriteAllText(filePath, json, Encoding.UTF8);

            Debug.Log($"[NetShift Benchmark] Report written to: {filePath}");

            WriteRatchetMetrics();
            return filePath;
        }

        /// <summary>
        /// Directory the human-readable published tables are written to. Tracked, unlike
        /// <c>Application.persistentDataPath</c> where the JSON goes.
        /// </summary>
        public static string PublishedDirectory =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", "ci", "benchmarks"));

        /// <summary>
        /// Writes this suite's results as a markdown table under <c>ci/benchmarks/</c>: one column
        /// per scenario, every config parameter and every metric as a row, the environment it ran
        /// on, and the command that reproduces it.
        ///
        /// <para><b>Opt-in, and only <c>PublishedCcuBenchmarks</c> takes it.</b> The JSON under
        /// <c>Application.persistentDataPath</c> is for reading a run, and <c>ci/perf/</c> is for
        /// the ratchet to diff — neither is a document. This is for the one suite whose output is a
        /// product claim rather than an internal measurement, and a claim has to be committed
        /// alongside every parameter needed to refute it. Emitting it for every suite would put
        /// five regenerated-per-run files into the tree for four suites nobody quotes.</para>
        ///
        /// <para>The configuration is written from <c>result.Config</c> rather than from a
        /// hand-maintained header, deliberately: a published parameter list that is typed out
        /// separately from the one the scenario actually ran is a claim about a configuration
        /// nobody executed, and it drifts on the first edit.</para>
        /// </summary>
        /// <param name="fileName">Leaf name under <c>ci/benchmarks/</c>, e.g. <c>ccu_scaling.md</c>.</param>
        /// <param name="title">H1 for the document.</param>
        /// <param name="reproduceCommand">Verbatim shell command that reruns the suite.</param>
        public string WriteMarkdown(string fileName, string title, string reproduceCommand)
        {
            string dir = PublishedDirectory;
            Directory.CreateDirectory(dir);
            string filePath = Path.Combine(dir, SanitizeFileName(fileName));

            var sb = new StringBuilder(8192);
            sb.Append("# ").AppendLine(title);
            sb.AppendLine();
            sb.AppendLine("<!-- Generated by BenchmarkReportWriter.WriteMarkdown. Do not hand-edit:");
            sb.AppendLine("     every number here is written from the run that produced it, and an");
            sb.AppendLine("     edited figure is a claim no run stands behind. Regenerate instead. -->");
            sb.AppendLine();
            sb.AppendLine($"- Suite: `{_suiteName}`");
            sb.AppendLine($"- Written: {DateTime.UtcNow:O}");
            sb.AppendLine($"- Unity: {Application.unityVersion} ({Application.platform}), " +
#if ENABLE_IL2CPP
                          "IL2CPP");
#else
                          "Mono");
#endif
            sb.AppendLine($"- CPU: {SystemInfo.processorType} ({SystemInfo.processorCount} logical processors)");
            sb.AppendLine($"- RAM: {SystemInfo.systemMemorySize} MB");
            // The two artifact stamps, so the table says WHICH native core and WHICH generated
            // codecs produced it. A published figure whose only provenance is "the repo, some
            // time" is unreproducible the first time either artifact is rebuilt - and this project
            // has shipped a stale one of each, which is why scripts/artifact_stamp.sh exists at
            // all. Reading the stamps costs nothing and makes the table self-dating.
            sb.AppendLine($"- Native core source hash: `{ReadStamp("native_srchash.txt")}`");
            sb.AppendLine($"- Generator source hash: `{ReadStamp("generator_srchash.txt")}`");
            sb.AppendLine();
            sb.AppendLine("Reproduce:");
            sb.AppendLine();
            sb.AppendLine("```bash");
            sb.AppendLine(reproduceCommand);
            sb.AppendLine("```");
            sb.AppendLine();

            if (_results.Count == 0)
            {
                sb.AppendLine("**No scenarios completed.** The suite wrote no results, which means it");
                sb.AppendLine("did not run rather than that it measured nothing.");
                File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
                return filePath;
            }

            var names = new List<string>();
            foreach (var r in _results) names.Add(r.TestName);

            sb.AppendLine("## Configuration");
            sb.AppendLine();
            AppendTable(sb, "parameter", names, CollectKeys(r => r.Config?.Keys),
                (r, key) =>
                {
                    if (r.Config == null || !r.Config.TryGetValue(key, out object v)) return "";
                    // G6, not F3. A published parameter table is read by someone looking for a
                    // reason to disbelieve it, and F3 renders an entity density of 6.4e-5 as
                    // "0.000" - a parameter that reads as zero is worse than one that is absent,
                    // because it invites the reader to conclude the harness had no entities in it.
                    // G6 keeps six significant figures at any magnitude: 6.4E-05, 314.98, 33.3333.
                    return v is double d ? d.ToString("G6", CultureInfo.InvariantCulture)
                         : v is float f ? f.ToString("G6", CultureInfo.InvariantCulture)
                         : Convert.ToString(v, CultureInfo.InvariantCulture);
                });

            sb.AppendLine();
            sb.AppendLine("## Per-tick metrics");
            sb.AppendLine();
            sb.AppendLine("Two rows per metric — median, then p95. A median alone hides the tail, and");
            sb.AppendLine("a server is judged on the ticks it misses, not the ones it makes.");
            sb.AppendLine();
            var metricKeys = CollectKeys(r => r.Metrics?.Keys);
            var metricRows = new List<string>();
            foreach (string k in metricKeys)
            {
                metricRows.Add(k + " (median)");
                metricRows.Add(k + " (p95)");
            }
            AppendTable(sb, "metric", names, metricRows, (r, row) =>
            {
                bool p95 = row.EndsWith(" (p95)", StringComparison.Ordinal);
                string key = row.Substring(0, row.LastIndexOf(" (", StringComparison.Ordinal));
                if (r.Metrics == null || !r.Metrics.TryGetValue(key, out var m)) return "";
                double v = p95 ? m.P95 : m.Median;
                return v.ToString("F4", CultureInfo.InvariantCulture);
            });

            var derivedKeys = CollectKeys(r => r.DerivedMetrics?.Keys);
            if (derivedKeys.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Derived (whole-window aggregates)");
                sb.AppendLine();
                AppendTable(sb, "value", names, derivedKeys, (r, key) =>
                    r.DerivedMetrics != null && r.DerivedMetrics.TryGetValue(key, out double v)
                        ? v.ToString("F4", CultureInfo.InvariantCulture)
                        : "");
            }

            sb.AppendLine();
            sb.AppendLine("## Run cost");
            sb.AppendLine();
            AppendTable(sb, "", names, new List<string> { "measured ticks", "wall time (s)" },
                (r, row) => row[0] == 'm'
                    ? r.DurationTicks.ToString(CultureInfo.InvariantCulture)
                    : (r.WallTimeMs / 1000.0).ToString("F1", CultureInfo.InvariantCulture));

            File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
            Debug.Log($"[NetShift Benchmark] Published table written to: {filePath}");
            return filePath;
        }

        /// <summary>
        /// One of <c>scripts/artifact_stamp.sh</c>'s stamps, or a legible reason it is missing.
        /// Never throws and never returns empty: a blank provenance line reads as "no stamp was
        /// needed", which is the opposite of what an absent stamp means.
        /// </summary>
        private static string ReadStamp(string fileName)
        {
            try
            {
                string path = Path.GetFullPath(
                    Path.Combine(Application.dataPath, "..", "ci", fileName));
                if (!File.Exists(path)) return $"(no {fileName} - artifact never stamped)";
                string value = File.ReadAllText(path).Trim();
                return value.Length == 0 ? $"(empty {fileName})" : value;
            }
            catch (Exception e)
            {
                return $"(unreadable {fileName}: {e.GetType().Name})";
            }
        }

        /// <summary>Ordered union of a key set across every result, first-appearance order.</summary>
        private List<string> CollectKeys(Func<BenchmarkResult, IEnumerable<string>> selector)
        {
            var seen = new HashSet<string>();
            var ordered = new List<string>();
            foreach (var r in _results)
            {
                var keys = selector(r);
                if (keys == null) continue;
                foreach (string k in keys)
                {
                    if (seen.Add(k)) ordered.Add(k);
                }
            }
            return ordered;
        }

        private void AppendTable(
            StringBuilder sb, string rowHeader, List<string> columns, List<string> rows,
            Func<BenchmarkResult, string, string> cell)
        {
            sb.Append("| ").Append(rowHeader);
            foreach (string c in columns) sb.Append(" | ").Append(c);
            sb.AppendLine(" |");

            sb.Append("|---");
            for (int i = 0; i < columns.Count; i++) sb.Append("|---:");
            sb.AppendLine("|");

            foreach (string row in rows)
            {
                sb.Append("| ").Append(row);
                foreach (var r in _results) sb.Append(" | ").Append(cell(r, row));
                sb.AppendLine(" |");
            }
        }

        /// <summary>
        /// Writes this suite's ratcheted numbers to <c>ci/perf/&lt;Suite&gt;.txt</c>, one
        /// <c>key value</c> pair per line, keyed exactly as
        /// <see cref="BenchmarkAssertions.RatchetKey"/> builds them.
        ///
        /// One file per suite rather than one shared file, so a partial run (a single fixture, or
        /// one that failed halfway) leaves the other suites' numbers intact and the ratchet
        /// compares only what was actually produced.
        /// </summary>
        public string WriteRatchetMetrics()
        {
            string dir = BenchmarkAssertions.ResultsDirectory;
            Directory.CreateDirectory(dir);

            string filePath = Path.Combine(dir, $"{SanitizeFileName(_suiteName)}.txt");

            var sb = new StringBuilder(4096);
            sb.AppendLine($"# {_suiteName} - written {DateTime.UtcNow:O} by BenchmarkReportWriter.");
            sb.AppendLine("# Per-run output. The committed baseline is ci/perf_baseline.txt;");
            sb.AppendLine("# compare with scripts/perf_ratchet.sh.");

            foreach (var result in _results)
            {
                if (result.Metrics != null)
                {
                    foreach (var kvp in result.Metrics)
                    {
                        var m = kvp.Value;
                        AppendMetric(sb, _suiteName, result.TestName, kvp.Key, "mean", m.Mean);
                        AppendMetric(sb, _suiteName, result.TestName, kvp.Key, "median", m.Median);
                    }
                }

                if (result.DerivedMetrics != null)
                {
                    foreach (var kvp in result.DerivedMetrics)
                    {
                        AppendMetric(sb, _suiteName, result.TestName, kvp.Key, "value", kvp.Value);
                    }
                }
            }

            File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
            Debug.Log($"[NetShift Benchmark] Ratchet metrics written to: {filePath} ({_results.Count} scenario(s))");
            return filePath;
        }

        /// <summary>
        /// Appends one <c>key value</c> pair, or — for a non-finite value — one comment line.
        ///
        /// A NaN or infinite metric has to appear: this file is now written by failing runs too,
        /// and a metric that went non-finite is the evidence for why the run failed. But it must
        /// not appear as a number. <c>scripts/perf_ratchet.sh</c> parses every <c>key value</c>
        /// line through awk, where <c>"NaN" + 0</c> is <c>0</c>, and a metric reading 0.0000 is an
        /// improvement past every ratchet in the file — so a broken measurement would be locked in
        /// as a record time. Commented out it stays legible to a reader and invisible to the
        /// parser, which strips <c>#</c> to end-of-line before its <c>NF == 2</c> filter.
        ///
        /// <c>BenchmarkAssertions.AssertScenarioIsNotVacuous</c> is what fails the scenario over
        /// it. This method's only job is to make sure the number survives to be looked at.
        /// </summary>
        private static void AppendMetric(
            StringBuilder sb, string suite, string testName, string metric, string stat, double value)
        {
            string key = BenchmarkAssertions.RatchetKey(suite, testName, metric, stat);

            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                sb.Append("# NON-FINITE ").Append(key).Append(' ')
                  .AppendLine(value.ToString(CultureInfo.InvariantCulture));
                return;
            }

            sb.Append(key).Append(' ').AppendLine(value.ToString("F4", CultureInfo.InvariantCulture));
        }

        private string BuildJson()
        {
            var sb = new StringBuilder(8192);
            sb.AppendLine("{");
            sb.AppendLine($"  \"benchmarkSuite\": \"{EscapeJson(_suiteName)}\",");
            sb.AppendLine($"  \"timestamp\": \"{DateTime.UtcNow:O}\",");

            // Environment
            sb.AppendLine("  \"environment\": {");
            sb.AppendLine($"    \"unityVersion\": \"{Application.unityVersion}\",");
            sb.AppendLine($"    \"platform\": \"{Application.platform}\",");
            sb.AppendLine($"    \"genuineCheckAvailable\": {(Application.genuineCheckAvailable ? "true" : "false")},");
#if ENABLE_IL2CPP
            sb.AppendLine($"    \"scriptingBackend\": \"IL2CPP\",");
#else
            sb.AppendLine($"    \"scriptingBackend\": \"Mono\",");
#endif
            sb.AppendLine($"    \"systemMemoryMB\": {SystemInfo.systemMemorySize},");
            sb.AppendLine($"    \"processorType\": \"{EscapeJson(SystemInfo.processorType)}\",");
            sb.AppendLine($"    \"processorCount\": {SystemInfo.processorCount}");
            sb.AppendLine("  },");

            // Results
            sb.AppendLine("  \"results\": [");
            for (int r = 0; r < _results.Count; r++)
            {
                var result = _results[r];
                sb.AppendLine("    {");
                sb.AppendLine($"      \"testName\": \"{EscapeJson(result.TestName)}\",");
                sb.AppendLine($"      \"durationTicks\": {result.DurationTicks},");
                sb.AppendLine($"      \"wallTimeMs\": {result.WallTimeMs:F2},");

                // Config
                if (result.Config != null && result.Config.Count > 0)
                {
                    sb.AppendLine("      \"config\": {");
                    int ci = 0;
                    foreach (var kvp in result.Config)
                    {
                        string valueStr = kvp.Value is string s ? $"\"{EscapeJson(s)}\"" : kvp.Value.ToString().ToLowerInvariant();
                        // Handle numeric types properly
                        if (kvp.Value is int || kvp.Value is uint || kvp.Value is long || kvp.Value is float || kvp.Value is double)
                        {
                            valueStr = kvp.Value.ToString();
                        }
                        else if (kvp.Value is bool b)
                        {
                            valueStr = b ? "true" : "false";
                        }

                        sb.Append($"        \"{EscapeJson(kvp.Key)}\": {valueStr}");
                        sb.AppendLine(ci < result.Config.Count - 1 ? "," : "");
                        ci++;
                    }
                    sb.AppendLine("      },");
                }

                // Metrics
                sb.AppendLine("      \"metrics\": {");
                if (result.Metrics != null)
                {
                    int mi = 0;
                    foreach (var kvp in result.Metrics)
                    {
                        var m = kvp.Value;
                        sb.Append($"        \"{EscapeJson(kvp.Key)}\": {{");
                        sb.Append($"\"avg\": {m.Mean:F4}, ");
                        sb.Append($"\"min\": {m.Min:F4}, ");
                        sb.Append($"\"max\": {m.Max:F4}, ");
                        sb.Append($"\"median\": {m.Median:F4}, ");
                        sb.Append($"\"p95\": {m.P95:F4}, ");
                        sb.Append($"\"p99\": {m.P99:F4}, ");
                        sb.Append($"\"stdDev\": {m.StdDev:F4}, ");
                        sb.Append($"\"samples\": {m.SampleCount}");
                        sb.Append("}");
                        sb.AppendLine(mi < result.Metrics.Count - 1 ? "," : "");
                        mi++;
                    }
                }
                sb.AppendLine("      }");

                sb.AppendLine(r < _results.Count - 1 ? "    }," : "    }");
            }
            sb.AppendLine("  ]");
            sb.AppendLine("}");

            return sb.ToString();
        }

        private static string EscapeJson(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
        }

        private static string SanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }
            return name;
        }
    }
}
