# Quick start

Server-authoritative movement with prediction and reconciliation. Two files, and neither of them
defines a state or input struct.

## Set the scene up

**NetShift → Samples → Build QuickStart Scene**, then open `QuickStart.unity` and press Play. WASD
moves, Space jumps.

That menu item does the parts that are inspector work rather than code: it builds the player prefab,
registers it in the prefab database, stamps its network id, and wires a scene with a `NetShiftRunner`
over `MemoryTransport`. None of that is counted in the line budget, and none of it is counted for the
competitors in the [comparison](index.md#how-it-compares) either.

!!! note "Why the scene is generated instead of committed"
    A `.unity` file is opaque YAML full of GUIDs. You cannot tell from a diff what changed, it breaks
    silently when a component is renamed, and batchmode Unity rewrites it. Generating it from
    readable code means re-running the menu item after a rename *fixes* the scene instead of leaving
    a broken reference.

## The character

```csharp title="QuickStartCharacter.cs"
--8<-- "Assets/BATTLEOVERRIDE/NetShift/Samples/QuickStart/QuickStartCharacter.cs"
```

Three overrides carry the whole thing.

`ExecuteInput` is the movement model, and it is the only place movement is written. It runs on the
client the instant input is sampled, on the server when that input arrives, and on the client again
for every tick replayed after a correction. Writing it once is what makes those three agree —
see [how prediction works](prediction.md).

`CaptureState` and `RestoreState` must be exact inverses. Rollback rewinds *through* `RestoreState`,
so anything `CaptureState` forgets is silently not rewound. That is why vertical speed is carried in
state even though it looks like something you could recompute: after a correction, a character whose
fall speed was not restored falls at the wrong rate.

`NeedsReconciliation` decides when a disagreement is worth replaying. The base class returns `true`
unconditionally, which replays every tick; returning `false` never corrects at all and looks perfect
on a LAN.

## Starting it, and feeding it input

```csharp title="QuickStartGame.cs"
--8<-- "Assets/BATTLEOVERRIDE/NetShift/Samples/QuickStart/QuickStartGame.cs"
```

`StartHost` runs a server and a client in one process, which is what the sample scene does. A
dedicated server calls `StartServer`; the machines connecting to it call `StartClient`. Nothing else
in either file changes.

`OnProvideInput` fires once per client tick. Whatever is added there is predicted locally *and* sent
to the server to be executed authoritatively — the same struct through the same code path.

## What you did not have to write

No state struct, no input struct, no serialization, no interpolation, no rollback loop.

The sample uses `NetShiftCharacterInput` and `NetShiftCharacterState`, which ship with the library and
cover the common case: a move axis, a look axis, sixteen buttons, and position/rotation/velocity/
grounded. Write your own the moment you need a field they do not have — see
[state and input](state-and-input.md). Nothing here is special-cased by the framework; the defaults
are ordinary types you could have written.

## Is it actually working?

Prediction is easy to fake. A sample that compiles at the right length and mispredicts is worse than
no sample, because it is the first thing you copy.

`SampleContractTests` in the test assembly references this sample and drives this exact class,
asserting that `ExecuteInput` moves the character, that it is deterministic so replay agrees with the
server, that `RestoreState` exactly inverts `CaptureState` including vertical speed, and that
`NeedsReconciliation` discriminates instead of always agreeing. The suite is mutation-tested: gutting
`ExecuteInput` fails it.

## Next

- [How prediction works](prediction.md) — the tick, in order.
- [State and input](state-and-input.md) — writing your own POD types when the defaults run out.
