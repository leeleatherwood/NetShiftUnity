#!/usr/bin/env bash
# Compiles every project assembly with Unity's own Roslyn and response-file flags, but with the
# source lists re-enumerated from disk (the checked-in .rsp files predate recent commits).
# Editor-only scratch helper: writes to /d/tmp/nsverify and touches nothing in the project.
#
# This script is also the LLAPI/HLAPI boundary gate. BATTLEOVERRIDE.NetShift.LLAPI is compiled from
# a response file that contains no reference to the HLAPI assembly at all, so any LLAPI source
# reaching up into HLAPI is a hard compile failure here, not a convention someone has to notice in
# review. The LLAPI-only sample is the second half of that gate: it references LLAPI and nothing
# else, so it fails the moment the low layer stops being self-sufficient.
#
# Every assembly is compiled from its OWN recorded response file. It briefly was not: while the
# LLAPI/HLAPI split was being made, Unity had no .rsp for the new assemblies and their flags were
# derived from the old combined one. That derivation silently supplied references the real asmdefs
# did not declare, and hid two failures that only appeared in the editor - NetShiftBenchmarks still
# naming the deleted BATTLEOVERRIDE.NetShift, and the LLAPI-only sample missing the Unity.Burst and
# unsafe-code settings the generated codecs need. Do not reintroduce a fallback: if an .rsp is
# missing, the right fix is to let Unity compile once, not to guess the flags.
set -u
# Resolve the repository from this script's own location, the way every script in scripts/ does.
#
# This was `cd /d/workspaces/NetShift`, an absolute path to one machine's checkout. It broke the
# moment the repository moved - and it would have been broken for every person who cloned this
# repository anywhere else, which is everyone. The failure was not subtle once the compiler guard
# below existed: it cd'd somewhere with no ProjectSettings, could not read the editor version, and
# refused. Before that guard it would have found no .rsp files and reported a wall of errors about
# a tree it was not even looking at.
cd "$(dirname "${BASH_SOURCE[0]}")" || exit 1
# Scratch is per-process. It used to be a fixed /d/tmp/nsverify, and since the first thing this
# does is rm -rf it, two concurrent runs (two agents, or a run started while another is finishing)
# deleted each other's source lists mid-flight and reported a wall of CS0006 that looked like a
# broken tree and was not.
OUT=/d/tmp/nsverify.$$; rm -rf $OUT; mkdir -p $OUT; WOUT="D:/tmp/nsverify.$$"
trap 'rm -rf "$OUT"' EXIT
DAG=Library/Bee/artifacts/1900b0aEDbg.dag
# The editor version comes from the PROJECT, not from a literal.
#
# This was hardcoded to 6000.3.19f1. When that editor was uninstalled the path stopped resolving,
# and `dotnet` answered every invocation with "Could not execute because the specified command or
# file was not found" - which contains no `error CS####`, so the counter in `mk` read 0, every
# assembly printed "0 error(s)", and the script reported ALL CLEAN having compiled nothing at all.
# The LLAPI/HLAPI boundary gate and the player `#else` branch, the two things this script exists
# for, passed for weeks without running.
#
# So: derive the version from ProjectVersion.txt, and REFUSE rather than proceed when the compiler
# is not there. A gate that cannot fail is worse than no gate, because it is believed.
#
# The related case is already loud and needs no guard: a Library/ recorded against a DIFFERENT
# editor than $CSC leaves 19f1-style paths in the .rsp reference lists, and those surface as
# `error CS0006: Metadata file ... could not be found`, which the counter does see.
UNITY_VERSION="$(sed -n 's/^m_EditorVersion: //p' ProjectSettings/ProjectVersion.txt | tr -d '\r')"
CSC="${UNITY_CSC:-C:/Program Files/Unity/Hub/Editor/$UNITY_VERSION/Editor/Data/DotNetSdkRoslyn/csc.dll}"
if [ ! -f "$CSC" ]; then
  echo "FAIL  no Roslyn compiler for Unity ${UNITY_VERSION:-<unreadable ProjectVersion.txt>} at:"
  echo "        $CSC"
  echo "      Install that editor version, or set UNITY_CSC to the csc.dll to compile with."
  echo "      Refusing to continue - without a compiler every assembly reports 0 errors."
  exit 1
fi
find Assets -name "*.asmdef" -exec dirname {} \; | sort > $OUT/asmdefdirs.txt
fail=0

# The combined BATTLEOVERRIDE.NetShift assembly no longer exists; an asmdef still naming it gets a
# reference Unity cannot resolve, and Unity refuses to compile the project at all. This script
# cannot catch that on its own - it derives flags from Unity's RECORDED response files and rewrites
# the old reference to the two new halves, so a stale asmdef compiles clean here and fails only in
# the editor. That is exactly how it slipped through once already, on NetShiftBenchmarks.
stale_asmdefs=$(grep -rl '"BATTLEOVERRIDE\.NetShift"' Assets --include=*.asmdef 2>/dev/null)
if [ -n "$stale_asmdefs" ]; then
  echo "STALE ASMDEF REFERENCE to the deleted BATTLEOVERRIDE.NetShift assembly:"
  echo "$stale_asmdefs" | sed 's/^/      /'
  echo "      Replace it with BATTLEOVERRIDE.NetShift.LLAPI and/or .HLAPI."
  fail=1
fi

LL=BATTLEOVERRIDE.NetShift.LLAPI
HL=BATTLEOVERRIDE.NetShift.HLAPI

mk() { # $1=assembly name  $2=quoted source list
  local name=$1 srcfile=$2
  if [ ! -f "$DAG/$name.rsp" ]; then
    printf "%-46s NO RECORDED .rsp - let Unity compile once, then re-run\n" "$name"
    fail=1; return
  fi
  # Project assembly references point at Unity's own build outputs; retarget the ones we rebuild
  # here so each assembly is checked against the sources on disk rather than Unity's last build.
  # '%' as the delimiter, not '|': the alternation below contains '|' and would end the s/// early.
  grep -vE '^"?Assets/' $DAG/$name.rsp | grep -vE '^-(out|refout):' \
    | sed -E "s%$DAG/(BATTLEOVERRIDE\.NetShift[A-Za-z.]*|Assembly-CSharp(-Editor)?)\.ref\.dll%$WOUT/\1.dll%" > $OUT/$name.rsp
  echo "-out:\"$WOUT/$name.dll\"" >> $OUT/$name.rsp
  cat $srcfile >> $OUT/$name.rsp
  local log=$OUT/$name.log
  dotnet "$CSC" @$OUT/$name.rsp > $log 2>&1
  # Anchored on the error code, not on ": error": a whole class of failure (CS0006 missing
  # metadata reference, bad response file) is printed with no file prefix at all, so the old
  # ': error' pattern counted it as zero and the assembly reported CLEAN while producing no dll.
  local n=$(grep -cE '\berror [A-Z]+[0-9]+' $log)
  printf "%-46s %s error(s)\n" "$name" "$n"
  if [ "$n" != "0" ]; then fail=1; grep -E '\berror [A-Z]+[0-9]+' $log | head -10; fi
}

# Assembly-CSharp: everything not under an asmdef and not in an Editor/ folder
find Assets -name "*.cs" | while read -r f; do
  s=0; case "$f" in */Editor/*) s=1;; esac
  [ $s -eq 0 ] && while read -r d; do case "$f" in "$d"/*) s=1; break;; esac; done < $OUT/asmdefdirs.txt
  [ $s -eq 0 ] && echo "\"$f\""
done > $OUT/acs.txt
# Assembly-CSharp-Editor: Editor/ folders not under an asmdef
find Assets -name "*.cs" | while read -r f; do
  case "$f" in */Editor/*) ;; *) continue;; esac
  s=0; while read -r d; do case "$f" in "$d"/*) s=1; break;; esac; done < $OUT/asmdefdirs.txt
  [ $s -eq 0 ] && echo "\"$f\""
done > $OUT/acse.txt

srcs() { find "$1" -name "*.cs" | sed 's|.*|"&"|'; }
srcs Assets/BATTLEOVERRIDE/NetShift/Runtime/LLAPI      > $OUT/llapi.txt
srcs Assets/BATTLEOVERRIDE/NetShift/Runtime/HLAPI      > $OUT/hlapi.txt
srcs Assets/BATTLEOVERRIDE/NetShift/Editor             > $OUT/editor.txt
srcs Assets/BATTLEOVERRIDE/NetShift/Samples/LLAPIOnly  > $OUT/sample.txt
find Assets/BATTLEOVERRIDE/NetShift/Samples/QuickStart -name "*.cs" -not -path "*/Editor/*" | sed "s|.*|\"&\"|" > $OUT/quickstart.txt
srcs Assets/BATTLEOVERRIDE/NetShift/Samples/QuickStart/Editor > $OUT/qseditor.txt
srcs Assets/BATTLEOVERRIDE/NetShift/Tests/Runtime      > $OUT/t1.txt
srcs Assets/BATTLEOVERRIDE/NetShift/Tests/Performance  > $OUT/t2.txt
srcs Assets/BATTLEOVERRIDE/NetShiftBenchmarks          > $OUT/t3.txt

# Dependency order: an assembly must be built before anything that references it.
#
# LLAPI goes first and its response file contains no HLAPI reference at all - that is the boundary
# gate. The LLAPI-only sample is the other half: its asmdef names LLAPI and nothing else, so it
# stops compiling the moment the low layer stops being self-sufficient.
mk $LL                                        $OUT/llapi.txt
mk $HL                                        $OUT/hlapi.txt
mk BATTLEOVERRIDE.NetShift.Samples.LLAPIOnly  $OUT/sample.txt
# The HLAPI QuickStart. scripts/quickstart_ratchet.sh gates its SIZE; this gates that it still
# compiles, because a line budget on a sample that no longer builds measures nothing.
mk BATTLEOVERRIDE.NetShift.Samples.QuickStart $OUT/quickstart.txt
mk BATTLEOVERRIDE.NetShift.Samples.QuickStart.Editor $OUT/qseditor.txt
mk BATTLEOVERRIDE.NetShift.Editor             $OUT/editor.txt
mk BATTLEOVERRIDE.NetShiftBenchmarks          $OUT/t3.txt
mk Assembly-CSharp                            $OUT/acs.txt
mk Assembly-CSharp-Editor                     $OUT/acse.txt
mk BATTLEOVERRIDE.NetShift.Tests              $OUT/t1.txt
mk BATTLEOVERRIDE.NetShift.PerformanceTests   $OUT/t2.txt

# Both runtime halves again with UNITY_EDITOR undefined, i.e. the #else DllImport branch that a
# shipped player actually compiles. Unity's recorded response files are all editor configurations,
# so without this the entire player code path goes unverified - which is how the library came to be
# unbuildable for a player on a single misplaced declaration, undetected.
player() { # $1=assembly name  $2=source list  $3...=extra refs
  local name=$1 srcfile=$2; shift 2
  grep -vE '^"?Assets/' $DAG/$name.rsp \
    | grep -vE '^-(out|refout):' \
    | grep -vE '^-define:UNITY_EDITOR' \
    | grep -vE 'UnityEditor' \
    | grep -vE "$DAG/BATTLEOVERRIDE\.NetShift[A-Za-z.]*\.ref\.dll" > $OUT/$name.player.rsp
  local extra
  for extra in "$@"; do echo "-r:\"$WOUT/$extra.Player.dll\"" >> $OUT/$name.player.rsp; done
  echo "-out:\"$WOUT/$name.Player.dll\"" >> $OUT/$name.player.rsp
  cat $srcfile >> $OUT/$name.player.rsp
  dotnet "$CSC" @$OUT/$name.player.rsp > $OUT/$name.player.log 2>&1
  local n=$(grep -cE '\berror [A-Z]+[0-9]+' $OUT/$name.player.log)
  printf "%-46s %s error(s)\n" "$name [player]" "$n"
  if [ "$n" != "0" ]; then fail=1; grep -E '\berror [A-Z]+[0-9]+' $OUT/$name.player.log | head -10; fi
}
player $LL $OUT/llapi.txt
player $HL $OUT/hlapi.txt $LL

[ $fail -eq 0 ] && echo "ALL CLEAN" || echo "FAILURES PRESENT"
exit $fail
