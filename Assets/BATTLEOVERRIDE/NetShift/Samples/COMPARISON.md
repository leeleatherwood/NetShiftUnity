# Getting-started line counts

The claim this table exists to support:

> **Server-authoritative movement with client-side prediction and lag compensation, in under 100
> lines.**

`scripts/quickstart_ratchet.sh` enforces the NetShift half on every run. `scripts/comparison_measure.sh`
regenerates the competitor half from their own repositories, pinned to a commit SHA, using the same
counting rule. Both numbers below are reproducible; neither is transcribed by hand.

---

## The table

| Framework | Version | Lines | Scope note |
|---|---|---:|---|
| **NetShift (HLAPI QuickStart)** | this repo | **77** | `Samples/QuickStart/`. Prediction + reconciliation + lag compensation. |
| NetShift (LLAPI only, no facade) | this repo | 132 | `Samples/LLAPIOnly/`. Same capability without the convenience layer. |
| FishNet | main @ de19b5d | 213 | `Demos/Prediction/CharacterController/Scripts/CharacterControllerPrediction.cs`. Closest true like-for-like: first-party prediction, character movement. Excluded `MovingPlatform.cs` and `StaminaCanvas.cs` from the same demo as out of scope. |
| Mirror | master @ ef348d3 | 131 | `Examples/BilliardsPredicted/`. **Not like-for-like:** Mirror ships no character-movement prediction, so its nearest predicted sample is rigidbody billiards. |
| Unity NGO | develop-2.0.0 @ b998fc0 | 266 | `Examples/CharacterControllerMovingBodies/.../MoverScriptNoRigidbody.cs`. **Not like-for-like:** NGO ships no client-side prediction with reconciliation; this is owner-authoritative movement. Excluded five sibling files. |
| Photon Fusion | — | NOT MEASURED | SDK is account-gated with no public source repository, so nothing can be pinned or reproduced. Needs a sample written against an installed SDK. |

Regenerate with `scripts/comparison_measure.sh`.

---

## How to read this, and how not to

**The honest headline is the FishNet row: 77 against 213.** FishNet is the only competitor here that
ships first-party client-side prediction for character movement, so it is the only row doing the same
task. That is the comparison to make in public, and it is a good one.

**Do not quote Mirror's 131 as "Mirror is nearly as concise".** It is measuring predicted rigidbody
billiards, because Mirror has no character-movement prediction sample to measure. The number is small
because the task is smaller, not because the API is tighter. Quoting it as a like comparison is the
kind of claim that gets a project's whole benchmark page dismissed.

**Do not quote NGO's 266 as "3.5× more code".** NGO's sample is not doing prediction and
reconciliation at all — it is owner-authoritative movement. The right claim against NGO is not "more
lines", it is "NGO does not offer this feature", which is stronger and is not a line count.

**Fusion is the row that matters most and is missing.** Fusion's `FixedUpdateNetwork` plus
`NetworkCharacterController` is genuinely terse and is the most likely to beat NetShift on raw count.
Leaving it out makes this table look better than reality. Get it measured before any of this is used
as marketing.

---

## Method

One rule, applied identically to every framework. It is implemented once, in
`scripts/comparison_measure.sh`, and is the same awk `scripts/quickstart_ratchet.sh` uses.

1. **Count the sample's own `.cs` files.** Non-blank, non-comment lines; block comments excluded
   whole.
2. **Do not count inspector work.** Components dropped on a GameObject, prefab wiring, scene setup
   and `.asmdef` files are excluded for everyone. NetShift gains from this rule in places and loses
   in others (its prefab database needs an editor scan; Mirror's `NetworkManager` needs none), and
   pricing GUI clicks in "lines" is where a comparison stops being defensible.
3. **Scope is fixed by capability, not by file.** Start a server, connect a client, spawn a
   player-controlled character, move it server-authoritatively with client-side prediction and
   reconciliation. Anything a sample does beyond that is excluded and named in the table.
4. **Pin to a commit.** Netcode APIs churn; a count without a SHA is not reproducible.

Rule 3 decides the answer and is the one an opponent will attack, so every exclusion is named in the
table rather than left implicit. Where a framework cannot do the task at all, that is recorded as a
capability gap rather than smuggled into a line count.
