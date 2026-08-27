#!/usr/bin/env bash
# Performance gate as a ratchet rather than a wall - the same shape as clippy_ratchet.sh, for the
# same reason.
#
# Until Phase 0 the performance suite had no assertions of any kind: 2,214 lines, zero `Assert.`,
# and every scenario passed while measuring an empty tick. Gating on absolute numbers instead would
# mean inventing a target for each of ~30 scenarios on hardware nobody else has, so: record what
# this machine measured, fail if a number GROWS past its tolerance, and print the delta when it
# shrinks so the baseline can be lowered.
#
# LOWER IS BETTER for every metric the suite publishes - bytes on the wire, milliseconds of CPU,
# bytes allocated, percent of the tick budget - so one direction covers all of them.
#
# The baseline is only meaningful against the machine and the checkout it was taken on. Wall-clock
# timings carry a deliberately loose tolerance for exactly that reason; byte counts are
# deterministic given the harness's fixed seed and carry a tight one, and are what will actually
# catch a replication regression.
#
# Inputs:   ci/perf/*.txt        written by BenchmarkReportWriter on every suite run
# Baseline: ci/perf_baseline.txt committed
#
# Usage:  scripts/perf_ratchet.sh                    # check; fails on regression
#         scripts/perf_ratchet.sh --update           # lock in improvements and add new metrics
#         scripts/perf_ratchet.sh --update --force   # ALSO raise regressed baselines (justify it)
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."

BASELINE_FILE="ci/perf_baseline.txt"
RESULTS_DIR="ci/perf"

MODE="check"
FORCE=0
for arg in "$@"; do
  case "$arg" in
    --update) MODE="update" ;;
    --force)  FORCE=1 ;;
    *) echo "usage: $0 [--update [--force]]" >&2; exit 2 ;;
  esac
done

if [ ! -d "$RESULTS_DIR" ] || [ -z "$(ls -A "$RESULTS_DIR" 2>/dev/null)" ]; then
  echo "FAIL  no benchmark results in $RESULTS_DIR/"
  echo "      Run the performance suite first:  scripts/playmode_gate.sh run"
  exit 1
fi

# Tolerance, as a fraction, is decided by what the metric measures - see the `tolerance()` function
# inside the comparison awk below. It mirrors BenchmarkAssertions.ToleranceFor so the in-editor
# assertion and this script agree; if you change one, change the other.

results="$(mktemp)"
trap 'rm -f "$results" "$results.new"' EXIT

# Collect every `key value` pair from every suite file, comments and blanks stripped. A later file
# wins, which only matters if two suites ever emit the same key - they cannot, the key is prefixed
# with the suite name.
cat "$RESULTS_DIR"/*.txt \
  | sed -e 's/\r$//' -e 's/#.*$//' \
  | awk 'NF == 2 { print }' \
  | LC_ALL=C sort -u > "$results"

result_count="$(wc -l < "$results" | tr -d ' ')"
if [ "$result_count" -eq 0 ]; then
  echo "FAIL  $RESULTS_DIR/ exists but holds no metrics."
  echo "      The suite wrote its files and recorded nothing, which is the vacuous run this gate exists for."
  exit 1
fi

if [ ! -f "$BASELINE_FILE" ]; then
  echo "FAIL  no performance baseline at $BASELINE_FILE"
  echo "      Seed it from a green run:  scripts/perf_ratchet.sh --update"
  exit 1
fi

baseline_count="$(sed -e 's/\r$//' -e 's/#.*$//' "$BASELINE_FILE" | awk 'NF == 2' | wc -l | tr -d ' ')"

# An unseeded baseline is a bootstrap state, not a regression - there is nothing to have regressed
# from. Say so loudly and pass, rather than making the first green run unable to produce one.
if [ "$baseline_count" -eq 0 ] && [ "$MODE" = "check" ]; then
  echo "WARN  $BASELINE_FILE holds no entries yet, so nothing was compared."
  echo "      $result_count metrics were measured. Seed the baseline and commit it:"
  echo "        scripts/perf_ratchet.sh --update"
  exit 0
fi

regressions=0
improvements=0
steady=0
added=0

# awk does the whole comparison: it is the only thing here that can do floating point, and shelling
# out to bc per metric would be thousands of processes.
report="$(
  awk '
    function tolerance(key,   metric, tail) {
      tail = key; sub(/.*\//, "", tail);
      metric = tail; sub(/\.[^.]*$/, "", metric);
      if (metric ~ /Bytes/) return 0.02;
      if (metric ~ /Ms/)    return 1.00;
      if (metric ~ /Pct/)   return 1.00;
      return 0.50;
    }
    # Absolute noise floor, added on top of the percentage ceiling.
    #
    # A percentage alone cannot bound a small timing. ServerTickCpuMs sits at ~0.03 ms, so even a
    # 100% tolerance is 0.03 ms of headroom - well inside batchmode run-to-run variance, and it
    # duly failed a green run on a metric nothing had touched. A ratchet that cries wolf gets
    # re-baselined out of habit, which is how a real regression gets absorbed.
    #
    # 0.05 ms is the observed spread of the sub-millisecond phase timings across repeat runs on
    # this machine. Byte counts are deterministic and keep the old hairline floor.
    function noise_floor(key,   metric, tail) {
      tail = key; sub(/.*\//, "", tail);
      metric = tail; sub(/\.[^.]*$/, "", metric);
      if (metric ~ /Ms/) return 0.05;
      return 0.001;
    }
    FNR == NR {
      line = $0; sub(/#.*$/, "", line);
      n = split(line, f, /[ \t]+/);
      if (n >= 2 && f[1] != "") base[f[1]] = f[2] + 0;
      next
    }
    {
      key = $1; actual = $2 + 0;
      if (!(key in base)) { print "ADD\t" key "\t" actual "\t0"; next }
      expected = base[key];
      tol = tolerance(key);
      ceiling = expected * (1.0 + tol);
      floor_delta = expected + noise_floor(key);
      if (ceiling < floor_delta) ceiling = floor_delta;
      if (actual > ceiling)      print "REG\t" key "\t" actual "\t" expected;
      else if (actual < expected * 0.98) print "IMP\t" key "\t" actual "\t" expected;
      else                       print "SAME\t" key "\t" actual "\t" expected;
    }
  ' "$BASELINE_FILE" "$results"
)"

regressions="$(printf '%s\n' "$report" | grep -c '^REG' || true)"
improvements="$(printf '%s\n' "$report" | grep -c '^IMP' || true)"
steady="$(printf '%s\n' "$report" | grep -c '^SAME' || true)"
added="$(printf '%s\n' "$report" | grep -c '^ADD' || true)"

# Prints at most $2 rows of kind $1 (0 = all).
#
# The row limit is applied INSIDE the loop, never by piping to `head`. A downstream `head -n`
# closes the pipe as soon as it has its lines, which SIGPIPEs the loop feeding it, and under
# `set -o pipefail` that non-zero status propagates and `set -e` kills the script - after it has
# already printed OK. That is exactly what happened here: a green 190/190 run with 48 improvements
# and zero regressions printed "OK ... 0 regressed" and then failed the gate, because the
# improvements list was longer than the 20 rows `head` wanted. playmode_gate.sh carries a comment
# about hitting the identical thing and switching to `grep -m20`; this is the same fix.
print_rows() {
  local kind="$1" max="${2:-0}" n=0
  local _ key actual expected
  while IFS="$(printf '\t')" read -r _ key actual expected; do
    n=$((n + 1))
    if [ "$max" -gt 0 ] && [ "$n" -gt "$max" ]; then
      printf '        ... and %s more\n' "$(( $(printf '%s\n' "$report" | grep -c "^$kind" || true) - max ))"
      break
    fi
    printf '        %-72s %12s  (baseline %s)\n' "$key" "$actual" "$expected"
  done < <(printf '%s\n' "$report" | grep "^$kind" || true)
}

if [ "$MODE" = "update" ]; then
  if [ "$regressions" -gt 0 ] && [ "$FORCE" -ne 1 ]; then
    echo "FAIL  refusing to update: $regressions metric(s) regressed past tolerance."
    print_rows REG
    echo
    echo "      --update locks in wins. It does not absorb losses, which is the whole point of a"
    echo "      ratchet - a baseline that silently rises to meet whatever the code now does is a"
    echo "      record of the regression, not a guard against it."
    echo "      Fix them, or if the regression is genuinely acceptable:"
    echo "        scripts/perf_ratchet.sh --update --force"
    echo "      and justify the raise in the commit message."
    exit 1
  fi

  # Rebuild the baseline: keep the header, take the better of (baseline, measured) for every metric
  # that already had one, and add the new ones. --force additionally accepts the worse value for a
  # regressed metric.
  {
    echo "# NetShift performance baseline - see scripts/perf_ratchet.sh."
    echo "#"
    echo "# One metric per line: Suite/Test/Metric.stat<space>value. Lower is better throughout."
    echo "# Regenerate with: scripts/playmode_gate.sh run && scripts/perf_ratchet.sh --update"
    echo "#"
    echo "# Last updated: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
    awk -v force="$FORCE" '
      function tolerance(key,   metric, tail) {
        tail = key; sub(/.*\//, "", tail);
        metric = tail; sub(/\.[^.]*$/, "", metric);
        if (metric ~ /Bytes/) return 0.02;
        if (metric ~ /Ms/)    return 1.00;
        if (metric ~ /Pct/)   return 1.00;
        return 0.50;
      }
      FNR == NR {
        line = $0; sub(/#.*$/, "", line);
        n = split(line, f, /[ \t]+/);
        if (n >= 2 && f[1] != "") base[f[1]] = f[2] + 0;
        next
      }
      {
        key = $1; actual = $2 + 0;
        if (key in base) {
          # Improvements always lock in. An increase that is still inside tolerance does NOT:
          # letting the baseline drift up to whatever the last run happened to measure would
          # turn a 100% timing tolerance into an unbounded ramp, one run at a time, with the
          # gate green the whole way. --force raises only the metrics that genuinely broke
          # their ceiling, which are the ones the operator is being asked to justify.
          ceiling = base[key] * (1.0 + tolerance(key));
          if (ceiling < base[key] + 0.001) ceiling = base[key] + 0.001;

          best = (actual < base[key]) ? actual : base[key];
          if (force == 1 && actual > ceiling) best = actual;
          printf "%s %.4f\n", key, best;
          seen[key] = 1;
        } else {
          printf "%s %.4f\n", key, actual;
          seen[key] = 1;
        }
      }
      END {
        # Metrics in the baseline that this run did not produce are kept verbatim: a partial run
        # (one fixture, or a run that stopped early) must not silently delete the bounds on
        # everything it did not touch.
        for (k in base) if (!(k in seen)) printf "%s %.4f\n", k, base[k];
      }
    ' "$BASELINE_FILE" "$results" | LC_ALL=C sort
  } > "$results.new"
  mv "$results.new" "$BASELINE_FILE"

  echo "OK    baseline updated: $improvements improved, $added added, $steady steady."
  if [ "$regressions" -gt 0 ]; then
    echo "      $regressions regression(s) accepted under --force."
  fi
  exit 0
fi

if [ "$regressions" -gt 0 ]; then
  echo "FAIL  $regressions performance metric(s) regressed past tolerance:"
  print_rows REG
  echo
  echo "      Tolerances: bytes 2% (deterministic given the harness seed), GC 25%, timings 100%."
  echo "      Fix the regression, or if it is genuinely acceptable run"
  echo "        scripts/perf_ratchet.sh --update --force"
  echo "      and justify the raise in the commit message."
  exit 1
fi

if [ "$added" -gt 0 ]; then
  echo "NOTE  $added metric(s) have no baseline yet (new scenario, or a renamed one):"
  print_rows ADD 20
  echo "      Lock them in with: scripts/perf_ratchet.sh --update"
fi

if [ "$improvements" -gt 0 ]; then
  echo "OK    $improvements metric(s) improved, $steady steady, 0 regressed."
  print_rows IMP 20
  echo "      Lower the ratchet so the win is locked in: scripts/perf_ratchet.sh --update"
  exit 0
fi

echo "OK    $steady metric(s) steady, 0 regressed (baseline $BASELINE_FILE)."
