# Without HLAPI

If you have your own architecture, you can ship on the low-level API alone. This page is the proof,
not a description of one.

## Why this page exists

"You can use just the low-level layer" is the kind of claim every library makes and few keep. The
usual failure is quiet: some capability — spawning, or prediction — turns out to live in the
convenience layer, so the low layer has an interface with no implementation and you end up
reimplementing the framework.

So it is a compile gate instead of a promise. The sample below lives in an assembly that references
`BATTLEOVERRIDE.NetShift.LLAPI` and **nothing else**, and `verify_compile.sh` builds it on every run.
If a capability ever moves up into HLAPI, this file stops compiling and CI goes red.

## What it costs

--8<-- "Documentation/content/_generated/llapi_size.md"

That is the honest price of declining the facade, published next to the headline number rather than
hidden. The extra lines are bootstrapping — creating the peers, wiring the transport, spawning on
authentication — all of which `NetShiftRunner` does for you in HLAPI. The gameplay code is identical.

## The whole thing

```csharp title="LLAPIOnlyMovementSample.cs"
--8<-- "Assets/BATTLEOVERRIDE/NetShift/Samples/LLAPIOnly/LLAPIOnlyMovementSample.cs"
```

## What is different from the quick start

**You start the peers yourself.** `NetShiftServer` and `NetShiftClient` are MonoBehaviours you add
and `Initialize` with a config. No runner, so no inspector fields — the config object is the API.

**You own spawning.** `NetShiftEntity.Instantiate` on the server, in response to
`Players.OnPlayerAuthenticated`, and `GrantControl` to hand the client input authority.

**You give each peer a prefab registry.** `new NetShiftPrefabRegistry()` per peer — the pool is
per-peer state, and sharing one hands the client an instance the server thinks is live. Each peer
calls `Initialize()` on it for you.

**Everything else is the same.** The predicted behaviour, the state and input types, the codec
generator, rollback, lag compensation — all LLAPI. HLAPI adds no capability, so there is none to
miss.

## A note on the deferred-work seam

The prefab registry spreads pool warming and decay across frames, which needs a MonoBehaviour to host
coroutines. It used to reach for the HLAPI runner's singleton to do that, and silently did nothing
when there was no runner in the scene — so an LLAPI-only game got cold pools and a synchronous
`Instantiate` on every spawn, with no error.

It now takes an `INetShiftCoroutineHost` and falls back to an LLAPI-owned one. You can supply your
own if you want that work on your object's lifetime; the sample does not, because the default is
correct.
