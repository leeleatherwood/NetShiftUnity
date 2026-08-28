# NetShift for Unity

![Unity](https://img.shields.io/badge/Unity-6000.3%2B-black?style=flat-square&logo=unity)
![License](https://img.shields.io/badge/runtime-MPL--2.0-blue.svg?style=flat-square)
![Status](https://img.shields.io/badge/status-Alpha-orange?style=flat-square)

**Server-authoritative, state-based netcode for Unity, with client-side prediction, rollback
reconciliation and lag compensation.**

The server replicates delta-compressed snapshots of the world against a baseline each client has
acknowledged — the model Quake established, Source refined and Unreal's property replication shares.
[Almost every other feature here follows from that choice.](#state-not-events)

A Rust core owns transport, area-of-interest, snapshot packing and framing, the wire protocol, the
whole of lag compensation — hitbox history, the interpolation ladder, every cast query and the
anti-lag-switch clamp — and clock control. A C# runtime owns the tick loop, prediction, rollback
and entity lifecycle. A Roslyn generator emits per-type Burst codecs, so replicated state is
bit-packed without a line of hand-written serialization.

> **Alpha.** The architecture is functional and heavily tested, but this is not production-ready.
> APIs are not stable and edge cases are still being found. Testing, bug reports and feedback are
> genuinely welcome.

---

## The claim

> Server-authoritative movement with client-side prediction and lag compensation, in **77 lines**.

That is the full loop, not a connection demo: the server is the authority, the client predicts ahead
so input feels instant, mispredictions roll back and replay, and the server rewinds hitboxes to what
the shooter actually saw. The 77 lines are the movement model, the state capture and restore, the
reconciliation threshold, and the input pump — there is nothing else to write.

```csharp
public override void ExecuteInput(NetShiftCharacterInput input, bool isResimulation)
{
    Vector3 move = new Vector3(input.Move.x, 0f, input.Move.y);
    if (move.sqrMagnitude > 1f) move.Normalize();

    _verticalSpeed = _controller.isGrounded
        ? (input.Held(NetShiftButtons.Jump) ? _jumpSpeed : -1f)
        : _verticalSpeed + _gravity * TickDeltaTime;

    Vector3 velocity = move * _speed;
    velocity.y = _verticalSpeed;
    _controller.Move(velocity * TickDeltaTime);

    if (move.sqrMagnitude > 0.0001f) transform.rotation = Quaternion.LookRotation(move);
}
```

That method is the whole movement model. It runs three times per input — on the client the instant
input is sampled, on the server when that input arrives, and on the client again for every tick
replayed after a correction. Writing it once is what makes those three agree.

`scripts/quickstart_ratchet.sh` fails the build if the sample grows past 77 non-comment lines, so
the number stays true rather than being true on the day it was written.

### What that 77 lines buys you

| | Lines | |
|---|---:|---|
| **HLAPI QuickStart** | **77** | prediction + reconciliation + lag compensation |
| LLAPI only, no facade | 132 | the same capability without the convenience layer |

Both are non-comment lines across the gameplay files, excluding editor tooling, and both are
measured by the same script that gates them — `scripts/quickstart_ratchet.sh` fails the build if the
first number grows.

The 55-line gap between them is the honest price of declining the high-level API, published next to
the headline rather than hidden: it is bootstrapping — creating the peers, wiring the transport,
spawning on authentication — and the gameplay code is identical either way.

---

## State, not events

**NetShift replicates state.** Every tick the server captures the authoritative state of the world,
works out what each client can see, and sends that client the difference between it and a frame that
client has already acknowledged. Clients do not receive a stream of "player fired", "door opened",
"health changed" and rebuild the world from it — they receive what the world *is*, and the framework
works out the smallest way to say it.

This is the model Quake established, Source refined and Source 2 still runs on: delta-compressed
entity snapshots against a client-acknowledged baseline. Unreal's actor property replication is the
same family — the server replicates *properties*, with relevancy deciding who hears about what, and
RPCs used alongside for things that genuinely are events. It is the architecture serious competitive
netcode has converged on, and it is not an implementation detail. **Almost every other feature on
this page is a consequence of it.**

| Feature | Why state-based makes it possible |
|---|---|
| **Prediction and rollback** | You can only rewind *to* something. Reconciliation restores a captured state and replays inputs forward from it — there is nothing to roll back to in an event stream. |
| **Lag compensation** | Rewinding a target to what the shooter saw is reading historical state at a tick. Events have no "where was everything at tick N". |
| **Interpolation** | Smoothing a remote entity means blending two state samples that bracket the render clock. Two events do not bracket anything. |
| **Delta compression** | A delta is the difference between this state and a known baseline. That subtraction only exists because both sides hold a *value*, not a history of changes. |
| **Dormancy** | An entity that has not changed since your baseline costs nothing — because "unchanged" is a comparison of two states. With events, silence and "no event yet" are indistinguishable. |
| **Area of interest** | Omitting an entity a client cannot see is coherent: state is per-entity and self-describing. A dropped *event* is a fact lost forever. |
| **Packet loss tolerance** | A lost snapshot is superseded by the next one, so state traffic runs **unreliable** and never blocks. A lost event has to be retransmitted, in order, holding up everything behind it. |
| **Late join and host migration** | A client arriving with no baseline just gets a full keyframe. A warm backup already holds the whole world, so promotion continues it rather than replaying a log. |
| **The desync gate** | Hashing the world each tick and comparing sequences is only possible because the world *is* a value at a tick. |

The trade is real and worth stating: state-based replication costs more bandwidth in the steady case
than firing an occasional event, and it requires your replicated types to be plain unmanaged structs
so they can be diffed, packed and rewound. Delta compression, dormancy and AOI exist to buy that cost
back — measured at roughly **600 bytes per client per tick**, flat across population, below.

**Events still exist where events are the right answer.** Chat, one-shot effects, scoring, hit
validation — anything that is genuinely a discrete occurrence rather than a fact about the world —
goes through the messaging layer with reliable delivery. The distinction is deliberate: the world is
state, and things that happen to it are messages.

---

## Player vs character, owner vs controller

Two separations, both deliberate, and between them they decide who is allowed to move what. Getting
these wrong is how netcode grows exploits, so NetShift keeps them as distinct fields rather than as
a convention.

### A player is not a character

| | What it is | Lifetime |
|---|---|---|
| **Player** (`NetShiftPlayerSession`) | the person — a persistent `PlayerId` (SteamID, account id, whatever you use), a `SessionToken`, a team, a ping, and the id of whatever they currently control | outlives the socket |
| **Character** (`NetShiftEntity`) | a thing in the world — transform, replicated state, hitboxes | outlives the player, or never has one |

A connection is a third thing again, and the shortest-lived: `ConnectionId` is an ephemeral socket
identifier that changes every time the network blips.

The session runs a three-state lifecycle — **Active → Disconnected → Abandoned.** When the socket
drops the player becomes `Disconnected` and the tick they dropped at is recorded; their character
stays in the world, still simulated, still shot at. If they come back inside the timeout their
`PlayerId` and `SessionToken` are matched, the new connection id is swapped in, and they resume the
same character. Only when the timeout expires does the session become `Abandoned`, which revokes
control of the character and raises `OnPlayerAbandoned` so the game decides what happens to the
body.

That is why the separation is not bookkeeping. Fusing player and character means a dropped packet
storm deletes a character, a reconnect spawns a duplicate, and a spectator is a contradiction.
Keeping them apart gets you:

- **Reconnection that keeps the body.** Identity is the `PlayerId`, not the socket.
- **Possession.** One player controls different characters over time — respawn, a vehicle, a turret,
  a spectator camera. It is a field change and a broadcast, not a despawn and respawn.
- **Characters with no player at all.** AI, props, projectiles — every entity replicates through the
  same path, so nothing is special-cased for "player objects".
- **Identity that survives host migration.** The authority moves; the `PlayerId` does not.

### An owner is not a controller

Every entity carries two ids, and they answer different questions:

| | Question | Field |
|---|---|---|
| **Owner** | *whose simulation is authoritative for this?* | `OwnerId` |
| **Controller** | *who is allowed to send input for this?* | `ControllerId` |

By default the **server owns everything** — `OwnerId == 0` means server-owned, and the server is the
final word on physics, position and interaction. A client granted `ControllerId` gets one privilege:
its input for that entity will be executed. It is a controller, never an owner. If it predicts
something impossible, the server's simulation overrides it and the client reconciles.

**The check is per entity, per tick, against the player id — not the connection.** Input arriving
for an entity whose `ControllerId` does not match the sending player's `PlayerId` is discarded and
logged as an input hijack attempt. A modified client cannot drive another player's character by
addressing it, because the authority to do so was never a property of the packet.

The two ids move independently, which is what makes the model useful rather than merely tidy:

- `GrantControl` / `RevokeControl` hand input authority to a player and take it back, and broadcast
  the change so every peer agrees on who is driving.
- `TransferOwnership` reassigns the owner and tells everyone, **without** touching who controls it.
  A player can keep driving a character whose ownership has moved.
- The one place ownership currently changes where simulation *happens* is a shard: an entity assigned
  with `AssignShardOwnership` is simulated on a headless worker, which sends its state back to the
  server, which applies it and replicates it onward like anything else. That inbound path is
  restricted to peers authenticated as shards — a client that owns an entity still cannot push state
  for it, and [sharding is not finished](#where-netshift-fits).

### What this buys the netcode

This is not just an object model; the replication layer reads both fields every tick:

- **Who predicts.** Prediction and rollback run only where the local peer `IsController`. Everyone
  else's copy of that entity is interpolated between snapshots instead. One field decides which of
  the two paths an entity takes on each machine.
- **Who simulates.** `OwnerId` names the peer whose simulation is authoritative, and it is
  replicated in the spawn record so every peer knows. The server's packer does not filter on it —
  it replicates whatever state the server holds — so an entity simulated elsewhere gets its state
  back to the server first, and is then broadcast like any other.
- **What is enforceable.** Because input authority is a server-side field rather than something the
  client asserts, validating it costs one comparison and cannot be bypassed by a malicious client.
- **What survives disruption.** Sessions outliving connections is what makes a reconnect resume
  rather than restart, and what lets host migration move the authority without every player losing
  their identity along with it.

---

## What you get

The whole set — the parts every netcode needs, and the parts that took the longest to get right.

### Modes

One codebase, three ways to run it. `StartServer` for a dedicated build, `StartClient` for the
machines connecting to it, `StartHost` for a server and client in one process. Nothing else in your
game code changes between them.

### Simulation

- **Deterministic tick-based model**, decoupled from render frame rate. The simulation advances in
  fixed ticks and the renderer draws between them, which is what lets state be captured, compared
  and rewound at an exact instant — see [state, not events](#state-not-events).
- **Client-side prediction with rollback reconciliation** — rewind to the server's state, replay
  every unacknowledged input, arrive at the present. The replay window is bounded in real seconds,
  not ticks, so a 20 Hz project does not silently get 3× the replay of a 60 Hz one.
- **Snapshot interpolation for remote entities**, opt-in per field. Blending is only correct for
  quantities continuous in time, so nothing is blended until you mark it — lerping a health total,
  an ammo count or an enum produces values the server never authored.
- **Lag compensation** with historical OBB hitboxes and spatial hashing. The server rewinds targets
  to the instant the shooter actually rendered. The history, the rewind, and the ray, sphere,
  capsule and overlap queries all run **inside the native core** — the managed side hands over a
  tick and reads back hits. Being in the core rather than in Unity jobs is also why a future binding
  on another engine inherits hit registration rather than rewriting it.
- **An anti-lag-switch bound on how far back a client may reach.** A client tells the server which
  instant it had on screen, and nothing about that claim is verifiable — stalling your uplink and
  then claiming an old render tick is the classic exploit. So the claim is clamped against something
  the server *measured*: that peer's own round-trip time. A 200 ms player keeps the compensation they
  are owed; a 20 ms player claiming a 200 ms rewind does not get it. Per-peer and
  latency-proportional, rather than one flat ceiling for everybody.
- **The interpolation ladder is a wire contract, not a client preference.** Both sides run the same
  rungs — Catmull-Rom with four control points, lerp with two or three, hold with one — because if
  the server rewinds along a different curve than the client drew, shots are judged against geometry
  the player never saw.
- **Clock synchronisation.** The client runs a deliberate lead ahead of the server — one one-way
  trip plus the server's input buffer depth — so its input for tick *N* arrives just before tick *N*
  executes. A control loop eases the tick rate a few percent to hold that lead, with a hard snap
  kept only for displacements too large to ease out.
- **Input buffering with graceful starvation.** When a client goes quiet the server extrapolates
  briefly, then holds so the character comes to rest, then re-derives the cursor — rather than
  running into a wall on a stale command.
- **Temporal smoothing** so corrections are absorbed visually rather than snapping.

### Entities and ownership

- **Spawn and despawn** replicated from the server, with a prefab registry per peer.
- **Ownership, control and identity are three separate fields**, not a convention —
  `GrantControl`, `RevokeControl` and `TransferOwnership` move them independently, and input for an
  entity you do not control is discarded and logged. See
  [player vs character, owner vs controller](#player-vs-character-owner-vs-controller).
- **Sessions outlive connections.** A dropped player becomes `Disconnected`, not gone: the character
  stays in the world and a reconnect inside the timeout resumes it, matched on `PlayerId` and
  `SessionToken`. Only a timeout `Abandon`s the session, which revokes control and hands the body
  back to the game to dispose of.
- **Pooling with prewarm and decay**, spread across frames rather than stalling on a spike. An
  LLAPI-owned coroutine host runs it, so this works without the high-level API.
- **Prefab identity by manifest index**, hashed and exchanged at connect. A content mismatch refuses
  the connection instead of spawning the wrong asset.

### Bandwidth

- **Snapshot + delta replication** with per-entity baselines. An entity absent from a peer's last
  acknowledged frame is keyframed for that peer alone, not for everybody.
- **Value-delta bit packing** — a delta encodes the *difference* behind a magnitude header, so a
  quantized vector spends a small width header and only that many bits per component.
- **Dormancy and elision.** An entity whose state has not changed since a peer's baseline costs that
  peer zero bytes and zero codec calls. A static world is free after the first keyframe.
- **A per-peer byte budget** that defers rather than truncates: skipped entities keep their send
  history, their priority grows every tick they wait, and they overtake.
- **Designed for zero managed allocation on the tick path** — pre-allocated ring buffers, pooled
  messages, unmanaged state structs and Burst-compiled codecs. Stated as a design property rather
  than a measured one on purpose: `GC.GetAllocatedBytesForCurrentThread` is a stub under the Boehm
  collector the Unity editor embeds and returns a constant zero, so the benchmark suite publishes
  **no** allocation metric rather than a column of zeroes that cannot fail. See
  `GcAllocationCounterTests` for what was tried and why each option was rejected.

### Area of interest

- **Three spatial modes**, selected per server and rebuilt each tick: `QuadTree2D` for top-down and
  2D worlds, `QuadTree3D` for wide, shallow 3D worlds where a full octree buys nothing, and
  `Octree3D` for genuinely volumetric ones.
- **A three-rung distance rate ladder** rather than a near/far boolean — near every tick, mid, far —
  with hysteresis so entities on a boundary do not flicker in and out of view.
- **Multiple observers per peer**, so a spectator, a camera or a squad view all contribute.
- **Backpressure is observable**: when a peer's visible set is truncated, the count is reported
  rather than silently dropped.

### Messaging

- **Typed messages over the same framing as state.** `SendMessage` to one connection,
  `BroadcastMessage` to all, with `Reliable` and `Unreliable` send modes.
- **Your own message types** — register a handler against a user-defined id and the router dispatches
  it alongside the built-ins.
- **One datagram per peer per tick.** Messages queued during a tick are packed together under the
  MTU rather than sent individually.

### Transport

Pluggable through `ITransport`. Ships with:

| Transport | Status | Notes |
|---|---|---|
| `RustNativeTransport` | ready | UDP via netcode.io, **Secure mode only** — needs a connect token |
| `MemoryTransport` | ready | in-process, for tests and single-process play |
| `MultiplexTransport` | ready | fronts several backends on one server at once, and gives a client a second attachment during a handoff |
| `UnityRelayTransport` | ready | Unity Relay allocations and join codes; compiled in when `com.unity.transport` is present |
| `SteamNetworkTransport` | **not in this build** | Steam Networking Sockets over SDR, which is what hides player IPs. The managed transport is here, but its native half sits behind an optional Cargo feature that needs Valve's Steamworks SDK to link, and the shipped `netshift_core.dll` is built without it — so the Steam entry points are no-ops. Building it needs the SDK and a core rebuild. |

### Session continuity

- **Host migration.** A pre-designated warm backup already holds full state and continues the world
  rather than restarting it. Clients hold the whole ordered succession list up front, because a dead
  host cannot issue a handoff and a successor behind NAT cannot dial out.
- **Server transfer.** A client is moved between servers mid-session, connecting to the destination
  *before* leaving the origin.
- **Authority generation fencing.** A monotonic counter rides in every datagram, so a superseded
  host is rejected on that basis alone — no consensus, no arbiter, no split brain.
- **Admission is your decision.** `INetShiftAdmissionAuthorizer` is null by default; the library owns
  only the two things that are not a game's to get right — a handoff is accepted only from the peer
  currently serving you, and a prefab manifest mismatch is refused.

### Tooling and safety

- **Packet-level recording and replay**, captured below the security filters so a capture includes
  traffic that was rejected. Replay drives the real server through a transport seam, not a fork.
- **A desync gate** — order-independent world-state hashing, so replication regressions are caught by
  comparing hash sequences rather than by a player noticing.
- **Security filtering** at the edge (per-IP rate and byte limits) and on content (payload ceilings,
  input rate, unknown message types), with strikes before a kick.
- **Server-side hit validation** as a first-class message pair, so authoritative hit resolution has a
  path that does not go through gameplay RPCs.
- **Network condition simulation** — latency, jitter and loss over any inner transport.
- **Live statistics**: bytes and messages per tick and per second, connection count, entity count,
  round-trip time, and the packing counters behind the bandwidth policy.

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
│  netshift_core.dll   transport, AOI, framing, lag-comp  │  ← engine-agnostic
└─────────────────────────────────────────────────────────┘
```

**LLAPI is complete on its own.** A game can ship on the low-level API and never touch HLAPI. That
is a product promise, not an internal preference — and it is a compile gate, not a claim:
`Samples/LLAPIOnly` references `BATTLEOVERRIDE.NetShift.LLAPI` and **nothing else** while doing the
entire flagship feature. It stops compiling the moment a capability leaks upward.

**HLAPI adds no capability.** It is four files of defaults, wiring and MonoBehaviour lifecycle. If
something needs to *compute*, that computation lives in LLAPI or the core and HLAPI calls it. The
test: would a game have to reimplement this to live without HLAPI? Then it belongs in LLAPI.

**The core is engine-agnostic.** Ticks, seconds, ids and plain numbers — no engine types, no frame
semantics. A port to Godot or Unreal is a new LLAPI and HLAPI against an *unchanged* core, and a
non-Unity game server (Go, C++, Rust, Java) can link the cdylib and supply the host contract itself.
Unity's `FixedUpdate` cadence and `PhysicsScene` are properties of *this binding*, not of the
architecture.

---

## Measured performance

Every figure below is generated into `ci/benchmarks/ccu_scaling.md` by the suite that produced it,
with the machine, the Unity version and the exact build hash stamped alongside. Read the
configuration with the number: how many entities exist, how many of them a client can actually see,
the tick rate and the world size all move the result, so they are printed beside it and the run is
reproducible from the command in that file.

**Configuration:** AOI on (30 m close / 60 m far), **~38 entities visible per client in every row**,
300 measured ticks after 120 warm-up, on an AMD Ryzen 9 7900X with 24 logical cores. The world grows
with the entity count to hold density constant — a 250 m cube for the 1,000-entity rows, 315 m for
the 2,000-entity one — so a client sees about the same number of entities however many exist. That
is why per-client bandwidth barely moves down the table.

| Clients | Entities | Tick rate | Tick budget used (median / p95) | Per client | Server egress |
|---:|---:|---:|---:|---:|---:|
| 100 | 1,000 | 30 Hz | 12% / 25% | 142 kbit/s | 14 Mbit/s |
| 500 | 1,000 | 30 Hz | 20% / 41% | 146 kbit/s | 73 Mbit/s |
| **1,000** | **1,000** | **30 Hz** | **33% / 56%** | **145 kbit/s** | **145 Mbit/s** |
| 1,000 | 1,000 | 60 Hz | 66% / 107% | 270 kbit/s | 270 Mbit/s |
| 2,000 | 2,000 | 30 Hz | 78% / 114% | 152 kbit/s | 304 Mbit/s |

**1,000 concurrent clients at 30 Hz on one desktop, at a third of the tick budget.** Bandwidth is
roughly **600 bytes per client per tick, flat across population** — the cost scales with what a
client can *see*, not with how many exist.

The p95 column is the one that decides it, because a server is judged on the ticks it misses. By
that measure 1,000 @ 60 Hz and 2,000 @ 30 Hz both exceed budget, and are listed anyway rather than
omitted.

**Size the uplink deliberately rather than assuming CPU is the ceiling.** At the highlighted row the
server is using a third of its tick budget while pushing 145 Mbit/s. Which of the two you run out of
first is a property of your deployment, not of the library — these numbers put CPU saturation near
2,500 clients and a gigabit link near 6,800, so on a constrained uplink bandwidth binds long before
the tick budget does.

> Regenerate rather than edit: `scripts/playmode_gate.sh run`. The committed report names the core
> build it was measured against; if that hash no longer matches the shipped DLL, re-run before
> quoting it.

---

## Getting started

NetShift ships as a full Unity project rather than a package, because it depends on a Roslyn source
generator and specific DOTS package versions. Standalone packages are planned once the architecture
settles.

```bash
git clone https://github.com/leeleatherwood/NetShiftUnity.git
```

1. Open the folder in Unity **6000.3** or newer via Unity Hub.
2. **NetShift → Samples → Build QuickStart Scene**, then open `QuickStart.unity` and press Play.
   WASD moves, Space jumps.
3. Read `Assets/BATTLEOVERRIDE/NetShift/Samples/QuickStart/` — two files, 77 lines.
4. For the low-level path, read `Samples/LLAPIOnly/` — same capability, no facade.
5. `Assets/BATTLEOVERRIDE/NetShiftDemo/Scenes` has a CharacterController multiplayer demo;
   `NetShiftBenchmarks/` has the stress scenes.

**Connecting a real client:** the native transport runs netcode.io in Secure mode, so a client needs
a **ConnectToken** issued against the server's private key. Set `RustNativeTransport.ConnectToken`
before `ConnectClient()`. `StartHost` self-issues one for local play; a real deployment mints them
in a login or matchmaker service.

### Writing your own state and input

Replicated types are plain unmanaged structs implementing `IStateData` or `IInputData`. The
generator finds them and emits the codec — you write no serialization. `NetShiftCharacterInput` and
`NetShiftCharacterState` ship with the library and cover the common case, so you can put this off.

Bools need `[MarshalAs(UnmanagedType.U1)]`: a C# `bool` is four bytes marshalled and one byte to the
core, and the generator refuses to emit a codec without an explicit width rather than let the two
layouts disagree silently. You get diagnostic `NSG001` at compile time, naming the member.

### Developer scripts

| Script | Purpose |
|---|---|
| `verify_compile.sh` | Compiles every assembly with Unity's Roslyn without opening the Editor — including the **player** `DllImport` branch that Unity's recorded response files never cover |
| `scripts/playmode_gate.sh` | Runs the PlayMode suites and writes a receipt only for a fully green run |
| `scripts/quickstart_ratchet.sh` | Fails if the QuickStart grows past its line budget |
| `scripts/artifact_stamp.sh` | Verifies the committed binaries are the ones that were stamped |
| `scripts/docs_sync.sh` | Regenerates every published number from the script that gates it |
| `build_source_generators.ps1` | Builds the Roslyn generator in Release and deploys it |

---

## Where NetShift fits

**Built for:** competitive first- and third-person shooters, multiplayer brawlers and arena combat,
fast action RPGs and 3D MOBAs, and physics-precise sports and racing — anywhere milliseconds matter,
anti-cheat matters, and combat has to feel fair.

**Works well for:** co-op PvE and survival, top-down twin-stick shooters. You may not need every
anti-cheat and rewind feature, but the smoothness comes free.

**Look elsewhere for:** physics sandboxes with thousands of cascading joint and constraint
interactions — lag compensation here rewinds discrete historical states, not generalized rigidbody
graphs. Turn-based, strategy and casual games do not need a deterministic tick model at all and are
better served by event-driven RPCs.

**Larger worlds:** the shooter tier is the target today and is measured above. A 10 Hz MMO tier is
an explicit design goal — the rate ladder and sparse per-peer structures exist so it does not need a
rewrite — but sharding is not finished. The blocker is federation, not process topology: the core is
already many-authorities-per-process, and what is missing is cross-node AOI, entity handover with
continuity, and a shared tick epoch.

---

## Requirements

- Unity **6000.3** or newer
- Windows for the shipped `netshift_core.dll` (other platforms need a core build for that target)
- Packages: Burst, Collections, Mathematics, Unity Transport

---

## Licensing

**The Unity runtime in this repository — `Assets/BATTLEOVERRIDE/NetShift/`, both LLAPI and HLAPI,
plus the source generator — is [MPL-2.0](LICENSE).** Use it, ship it, fork it.

**`netshift_core.dll` is not covered by that licence.** The netcode engine is closed and
source-available to customers; the binary is redistributed here so this runtime is usable, and is
governed by its own terms.

That split is not arbitrary. "Is this engine-agnostic?" and "is this the protectable part?" turn out
to be the same question — and the half that must stay open is engine glue, which anyone porting to
another engine would rewrite anyway.
