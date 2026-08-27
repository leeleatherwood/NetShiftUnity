#!/usr/bin/env bash
# Gates the PlayMode test suites: BATTLEOVERRIDE.NetShift.Tests and
# BATTLEOVERRIDE.NetShift.PerformanceTests.
#
# The performance assembly was gated by nothing at all until Phase 0.4, which was safe only in the
# sense that it could not fail: it had no assertions, so every scenario passed while measuring an
# empty tick. Phase 0.1-0.3 gave it real assertions and a ratchet, and this runs it.
#
# Both assemblies must be green for a receipt to be written. After that, the performance ratchet
# runs against the numbers the suite just produced, and a regression past tolerance also withholds
# the receipt - a suite that passes its own assertions while every metric doubles is not a gate.
#
# The suite cannot run on a stock GitHub runner: it is PlayMode, it needs a Unity licence and a
# ~10GB editor image, and it loads Assets/Plugins/netshift_core.dll - a Windows cdylib - through
# DllImport. A Linux GameCI image would either fail to load the native core or skip every test
# that touches it, which gates a vacuous run and is worse than no gate at all.
#
# So the run happens locally and CI checks a receipt. `run` executes the suite in batchmode and,
# only if every test passes, writes ci/playmode_receipt.txt stamped with a content hash of
# everything that can change the outcome. `check` re-derives that hash and fails if it does not
# match - so touching any NetShift source, the native DLL, the generator, or the Unity/package
# versions invalidates the receipt and the author has to re-run the suite.
#
# This is mechanical, not honour-system: the receipt cannot be produced by a failing run, and it
# cannot survive a source edit. It does still trust that whoever ran it ran this script.
#
# Usage:  scripts/playmode_gate.sh run                          # the gate; writes the receipt
#         scripts/playmode_gate.sh check                        # CI, hash comparison only, no Unity
#         scripts/playmode_gate.sh iterate <assembly> [filter]  # edit loop; NEVER writes a receipt
#
# `run` is what CI checks, and it is the only mode that can produce a receipt.
#
# `iterate` is for the edit loop. A full run is ~11 minutes, most of it spent on whichever assembly
# you are not working on, and paying that to validate a one-line change in the other is how a gate
# turns into something people work around. It passes -assemblyNames (and -testFilter, if given)
# straight through to the Unity CLI, writes to its own results file, and refuses to go anywhere near
# the receipt or the performance ratchet.
#
# That refusal is the point, not a convenience: a receipt greened by a three-test filter would
# certify 190 tests on the evidence of three, which is worse than having no gate - it is the same
# vacuous-pass shape the performance suite's own AssertScenarioIsNotVacuous exists to prevent.
#
#   scripts/playmode_gate.sh iterate BATTLEOVERRIDE.NetShift.PerformanceTests
#   scripts/playmode_gate.sh iterate BATTLEOVERRIDE.NetShift.PerformanceTests 'BATTLEOVERRIDE.NetShift.PerformanceTests.BenchmarkHarnessGuardTests'
#
# Only one instance can run at a time and the Editor must be closed - it holds the project lock,
# and a run that cannot take it produces no results file at all.
#
# Override the editor with UNITY_EXE=/path/to/Unity.exe if it is not in the default Hub location.
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."

STAMP_DIR="ci"
RECEIPT="$STAMP_DIR/playmode_receipt.txt"

# Unity's -assemblyNames takes a SEMICOLON-separated list - CommandLineOption.SplitStringToArray in
# com.unity.test-framework splits on ';' and nothing else, so a comma-separated value is read as one
# assembly name that matches nothing and the run reports total=0. (The total==0 guard below would
# catch that, but as "the suite is empty" rather than "the separator is wrong".)
#
# Both are PlayMode; the performance assembly is the slower of the two by a wide margin now that its
# harness actually serializes entity state.
TEST_ASSEMBLIES="BATTLEOVERRIDE.NetShift.Tests;BATTLEOVERRIDE.NetShift.PerformanceTests"
PERF_RESULTS_DIR="$STAMP_DIR/perf"
GENERATOR_DLL="Assets/BATTLEOVERRIDE/NetShift/Runtime/SourceGenerators/NetShift.SourceGenerators_v2.dll"

unity_version() { sed -n 's/^m_EditorVersion: //p' ProjectSettings/ProjectVersion.txt | tr -d '\r'; }

# Carriage returns are stripped before hashing so a CRLF checkout on Windows and an LF checkout on
# a Linux runner agree - the same reason artifact_stamp.sh does it. Binaries are hashed raw.
hash_text_list() {
  local f
  while IFS= read -r f; do
    [ -f "$f" ] || continue
    printf '%s\n' "$f"
    tr -d '\r' < "$f" | sha256sum | cut -d' ' -f1
  done | sha256sum | cut -d' ' -f1
}

# Everything the suite's outcome depends on: the package sources and their assembly definitions,
# the two committed binaries the managed code calls into, and the editor/package versions.
gate_hash() {
  {
    find Assets/BATTLEOVERRIDE/NetShift \( -name '*.cs' -o -name '*.asmdef' \) -type f \
      | LC_ALL=C sort | hash_text_list
    for b in Assets/Plugins/netshift_core.dll "$GENERATOR_DLL"; do
      [ -f "$b" ] && sha256sum "$b" | cut -d' ' -f1
    done
    printf '%s\n' ProjectSettings/ProjectVersion.txt Packages/manifest.json Packages/packages-lock.json \
      | LC_ALL=C sort | hash_text_list
  } | sha256sum | cut -d' ' -f1
}

# Unity's CLI wants native Windows paths even under Git Bash.
winpath() {
  if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s\n' "$1"; fi
}

# Resolves the editor binary, or fails with the reason.
resolve_unity() {
  local unity="${UNITY_EXE:-C:/Program Files/Unity/Hub/Editor/$(unity_version)/Editor/Unity.exe}"
  if [ ! -f "$unity" ]; then
    echo "FAIL  Unity $(unity_version) not found at: $unity" >&2
    echo "      Set UNITY_EXE to the editor binary and re-run." >&2
    return 3
  fi
  printf '%s\n' "$unity"
}

# Runs the editor in batchmode. $1=assemblies $2=results $3=log $4=testFilter (may be empty).
# Echoes nothing; the caller reads the results file. Returns Unity's exit code.
# Empties a Unity log, whether or not the OS will let it be deleted.
#
# `rm -f "$log"` was inline at both call sites, and on Windows it FAILS - "Device or resource
# busy" - when a leftover Unity.ILPP.Trigger from the previous run still holds the log open after
# the editor itself has exited. Under `set -e` that aborted the script before Unity was invoked at
# all, and the abort is not the damaging part: a caller chaining `&& cp ci/perf/<Suite>.txt ...`
# to collect the run's numbers then copied the PREVIOUS run's file, byte for byte, and two
# "repeat" measurements came back identical to four decimal places. A benchmark that silently
# republishes a stale number as a fresh one is worse than one that does not run.
#
# Truncation delivers exactly what the rm was for - no stale log can be read as this run's - and
# unlike delete it is permitted while another handle is open. The results XML is still `rm`ed
# rather than truncated at both call sites, deliberately: `[ ! -f "$results" ]` is how "Unity
# produced nothing" is detected, and an empty file left in place would satisfy it.
clear_log() {
  rm -f "$1" 2>/dev/null || : > "$1"
}

invoke_unity() {
  local unity="$1" assemblies="$2" results="$3" log="$4" filter="${5:-}"
  local -a filter_args=()
  [ -n "$filter" ] && filter_args=(-testFilter "$filter")

  # -runTests must not be combined with -quit; Unity exits on its own when the run finishes.
  local rc=0
  "$unity" \
    -runTests \
    -batchmode \
    -nographics \
    -projectPath "$(winpath "$PWD")" \
    -testPlatform PlayMode \
    -assemblyNames "$assemblies" \
    "${filter_args[@]}" \
    -testResults "$(winpath "$PWD/$results")" \
    -logFile "$(winpath "$PWD/$log")" || rc=$?
  return $rc
}

# Reads the NUnit3 tallies off the <test-run> root into the caller's TOTAL/PASSED/FAILED.
#
# grep bounds itself with -m1: putting a `| head -1` downstream instead SIGPIPEs the upstream
# process, and under `set -o pipefail` that failed the whole gate *after* a green run.
read_tallies() {
  local results="$1" head
  head="$(grep -m1 -o '<test-run [^>]*>' "$results" || true)"
  TOTAL="$(sed -n 's/.* total="\([0-9]*\)".*/\1/p' <<<"$head")"
  PASSED="$(sed -n 's/.* passed="\([0-9]*\)".*/\1/p' <<<"$head")"
  FAILED="$(sed -n 's/.* failed="\([0-9]*\)".*/\1/p' <<<"$head")"
}

do_iterate() {
  local assembly="${1:-}" filter="${2:-}"
  if [ -z "$assembly" ]; then
    echo "usage: $0 iterate <assembly> [testFilter]" >&2
    echo "       e.g. $0 iterate BATTLEOVERRIDE.NetShift.PerformanceTests" >&2
    return 2
  fi

  local unity
  unity="$(resolve_unity)" || return 3

  mkdir -p "$STAMP_DIR"
  # Deliberately NOT ci/playmode_results.xml. A targeted run must not be able to sit on disk
  # afterwards looking like the evidence a full gate run left behind.
  local results="$STAMP_DIR/iterate_results.xml"
  local log="$STAMP_DIR/iterate_unity.log"
  rm -f "$results"
  clear_log "$log"

  echo "ITERATE $assembly${filter:+  filter=$filter}"
  echo "  log:    $log"

  local rc=0
  invoke_unity "$unity" "$assembly" "$results" "$log" "$filter" || rc=$?

  if [ ! -f "$results" ]; then
    echo "FAIL  Unity produced no results file (exit $rc)."
    echo "      Most often the Editor is already open on this project and holds the lock. Close it."
    echo "      Full log: $log"
    return 3
  fi

  read_tallies "$results"
  echo "  total=$TOTAL passed=$PASSED failed=$FAILED (unity exit $rc)"

  local outcome=0
  if [ "$rc" != "0" ] || [ -z "${FAILED:-}" ] || [ "$FAILED" != "0" ] || [ "${TOTAL:-0}" -eq 0 ]; then
    echo "FAIL  targeted run is not green."
    grep -m20 -o 'fullname="[^"]*"[^>]*result="Failed"' "$results" || true
    echo "      Full results: $results"
    outcome=1
  fi

  echo
  echo "NOTE  iterate does not write a receipt and does not run the performance ratchet."
  echo "      Only 'scripts/playmode_gate.sh run' can produce ci/playmode_receipt.txt."
  if [ "$assembly" != "${assembly/PerformanceTests/}" ]; then
    echo "      It may also have overwritten $PERF_RESULTS_DIR/*.txt for the suites it ran, so"
    echo "      those are not a whole-suite measurement until the next full run clears them."
  fi
  return $outcome
}

do_run() {
  local unity
  unity="$(resolve_unity)" || return 3

  mkdir -p "$STAMP_DIR"
  local results="$STAMP_DIR/playmode_results.xml"
  local log="$STAMP_DIR/playmode_unity.log"
  rm -f "$results"
  clear_log "$log"

  # Stale metrics from a previous run must not be handed to the ratchet as if this run produced
  # them - a suite that crashed before writing would otherwise be compared using last week's
  # numbers and pass. This also clears anything `iterate` left behind.
  rm -rf "$PERF_RESULTS_DIR"

  echo "Running $TEST_ASSEMBLIES (PlayMode) in batchmode - this takes several minutes."
  echo "  editor: $unity"
  echo "  log:    $log"

  local rc=0
  invoke_unity "$unity" "$TEST_ASSEMBLIES" "$results" "$log" || rc=$?

  if [ ! -f "$results" ]; then
    echo "FAIL  Unity produced no results file (exit $rc)."
    echo "      Most often the Editor is already open on this project and holds the lock. Close it."
    echo "      Full log: $log"
    return 3
  fi

  read_tallies "$results"
  local total="$TOTAL" passed="$PASSED" failed="$FAILED"

  echo "  total=$total passed=$passed failed=$failed (unity exit $rc)"

  if [ "$rc" != "0" ] || [ -z "${failed:-}" ] || [ "$failed" != "0" ] || [ "${total:-0}" -eq 0 ]; then
    echo "FAIL  suite is not green - no receipt written."
    grep -m20 -o 'fullname="[^"]*"[^>]*result="Failed"' "$results" || true
    echo "      Full results: $results"
    return 1
  fi

  # A green run of the performance assembly that produced no metrics is a run where the fixtures
  # never reached their teardown, or one where -assemblyNames quietly matched only the first
  # assembly. Both look exactly like success in the tallies above.
  if [ ! -d "$PERF_RESULTS_DIR" ] || [ -z "$(ls -A "$PERF_RESULTS_DIR" 2>/dev/null)" ]; then
    echo "FAIL  the suite passed but wrote no performance metrics to $PERF_RESULTS_DIR/."
    echo "      Either BATTLEOVERRIDE.NetShift.PerformanceTests did not run, or every fixture"
    echo "      failed before its OneTimeTearDown. No receipt written."
    return 1
  fi

  echo
  echo "Performance ratchet:"
  local perf_rc=0
  ./scripts/perf_ratchet.sh || perf_rc=$?
  if [ "$perf_rc" != "0" ]; then
    echo "FAIL  performance regression - no receipt written."
    return 1
  fi
  echo

  {
    echo "hash=$(gate_hash)"
    echo "unity=$(unity_version)"
    echo "assembly=$TEST_ASSEMBLIES"
    echo "total=$total"
    echo "passed=$passed"
  } > "$RECEIPT"

  echo "OK    $passed/$total passed; receipt written to $RECEIPT"
  return 0
}

do_check() {
  if [ ! -f "$RECEIPT" ]; then
    echo "FAIL  no PlayMode receipt at $RECEIPT"
    echo "      Run 'scripts/playmode_gate.sh run' locally and commit the receipt."
    return 1
  fi

  local expected actual
  expected="$(sed -n 's/^hash=//p' "$RECEIPT" | tr -d '\r\n')"
  actual="$(gate_hash)"

  if [ "$expected" != "$actual" ]; then
    echo "FAIL  PlayMode receipt is stale - sources changed since the suite was last run green."
    echo "      receipt: $expected"
    echo "      current: $actual"
    echo "      Re-run 'scripts/playmode_gate.sh run' locally and commit the updated receipt."
    return 1
  fi

  echo "OK    PlayMode receipt current: $(sed -n 's/^passed=//p' "$RECEIPT" | tr -d '\r\n')/$(sed -n 's/^total=//p' "$RECEIPT" | tr -d '\r\n') passed on Unity $(sed -n 's/^unity=//p' "$RECEIPT" | tr -d '\r\n') ($actual)"
  return 0
}

case "${1:-}" in
  run)     do_run ;;
  check)   do_check ;;
  iterate) shift; do_iterate "$@" ;;
  *) echo "usage: $0 run|check|iterate <assembly> [testFilter]" >&2; exit 2 ;;
esac
