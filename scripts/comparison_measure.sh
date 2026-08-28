#!/usr/bin/env bash
# Measures the getting-started line count for NetShift and for each competitor's official sample,
# using ONE counting rule for all of them, against sources pinned to a commit SHA.
#
# This exists because a competitor comparison is a marketing asset, and a marketing number that
# cannot be reproduced by the reader is worse than no number: the first person who checks it and
# gets a different answer discredits everything next to it. So:
#
#   - Competitor sources are fetched from their own public repositories, pinned to a SHA, not
#     transcribed from documentation. Doc snippets are abridged for readability and measuring one
#     against a complete sample flatters us.
#   - The counting rule is the same awk used by scripts/quickstart_ratchet.sh: non-blank,
#     non-comment lines, block comments excluded whole.
#   - Which files count is a judgment call - see SCOPE below - and it is recorded per framework in
#     the output rather than buried, because that judgment is what an opponent will attack.
#
# Output goes to stdout as a markdown table. Run it, read the notes, and paste into
# Assets/BATTLEOVERRIDE/NetShift/Samples/COMPARISON.md.
#
# Requires network access. Usage: scripts/comparison_measure.sh
set -uo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

# The shared counting rule. Identical to quickstart_ratchet.sh - if you change one, change both.
count_lines() {
  awk '
    { line = $0 }
    inblock { if (match(line, /\*\//)) { line = substr(line, RSTART + RLENGTH); inblock = 0 } else { next } }
    { sub(/\/\/.*$/, "", line) }
    { if (match(line, /\/\*/)) { line = substr(line, 1, RSTART - 1); inblock = 1 } }
    { gsub(/^[ \t]+|[ \t]+$/, "", line) }
    line != "" { n++ }
    END { print n + 0 }
  ' "$@"
}

fetch() { # $1=url  $2=dest ; prints "" on success, "MISSING" on failure
  local code
  code="$(curl -sS -m 60 -o "$2" -w '%{http_code}' "$1" 2>/dev/null)"
  [ "$code" = "200" ] || echo "MISSING"
}

# --- pinned sources -----------------------------------------------------------------------------
# SCOPE (applied identically to every row): count only what implements "start a server, connect a
# client, spawn a player-controlled character, move it server-authoritatively with client-side
# prediction and reconciliation". Files in the same sample that do anything else - moving platforms,
# stamina HUDs, camera rigs, colour randomisation - are excluded and named in the notes.

FISHNET_SHA="de19b5d66459f60400ffd0edc443c4da173a01e7"
MIRROR_SHA="ef348d383f58d3e25ef20df6cd6e2a9650cf1e22"
NGO_SHA="b998fc0a3b1c8470b4a41db46e736e70cdcad6d3"

fishnet_base="https://raw.githubusercontent.com/FirstGearGames/FishNet/$FISHNET_SHA"
mirror_base="https://raw.githubusercontent.com/MirrorNetworking/Mirror/$MIRROR_SHA"
ngo_base="https://raw.githubusercontent.com/Unity-Technologies/com.unity.netcode.gameobjects/$NGO_SHA"

declare -a ROWS=()

measure() { # $1=label  $2=version/ref  $3=note  $4...=urls
  local label="$1" ver="$2" note="$3"; shift 3
  local dir="$WORK/$(echo "$label" | tr -d ' /')"; mkdir -p "$dir"
  local files=() miss=""
  local i=0
  for url in "$@"; do
    i=$((i+1))
    local dest="$dir/f$i.cs"
    if [ -n "$(fetch "$url" "$dest")" ]; then miss="yes"; else files+=("$dest"); fi
  done
  if [ -n "$miss" ] || [ ${#files[@]} -eq 0 ]; then
    ROWS+=("| $label | $ver | FETCH FAILED | $note |")
    return
  fi
  ROWS+=("| $label | $ver | $(count_lines "${files[@]}") | $note |")
}

echo "Measuring. This fetches from three public repositories; it needs network access." >&2

# NetShift: measured locally, not fetched.
#
# `-not -path '*/Editor/*'` is load-bearing and matches scripts/quickstart_ratchet.sh, which this
# table claims below to share a rule with. It did not: the ratchet excludes Editor tooling and this
# did not, so QuickStart was published as 156 lines while the gated number was 77 - the difference
# being QuickStartSceneBuilder.cs, a 119-line editor menu item that builds the sample scene and
# that no user writes or reads.
#
# It made NetShift look WORSE than it is (156 against FishNet's 213 rather than 77), which is the
# less important half. The real problem was that the comparison stopped being like-for-like while
# still asserting it was: every competitor row is hand-curated down to gameplay code - the FishNet
# row explicitly drops MovingPlatform.cs and StaminaCanvas.cs - so counting our own editor tooling
# compared two different things and invited exactly the debunk this table exists to pre-empt.
ns_qs="$(count_lines $(find Assets/BATTLEOVERRIDE/NetShift/Samples/QuickStart -name '*.cs' -not -path '*/Editor/*'))"
ns_ll="$(count_lines $(find Assets/BATTLEOVERRIDE/NetShift/Samples/LLAPIOnly -name '*.cs' -not -path '*/Editor/*'))"
ROWS+=("| **NetShift (HLAPI QuickStart)** | this repo | **$ns_qs** | \`Samples/QuickStart/\`. Prediction + reconciliation + lag compensation. |")
ROWS+=("| NetShift (LLAPI only, no facade) | this repo | $ns_ll | \`Samples/LLAPIOnly/\`. Same capability without the convenience layer. |")

measure "FishNet" "main @ ${FISHNET_SHA:0:7}" \
  "\`Demos/Prediction/CharacterController/Scripts/CharacterControllerPrediction.cs\`. Closest true like-for-like: first-party prediction, character movement. Excluded \`MovingPlatform.cs\` and \`StaminaCanvas.cs\` from the same demo as out of scope." \
  "$fishnet_base/Assets/FishNet/Demos/Prediction/CharacterController/Scripts/CharacterControllerPrediction.cs"

measure "Mirror" "master @ ${MIRROR_SHA:0:7}" \
  "\`Examples/BilliardsPredicted/\`. NOT like-for-like: Mirror ships no character-movement prediction, so its nearest predicted sample is rigidbody billiards. Treat as an upper bound on 'what predicted code looks like in Mirror', not as the same task." \
  "$mirror_base/Assets/Mirror/Examples/BilliardsPredicted/Player/PlayerPredicted.cs" \
  "$mirror_base/Assets/Mirror/Examples/BilliardsPredicted/Ball/WhiteBallPredicted.cs"

measure "Unity NGO" "develop-2.0.0 @ ${NGO_SHA:0:7}" \
  "\`Examples/CharacterControllerMovingBodies/.../MoverScriptNoRigidbody.cs\`. NOT like-for-like: NGO ships no client-side prediction with reconciliation, so this is owner-authoritative movement. Excluded \`RotatingBodyLogic.cs\`, \`TriggerPush.cs\`, \`PlayerColor.cs\`, \`ServerHostClientText.cs\`, \`ExtendedNetworkManager.cs\`." \
  "$ngo_base/Examples/CharacterControllerMovingBodies/Assets/Scripts/MoverScriptNoRigidbody.cs"

ROWS+=("| Photon Fusion | — | NOT MEASURED | SDK is account-gated and has no public source repository, so nothing can be pinned or reproduced. Needs a manual sample written against an installed SDK. |")

echo
echo "| Framework | Version | Lines | Scope note |"
echo "|---|---|---:|---|"
printf '%s\n' "${ROWS[@]}"
echo
echo "Counted with the rule in scripts/comparison_measure.sh (= scripts/quickstart_ratchet.sh)."
echo "Rows marked NOT like-for-like are doing a DIFFERENT task; do not quote them as a like comparison."
