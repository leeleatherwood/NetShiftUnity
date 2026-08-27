# State and input

Replicated types in NetShift are plain unmanaged structs. This page is what that requires, why the
requirement is not going away, and what ships so you can put it off.

## Start by not writing one

`NetShiftCharacterInput` and `NetShiftCharacterState` cover the common case:

```csharp title="NetShiftCharacterData.cs"
--8<-- "Assets/BATTLEOVERRIDE/NetShift/Runtime/LLAPI/Prediction/NetShiftCharacterData.cs"
```

Both live in LLAPI, so a game that never touches HLAPI gets them too. They are ordinary types with no
special-casing — read them as a worked example of everything below.

## The POD requirement

Every state and input type must be an unmanaged struct: no reference types, no arrays, no strings, no
nullable references.

This is not a limitation anyone forgot to remove. It is what makes three separate things work:

- **The prediction ring** indexes by `tick % capacity` into a `NativeArray<T>`. That needs a fixed
  stride.
- **Change detection** is a `memcmp` between the current state and the baseline. That needs the value
  to *be* its bytes.
- **The Rust core** is handed a pointer, a stride and a capacity, and reads state history without
  knowing anything about the type. That needs a stable C layout.

Trading it away would cost rollback, delta compression and the native lag-compensation path. It stays.

## Writing your own

Implement `IStateData` (a `uint Tick`) or `IInputData` (a `uint Tick` and a `bool IsExtrapolated`).
The generator finds the type and emits its codec; you write no serialization.

### Bools need `MarshalAs`

A C# `bool` is four bytes in a marshalled struct and one byte to the Rust core. The generator refuses
to emit a codec without an explicit width rather than let the two layouts disagree silently:

```csharp
[field: MarshalAs(UnmanagedType.U1)]
public bool IsGrounded { get; set; }   // auto-property

[MarshalAs(UnmanagedType.U1)]
public bool Jump;                       // field
```

Miss it and you get diagnostic `NSG001` at compile time, naming the member.

If you find yourself writing that attribute more than about three times, use a bitmask instead — which
is exactly why `NetShiftCharacterInput` carries sixteen buttons in one `ushort` and pays the ceremony
once.

### Implement `INetShiftTransformState` if you want to be shot at

Lag compensation rewinds an entity by reading a historical position and rotation through
`INetShiftTransformState`. A state type that does not implement it **cannot be rewound**, and hit
validation skips that entity silently. If the thing is a target, implement it.

### Interpolation is opt-in, per field

Mark a field `[NetShiftInterpolate]` and remote copies blend it between snapshots. Everything else
steps: it holds the older value for the whole interval and takes the newer one at the far end.

Opt-in because blending is only correct for quantities continuous in time. Lerping a health total, an
ammo count, an enum or a bool produces values the server never authored — half-open doors, 87.5
rounds, an animation state midway between two states. The compiler cannot tell which of your floats
are positions and which are cooldown timers, so it blends nothing until you say.

A struct where no field opts in gets no interpolator at all and its remote state is applied straight
from the newest snapshot.

## Your assembly needs three things

Because the generator emits `[BurstCompile]` and `unsafe` code into whatever assembly declares the
type, an `.asmdef` containing a state or input struct needs:

- a reference to `Unity.Burst`
- a reference to `Unity.Collections`
- `"allowUnsafeCode": true`

Omit them and the failure surfaces as errors inside generated code, which is a confusing place to
land. The quick start's assembly definition is the smallest correct example.

## Keep it small

Every field is bytes on the wire, per entity, per snapshot. The delta path only sends what changed, so
a large mostly-static struct is cheaper than it looks — but a large *churning* struct is not.

Server-only values do not belong in replicated state at all.
