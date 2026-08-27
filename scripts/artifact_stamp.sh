#!/usr/bin/env bash
# Verifies the two binary artifacts committed to this repository:
#
#   Assets/Plugins/netshift_core.dll                                  <- NetShiftCore (Rust cdylib)
#   Assets/BATTLEOVERRIDE/NetShift/Runtime/SourceGenerators/
#       NetShift.SourceGenerators_v2.dll                              <- Roslyn analyzer
#
# The two are checked DIFFERENTLY, and that difference is the whole point of reading this header.
#
# ---- generator: a source hash, and a real staleness gate --------------------------------------
#
# Its sources are in this repository, so the stamp is a content hash of them, written at deploy
# time and re-derived here. That catches the failure that actually happened: a fix lands, the DLL
# is never re-copied, and the shipped binary silently predates the source it claims to be built
# from. Content, not mtime - git does not preserve mtimes, so a fresh clone would fail a timestamp
# check for no reason.
#
# ---- native: a binary hash, and a WEAKER gate -------------------------------------------------
#
# NetShiftCore is closed and lives in its own private repository, so its Rust sources are not here
# and there is nothing to hash on the source side. This hashes the shipped binary instead.
#
# Be plain about what that does and does not buy, because the two are easy to conflate:
#
#   it DOES catch     the DLL being swapped, truncated, corrupted in transit, or quietly replaced
#                     by a local debug build somebody forgot to revert
#
#   it does NOT catch the DLL being STALE with respect to the Rust sources it was built from -
#                     which is precisely the failure the source-hash version exists for, and the
#                     one that shipped here once already
#
# The staleness half is enforced upstream instead: the private core repository stamps its own
# source hash at build time and does not publish a DLL that disagrees with it. What lands here is
# therefore already known-consistent at publish time, and this gate's job is the narrower one of
# proving that the binary in your checkout is the binary that was published.
#
# Do not describe this as "the native artifact matches its sources". It does not check that, and
# saying so would be exactly the gate-that-cannot-fail this project keeps having to dig back out.
#
# Usage:  artifact_stamp.sh stamp native|generator|all
#         artifact_stamp.sh check native|generator|all
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."
STAMP_DIR="ci"

# Hashes a newline-separated file list from stdin. Carriage returns are stripped before hashing
# so a CRLF checkout on Windows and an LF checkout on a Linux runner agree; without this the gate
# would fire on every PR for reasons that have nothing to do with staleness.
#
# A file named in the list but absent from disk is a HARD ERROR. This used to `continue` past it,
# so the hash was quietly taken over a different set than the one requested - and in the core
# repository that made the gate unpassable on every clean checkout without ever saying why, because
# a gitignored file was named in the list. Only `find` feeds this today, so the case is latent here
# rather than live; it is fixed anyway, because the next explicit path added to a list would
# resurrect it.
#
# The check cannot live inside the loop: the loop is piped into sha256sum and therefore runs in a
# subshell, where an error flag never reaches the caller. Collect first, validate in this
# function's own shell where `return 1` propagates, then hash.
hash_file_list() {
  local f
  local -a files=()
  while IFS= read -r f; do
    [ -n "$f" ] && files+=("$f")
  done

  for f in "${files[@]}"; do
    if [ ! -f "$f" ]; then
      echo "FAIL  artifact_stamp: '$f' is named in the hash list but does not exist." >&2
      echo "      Hashing the rest anyway would answer a different question than the one asked." >&2
      return 1
    fi
  done

  for f in "${files[@]}"; do
    printf '%s\n' "$f"
    tr -d '\r' < "$f" | sha256sum | cut -d' ' -f1
  done | sha256sum | cut -d' ' -f1
}

artifact_path() {
  case "$1" in
    native)    echo "Assets/Plugins/netshift_core.dll" ;;
    generator) echo "Assets/BATTLEOVERRIDE/NetShift/Runtime/SourceGenerators/NetShift.SourceGenerators_v2.dll" ;;
  esac
}

# Stamp files are named for WHAT THEY HASH, not for a shared convention. Calling the native one
# `native_srchash.txt` would be a lie, and a misleading name on a gate is how a weaker check gets
# mistaken for the stronger one it replaced.
stamp_file_for() {
  case "$1" in
    native)    echo "$STAMP_DIR/native_dllhash.txt" ;;
    generator) echo "$STAMP_DIR/generator_srchash.txt" ;;
  esac
}

# Binary hash: the artifact itself.
native_dllhash() {
  sha256sum "$(artifact_path native)" | cut -d' ' -f1
}

# Source hash: everything the artifact is built from.
#
# `bin/` and `obj/` are pruned, and that is a fix rather than tidying. The unpruned form also
# swept up `obj/Release/netstandard2.0/NetShift.SourceGenerators.AssemblyInfo.cs` and
# `.NETStandard,Version=v2.0.AssemblyAttributes.cs` - build OUTPUT, hashed as though it were
# input. A clean rebuild rewrites those, so the gate could go red with no source change at all,
# and a gate that cries wolf is one that gets re-stamped out of habit. Two real files are hashed
# now: the .csproj and StateGenerator.cs.
generator_srchash() {
  find SourceGenerators -type d \( -name bin -o -name obj \) -prune -o \
       -type f \( -name '*.cs' -o -name '*.csproj' \) -print \
    | LC_ALL=C sort | hash_file_list
}

hash_of() {
  case "$1" in
    native)    native_dllhash ;;
    generator) generator_srchash ;;
  esac
}

do_stamp() {
  local what="$1" stamp_file
  stamp_file="$(stamp_file_for "$what")"
  mkdir -p "$STAMP_DIR"
  hash_of "$what" > "$stamp_file"
  echo "stamped $what: $(cat "$stamp_file")"
}

do_check() {
  local what="$1" stamp_file artifact
  stamp_file="$(stamp_file_for "$what")"
  artifact="$(artifact_path "$what")"

  if [ ! -f "$artifact" ]; then
    echo "FAIL  $what: committed artifact missing at $artifact"
    return 1
  fi
  if [ ! -f "$stamp_file" ]; then
    echo "FAIL  $what: no stamp at $stamp_file - run 'scripts/artifact_stamp.sh stamp $what' after deploying the artifact"
    return 1
  fi

  local expected actual
  expected="$(tr -d '\r\n' < "$stamp_file")"
  actual="$(hash_of "$what")"

  if [ "$expected" != "$actual" ]; then
    case "$what" in
      native)
        echo "FAIL  native: $artifact is not the binary this checkout was stamped against."
        echo "      stamped: $expected"
        echo "      current: $actual"
        echo "      Restore the published DLL, or re-stamp if you deliberately updated it:"
        echo "        scripts/artifact_stamp.sh stamp native"
        ;;
      generator)
        echo "FAIL  generator: sources changed since $artifact was last deployed."
        echo "      stamped: $expected"
        echo "      current: $actual"
        echo "      Rebuild and re-stamp:  ./build_source_generators.ps1"
        ;;
    esac
    return 1
  fi

  case "$what" in
    native)    echo "OK    native: $artifact is the stamped binary ($actual)" ;;
    generator) echo "OK    generator: $artifact matches its sources ($actual)" ;;
  esac
  return 0
}

mode="${1:-}"
target="${2:-all}"
case "$mode" in
  stamp|check) ;;
  *) echo "usage: $0 stamp|check [native|generator|all]" >&2; exit 2 ;;
esac

targets=()
case "$target" in
  all) targets=(native generator) ;;
  native|generator) targets=("$target") ;;
  *) echo "usage: $0 stamp|check [native|generator|all]" >&2; exit 2 ;;
esac

rc=0
for t in "${targets[@]}"; do
  if [ "$mode" = "stamp" ]; then
    do_stamp "$t"
  else
    do_check "$t" || rc=1
  fi
done
exit $rc
