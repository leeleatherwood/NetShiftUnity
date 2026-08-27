# How prediction works

The one thing worth understanding before writing a character. Everything else in NetShift is
plumbing you can ignore; this you cannot.

## The problem

The server has to be the authority, or players cheat. But if the client waits for the server before
moving, every input costs a round trip and the game feels dead at 60 ms, never mind 150.

So the client moves *immediately*, on the assumption that the server will agree. Usually it does.
When it does not — someone shoved you, you clipped a wall, a packet was lost — the client has already
drawn several frames of a future that is now wrong, and has to be corrected without the player seeing
a teleport.

## The three runs of `ExecuteInput`

This is the part people get wrong, and it is why the method has an `isResimulation` parameter.

1. **Predict.** The client samples input for tick *N*, runs `ExecuteInput`, and draws the result
   right now. `isResimulation` is `false`.
2. **Authorise.** That input reaches the server, which runs the *same* `ExecuteInput` on the
   authoritative copy at its own tick *N*. `isResimulation` is `false`. This result is the truth.
3. **Replay.** The server's state for tick *N* comes back. If it disagrees with what the client
   predicted, the client rewinds to the server's state and re-runs `ExecuteInput` for every tick from
   *N+1* to now — because those later ticks were predicted on top of a wrong answer.
   `isResimulation` is `true`.

Run three is why `ExecuteInput` must be **deterministic**: the same input from the same state must
produce the same result, every time. If it does not, the client's replay lands somewhere the server
never was, and it corrects again next tick, and again — which the player experiences as rubber-banding
that no amount of bandwidth fixes.

!!! warning "What `isResimulation` is for"
    Only one thing: suppressing effects. Sounds, muzzle flashes, particles, damage numbers. Replay
    re-runs history, and history already made those noises. It is **not** a hook for changing the
    movement — movement that differs between the two is precisely the non-determinism above.

## What has to be in state

`CaptureState` must capture everything `ExecuteInput` reads that is not in the input.

That is the entire rule, and it is easy to violate by accident. Position and rotation are obvious.
Vertical speed is the one people miss: it lives in a field, it is not visible on the transform, and
`ExecuteInput` reads it every tick to apply gravity. Leave it out and rollback restores a character
that is in the right place falling at the wrong rate.

`RestoreState` is the exact inverse. Rollback rewinds *through* it, so anything `CaptureState`
skipped is not rewound.

## When rollback happens

```
client tick   ... 40  41  42  43  44  45  ← now
server says       ✓                          tick 40 authoritative state arrives
                  │
                  └─ NeedsReconciliation(predicted[40], server[40])?
                        no  → nothing happens, this is the common case
                        yes → RestoreState(server[40])
                              ExecuteInput(input[41], isResimulation: true)
                              ExecuteInput(input[42], isResimulation: true)
                              ...through 45
```

`NeedsReconciliation` is a threshold, not a bool you can leave at its default. Returning `true`
always replays every tick of history on every snapshot — correct, and expensive. Returning `false`
never corrects, which is invisible on a LAN and desyncs the moment there is real latency.

The replay window is bounded in real seconds, not ticks, so a project running at 20 Hz does not
silently get five times as much replay per frame as one at 60 Hz.

## Lag compensation is the other half

Prediction makes *your* character feel instant. Lag compensation makes *your shots* land where you
aimed.

When you fire, you are aiming at where the other player was on your screen — which is where they
were some tens of milliseconds ago, because their position reached you over a network. The server
rewinds their hitboxes to that moment before testing the hit, using the same interpolation the client
used to draw them.

That last clause matters: if the server rewound along a different curve than the client rendered, the
two would disagree by a fixed amount that does not shrink as tick rate rises. The interpolation ladder
— hold, linear, Catmull-Rom depending on how many snapshots bracket the moment — is specified once
and both sides run it.

`NetShiftPhysics.Raycast` resolves the right historical tick for whoever is shooting. You call it
like `Physics.Raycast`.

## Things that will bite you

- **Non-determinism from `Time.deltaTime`.** Use the tick delta. Replay runs several ticks inside one
  frame; a frame delta integrates all of them at the wrong rate.
- **Non-determinism from `Random`.** Seed it from the tick, or keep it out of `ExecuteInput`.
- **Reading another entity's live transform.** During replay, that entity is not rewound with you.
- **Physics that the isolated scene does not step.** Immediate-mode movement (`CharacterController.Move`)
  resolves against the default scene and is fine. Rigidbody-driven prediction needs the isolated
  physics scene turned on, so replay actually integrates it.
