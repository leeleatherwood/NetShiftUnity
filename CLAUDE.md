# NetShift — working agreement

Server-authoritative netcode for Unity. This file is the durable one: read it before changing
anything here.

## What this repository is, and what it is not

**This repository is the Unity host binding** — `Assets/BATTLEOVERRIDE/NetShift/`, both LLAPI and
HLAPI, plus the Roslyn codec generator, the samples, the tests and the gates. It is **MPL-2.0**.

**The netcode engine itself is `netshift_core.dll`**, shipped here as a binary at
`Assets/Plugins/`. It is closed, source-available to customers, and developed in its own
repository. It owns transport, area-of-interest, snapshot packing and framing, the wire protocol,
lag-compensation history and rewind clamping, clock control, authority fencing, security filtering,
connect tokens and recording.

So the layer boundary and the licensing boundary are the same line, which is a convenient
coincidence rather than an accident: the part that has to stay open is engine glue, which anyone
porting to another engine rewrites anyway.

A consequence worth stating plainly: **a change that needs the core to change cannot be completed
in this repository alone.** Say so rather than working around it on the managed side — a
reimplementation in C# of something the core already owns is how a codebase ends up with two
implementations that diverge.

---

## Architecture

```
┌─────────────────────────────────────────────────────────┐
│  Your game                                              │
├─────────────────────────────────────────────────────────┤
│  HLAPI   NetShiftRunner, NetShiftPlayer, NetShiftPhysics│  ← convenience only
├─────────────────────────────────────────────────────────┤
│  LLAPI   peers, entities, prediction, spawning, codecs  │  ← every capability
├─────────────────────────────────────────────────────────┤
│  netshift_core.dll   transport, AOI, framing, lag-comp  │  ← engine-agnostic, closed
└─────────────────────────────────────────────────────────┘
```

### LLAPI and HLAPI are two assemblies, and the compiler enforces it

`BATTLEOVERRIDE.NetShift.LLAPI` and `BATTLEOVERRIDE.NetShift.HLAPI`, HLAPI referencing LLAPI and
never the reverse.

**LLAPI is complete and self-sufficient.** A game may ship on LLAPI alone and never touch HLAPI.
That is a product promise, not an internal layering preference.

LLAPI is *allowed* to be engine-specific — `NetShiftPeer` and `NetShiftEntity` being MonoBehaviours
is correct, not a leak. The engine-neutral layer is the core, not LLAPI.

**HLAPI contains no netcode logic.** Defaults, wiring, MonoBehaviour lifecycle and convenience
overloads only. If it needs to *compute* something, that computation belongs in LLAPI or the core,
and HLAPI calls it. The test is: **is this a capability?** If a game would have to reimplement it
to live without HLAPI, it is a capability and it goes in LLAPI.

The failure mode for a facade is accreting logic until it is a parallel implementation that
diverges. Two gates hold the line, and neither is honour-system:

- `Samples/LLAPIOnly` references LLAPI and nothing else, and does the whole flagship feature —
  server, client, spawn, server-authoritative movement, prediction, reconciliation. It stops
  compiling the moment a capability leaks upward. `verify_compile.sh` builds it.
- `scripts/quickstart_ratchet.sh` counts the HLAPI QuickStart's lines and fails when it grows. An
  ergonomics promise with no test decays one convenience overload at a time.

**Grep cannot see the whole boundary.** When the split was first made, source contained *zero*
LLAPI→HLAPI references and LLAPI still would not compile alone — the coupling was in *generated*
code, because the codec generator emitted a `using` for an HLAPI namespace into every assembly it
ran on. Compiling LLAPI in isolation is the only thing that finds that class of problem.

### Replicated state is POD, and that is load-bearing

Every state and input type is an unmanaged struct: no reference types, arrays, strings or nullable
references. This is not a limitation nobody got round to removing. It is what makes three separate
things work:

- the prediction ring indexes by `tick % capacity` into a `NativeArray<T>`, needing a fixed stride;
- change detection is a `memcmp` against the baseline, needing the value to *be* its bytes;
- the core is handed a pointer, a stride and a capacity and reads state history without knowing
  the type, needing a stable C layout.

Trading it away would cost rollback, delta compression and the native lag-compensation path.

---

## Standards

**Aim for the best option, not the best compromise.** If the right answer is a rewrite, say so and
cost it. Do not silently deliver the cheap version of a thing and describe it as the thing. Where
you *do* take a compromise, name it as one and say what the uncompromised version would have been.

**Greenfield: nothing is API-stable.** No customers, no releases. Do not write back-compat shims,
deprecation paths, migration helpers or obsolete markers. Delete the old thing.

*This does not license deleting runtime version gating.* `AuthMessage.ClientVersion`, the prefab
manifest hash, the ABI version check and the artifact stamps are features — each exists because a
mismatched pair otherwise fails silently. The test: does it stop a mismatched counterpart **at
runtime** (keep), or stop a **source API** from changing (delete)?

**Tests must be able to fail.**

- Assert computed values, not "did not throw" or "returned non-null".
- Where a suite could pass vacuously, add a guard test that fails if it does. See
  `Simulator_ActuallyDelaysAndDrops` and `AssertScenarioIsNotVacuous`.
- Never tune a bound until it passes. Fix the cause, or leave the measurement visible and say it
  disagrees with the design.

**Measure; do not assume.** Attribute a win to the change that produced it. "Made it faster" is not
a result. Profile before acting on a hypothesis, including one handed to you in a brief.

**Verify premises.** When a task rests on an assumption, check it before building on it.

**Report what you did not do.** Partial work honestly labelled is useful. Partial work described as
complete is not.

---

## Workflow

Gates that must stay green:

```bash
./scripts/quickstart_ratchet.sh      # QuickStart line budget — may shrink, never grow
./scripts/artifact_stamp.sh check all
./scripts/docs_sync.sh --check       # published numbers match their sources
./verify_compile.sh
./scripts/playmode_gate.sh check
```

`artifact_stamp.sh` checks the two committed binaries with **deliberately different strength** —
the generator against its sources, the native DLL against its own bytes. Read that script's header
before trusting either; conflating them is how a weak gate gets mistaken for a strong one.

### Test the smallest thing that proves the point

| Command | Cost |
|---|---|
| `playmode_gate.sh run` (both assemblies) | ~11 min |
| `playmode_gate.sh iterate <assembly>` | ~2–3 min |
| `playmode_gate.sh iterate <assembly> '<Namespace.Class>'` | ~90 s |

`iterate` deliberately writes no receipt — **only a full `run` can produce one**, because a receipt
greened by a filtered run would be worse than no gate. The full run is for *sealing*, at the very
end, once. It is never the right way to check whether an edit worked.

**Use the smallest N that demonstrates the property.** A correctness bug at 5,000 entities
reproduces at 50; a serialization mismatch at 100 clients reproduces at 2. Large-N runs exist to
measure *scaling*, which is the one property that genuinely needs them.

Unity has a ~60–90 s floor per invocation regardless of filter, so the win from narrowing bottoms
out there.

**After a generator change:** rebuild **Release**, deploy, then `artifact_stamp.sh stamp generator`.
A Debug build of it has shipped before; the stamp gate exists because of it.

---

## Traps that have cost days

- **Component order:** attach `NetShiftEntity` before `NetShiftPredictedBehaviour` — `Awake` runs
  synchronously inside `AddComponent`, and the behaviour resolves `Identity` from the entity.
- **Interpolation cannot be driven by a synchronous `PlaybackTick` loop.** It runs in `Update()`
  against `Time.deltaTime` while its target advances per tick. Use `PumpFrames`.
- **Batchmode Unity rewrites tracked `ProjectSettings/*.asset` and benchmark `*.unity`.**
  `git checkout --` them after a run.
- **A connection id is not an array index.** `MultiplexTransport` packs the backend index into the
  top 8 bits, so the first connection on backend 1 is id 16,777,216. Anything that indexes
  per-connection storage directly by id silently drops every peer above backend 0. Assume the same
  about any other id-as-index.
- **Timing numbers are only meaningful on an idle machine.** Byte and allocation metrics are safe
  at any time; wall-clock ones are not. Never resolve a red timing ratchet by re-baselining on a
  loaded machine — that launders load into the baseline permanently.
- **A test that cannot vary with its own parameter is measuring nothing.** Check that a
  parameterised measurement actually moves when you move the parameter.
