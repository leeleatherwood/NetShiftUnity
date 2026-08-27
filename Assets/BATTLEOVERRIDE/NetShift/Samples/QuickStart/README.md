# NetShift QuickStart

Server-authoritative movement with client-side prediction and reconciliation, in **77 lines** across
two files. `scripts/quickstart_ratchet.sh` fails the build if that number grows.

## Run it

**NetShift → Samples → Build QuickStart Scene**, then open `QuickStart.unity` and press Play.

That menu item generates the player prefab, registers it in the prefab database, stamps its network
id, and builds a scene wired to a `NetShiftRunner` over `MemoryTransport` — the parts that are
inspector work rather than code. WASD moves, Space jumps.

## What's here

| File | What it does |
|---|---|
| `QuickStartCharacter.cs` | The movement model. Three overrides: `ExecuteInput`, `CaptureState`, `RestoreState`. |
| `QuickStartGame.cs` | Starts the host and samples input once per tick. |
| `Editor/QuickStartSceneBuilder.cs` | Generates the scene and prefab. Not part of the line count — you never write this. |

Neither script defines a state or input struct: they use `NetShiftCharacterInput` and
`NetShiftCharacterState` from LLAPI, which cover position/rotation/velocity/grounded and a
move/look/buttons input. Write your own when you need a field they don't have.

## The idea

`ExecuteInput` is the whole movement model, and it runs in three places:

- on the **client**, the instant input is sampled — this is the prediction, so the character responds
  with no network delay;
- on the **server**, when that input arrives — this is the authority, and it is what actually counts;
- on the **client again**, replaying every tick after a correction — this is the rollback.

Writing it once is what makes those three agree. `isResimulation` is true only in the third case, so
one-shot effects (sounds, muzzle flashes, damage numbers) can be skipped while re-running history.

`CaptureState` and `RestoreState` must be exact inverses. Rollback rewinds *through* `RestoreState`,
so anything `CaptureState` forgets is silently not rewound — which is why the sample carries vertical
speed in state even though it looks derivable.

`NeedsReconciliation` decides when a disagreement is worth replaying. Returning `true`
unconditionally (the base default) replays every tick; returning `false` never corrects at all.

`SampleContractTests` in the test assembly drives this exact class and asserts all four of those
properties, so the sample is checked for behaviour and not just for compiling at the right length.
