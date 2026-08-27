# NetShift

Server-authoritative netcode for Unity, with client-side prediction, rollback and lag compensation.

A Rust core owns transport, area-of-interest, snapshot framing and lag-compensation history. A C#
runtime owns the tick loop, prediction, rollback and entity lifecycle. A Roslyn generator emits
per-type Burst codecs so replicated state is bit-packed without hand-written serialization.

---

## The claim

> **Server-authoritative movement with client-side prediction and lag compensation, in under 100
> lines.**

Not "hello world in 100 lines" — everyone has that. This is the hard version: the server is the
authority, the client predicts ahead so input feels instant, mispredictions roll back and replay, and
the server rewinds hitboxes to what the shooter actually saw.

--8<-- "Documentation/content/_generated/quickstart_size.md"

That is the whole gameplay side of the [quick start](quickstart.md). It is not an excerpt — this
site transcludes the real file, and CI fails if it grows.

---

## How the claim is kept honest

Every number on this site is produced by a script in the repository, not typed into a page:

| Claim | Enforced by |
|---|---|
| The quick start is under 100 lines | `scripts/quickstart_ratchet.sh` — fails the build if it grows |
| The quick start compiles | `verify_compile.sh` — builds it as a real assembly |
| The quick start *works* | `SampleContractTests` — drives the shipped class and asserts prediction holds |
| A game can ship without the high-level API | `Samples/LLAPIOnly` compiles against LLAPI and nothing else |
| The comparison table below | `scripts/comparison_measure.sh` — fetches competitors' own samples, pinned to a commit |

Code shown here is included from the files those gates cover. If a sample is renamed or deleted, this
site fails to build rather than quietly showing something that no longer exists.

---

## How it compares

--8<-- "Documentation/content/_generated/comparison.md"

Read the caveats. Two of those rows are **not** doing the same task, and the table says so rather
than letting a small number imply a fair fight.

---

## Where to start

- **[Quick start](quickstart.md)** — the 77 lines, explained.
- **[How prediction works](prediction.md)** — what actually happens across a tick, and why
  `ExecuteInput` runs three times.
- **[Architecture](architecture.md)** — the LLAPI/HLAPI split, and what belongs where.
- **[Without HLAPI](llapi-only.md)** — shipping on the low-level API alone.

## Licensing

The Unity runtime — `Assets/BATTLEOVERRIDE/NetShift/`, both LLAPI and HLAPI — is **MPL-2.0**. The
Rust core is closed, source-available to customers. A port to another engine is a new LLAPI and HLAPI
against an unchanged core.
