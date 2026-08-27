# Architecture

Three pieces, and a rule about which one owns what.

```
┌─────────────────────────────────────────────────────────┐
│  Your game                                              │
├─────────────────────────────────────────────────────────┤
│  HLAPI   NetShiftRunner, NetShiftPlayer, NetShiftPhysics│  ← convenience only
├─────────────────────────────────────────────────────────┤
│  LLAPI   peers, entities, prediction, spawning, codecs  │  ← every capability
├─────────────────────────────────────────────────────────┤
│  Rust core   transport, AOI, framing, lag-comp history  │  ← engine-agnostic
└─────────────────────────────────────────────────────────┘
```

## The core is engine-agnostic

The Rust core deals in ticks, seconds, ids and plain numbers. No engine types, no frame semantics,
no assumptions about a fixed timestep. A port to Godot or Unreal is a new LLAPI and HLAPI against an
**unchanged** core.

That is also the licensing boundary, which is a convenient coincidence rather than an accident: "is
this engine-agnostic?" and "is this the protectable part?" turn out to be the same question. The part
that must stay open is engine glue, which a competitor on another engine would rewrite anyway.

## LLAPI is complete on its own

**A game can ship on LLAPI and never touch HLAPI.** That is a product promise, not an internal
layering preference — if you have your own architecture, you should not have to fight a framework to
use this.

LLAPI is deliberately engine-*specific*. `NetShiftPeer` and `NetShiftEntity` are MonoBehaviours, and
that is correct: LLAPI is the Unity binding. The engine-neutral layer is the Rust core, not LLAPI.

See [without HLAPI](llapi-only.md) for what that looks like in practice.

## HLAPI adds no capability

HLAPI's entire job is removing keystrokes. It contains defaults, wiring, MonoBehaviour lifecycle and
convenience overloads. If something needs to *compute*, that computation belongs in LLAPI or the core,
and HLAPI calls it.

The test: **would a game have to reimplement this to live without HLAPI?** If yes, it is a capability
and it belongs in LLAPI.

By that test HLAPI is four files:

| File | What it is |
|---|---|
| `NetShiftRunner` | Drops on a GameObject, translates inspector fields into configs, starts peers |
| `NetShiftPlayer<TInput,TState>` | Possession routing on top of `GrantControl` |
| `NetShiftPhysics` | Default-resolving wrappers over the lag-compensated rewinder |
| `NetShiftHostVisualCuller` | Hides the server's copy of your character in host mode |

Lag compensation itself is reachable from LLAPI alone; `NetShiftPhysics` only picks the tick for you.

## Two gates hold the line

A layering rule that is only written down decays. Both halves of this one are machine-checked:

- **`Samples/LLAPIOnly`** is an assembly that references LLAPI and nothing else, and does the entire
  flagship feature — server, client, spawn, server-authoritative movement, prediction,
  reconciliation. It stops compiling the moment a capability leaks upward into the facade.
- **`scripts/quickstart_ratchet.sh`** counts the HLAPI quick start and fails if it grows. An
  ergonomics promise with no test decays one convenience overload at a time, and nobody notices until
  a competitor's tutorial is shorter.

!!! note "Grep cannot see the whole boundary"
    When the two assemblies were first split, source contained *zero* LLAPI→HLAPI references — and
    LLAPI still would not compile alone. The coupling was in **generated** code: the codec generator
    emitted a `using` for an HLAPI namespace into every assembly it ran on, LLAPI included. Compiling
    the low layer in isolation is the only thing that finds that class of problem.

## The generated codec layer

Replicated types are plain unmanaged structs. A Roslyn generator emits a bit-packed serializer,
deserializer, delta writer and interpolator per type, Burst-compiled, and registers them at startup.

You never write serialization. You do have to keep the struct POD — see
[state and input](state-and-input.md) for what that requires and why the requirement is not going
away.
