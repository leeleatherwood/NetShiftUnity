#!/usr/bin/env bash
# The ergonomics gate: a line budget on the QuickStart sample.
#
# The product claim is "server-authoritative movement with client-side prediction and lag
# compensation, in under 100 lines". Every quality claim in this project that was not
# machine-enforced decayed silently - a benchmark suite that reported zeros through four rounds of
# work, sixteen green scenarios over a code path that never executed, 2,214 lines of performance
# tests with zero assertions. An ergonomics promise rots the same way, one convenience overload at a
# time, and nobody notices until a competitor's tutorial is shorter than yours.
#
# So the claim is a number in ci/quickstart_baseline.txt and this fails when the sample grows past
# it. Same shape as clippy_ratchet.sh: it may shrink, and shrinking prints the new number to lock
# in. It may not grow without a deliberate --update and a reason in the commit message.
#
# What is counted: non-blank, non-comment lines of the sample's own .cs files. Comments are free
# because this sample is documentation as much as code - the alternative is a gate that rewards
# deleting the explanations, which is the opposite of the point.
#
# What is NOT counted, and why it is still honest: the .asmdef, and the scene/prefab wiring done in
# the inspector. Every competitor in the comparison table gets the same treatment - components
# dropped on a GameObject are not counted for Mirror or Fusion either - so the comparison is
# like-for-like. See docs/ or the table in ci/quickstart_baseline.txt's sibling if you change this.
#
# Usage:  quickstart_ratchet.sh [--update]
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."
SAMPLE_DIR="Assets/BATTLEOVERRIDE/NetShift/Samples/QuickStart"
BASELINE_FILE="ci/quickstart_baseline.txt"

if [ ! -d "$SAMPLE_DIR" ]; then
  echo "FAIL  no QuickStart sample at $SAMPLE_DIR."
  echo "      The sample IS the gate - if it is gone, the ergonomics claim is unbacked."
  exit 1
fi

# Guard against the gate passing vacuously. A count of 0 means the sample was deleted, renamed, or
# the glob stopped matching - all of which would otherwise read as "wonderfully concise".
# Editor/ is excluded: QuickStartSceneBuilder generates the scene and prefab, which is tooling the
# user never writes or reads. Counting it would make the budget grow every time the generator gets
# a better comment, and would misreport the size of the thing being claimed.
files="$(find "$SAMPLE_DIR" -name '*.cs' -not -path '*/Editor/*' | sort)"
if [ -z "$files" ]; then
  echo "FAIL  $SAMPLE_DIR contains no .cs files, so the count would be a measurement of nothing."
  exit 1
fi

# Strip block comments first, then line comments and blanks. Done with awk rather than a chain of
# greps so a /* */ spanning lines cannot leave its interior counted as code.
count="$(awk '
  { line = $0 }
  # inside a block comment: look for the terminator, ignore everything until then
  inblock {
    if (match(line, /\*\//)) { line = substr(line, RSTART + RLENGTH); inblock = 0 } else { next }
  }
  { sub(/\/\/.*$/, "", line) }
  # opening a block comment: keep what came before it, and remember we are inside
  { if (match(line, /\/\*/)) { line = substr(line, 1, RSTART - 1); inblock = 1 } }
  { gsub(/^[ \t]+|[ \t]+$/, "", line) }
  line != "" { n++ }
  END { print n + 0 }
' $files)"

per_file="$(for f in $files; do printf '  %-72s %s\n' "$f" "$(awk '
  { line = $0 }
  inblock { if (match(line, /\*\//)) { line = substr(line, RSTART + RLENGTH); inblock = 0 } else { next } }
  { sub(/\/\/.*$/, "", line) }
  { if (match(line, /\/\*/)) { line = substr(line, 1, RSTART - 1); inblock = 1 } }
  { gsub(/^[ \t]+|[ \t]+$/, "", line) }
  line != "" { n++ }
  END { print n + 0 }' "$f")"; done)"

if [ "${1:-}" = "--update" ]; then
  mkdir -p ci
  echo "$count" > "$BASELINE_FILE"
  echo "quickstart baseline updated to $count lines"
  echo "$per_file"
  exit 0
fi

if [ ! -f "$BASELINE_FILE" ]; then
  echo "FAIL  no quickstart baseline at $BASELINE_FILE - run 'scripts/quickstart_ratchet.sh --update'"
  exit 1
fi

baseline="$(tr -d '\r\n' < "$BASELINE_FILE")"

if [ "$count" -gt "$baseline" ]; then
  echo "FAIL  QuickStart grew from $baseline to $count lines."
  echo "$per_file"
  echo "      Getting started got harder. Push the new work down into LLAPI or the runner so the"
  echo "      sample stays the size of the promise, or run scripts/quickstart_ratchet.sh --update"
  echo "      and justify the raise in the commit message."
  exit 1
fi

if [ "$count" -lt "$baseline" ]; then
  echo "OK    QuickStart shrank from $baseline to $count lines."
  echo "$per_file"
  echo "      Lock the win in: scripts/quickstart_ratchet.sh --update"
  exit 0
fi

echo "OK    QuickStart steady at $count lines (baseline $baseline)."
