// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{

    [System.Serializable]
    public class NetShiftClientConfig : NetShiftConfig
    {

        /// <summary>
        /// The persistent, unique identifier for the player (e.g., SteamID, HWID).
        /// If 0, the client will generate a random non-zero ID upon initialization (useful for Host mode or testing).
        /// </summary>
        public ulong PlayerId;

        // Application wire/build version, checked by RequiredClientVersion on the server.
        public uint ClientVersion = 1;

        /// <summary>
        /// A secure token verifying the session validity across reconnects.
        /// </summary>
        public System.Guid SessionToken;

        public int RedundantInputCount = 3;

        /// <summary>
        /// How many authorities this client can address in a single tick, which sizes its outgoing
        /// datagram slots.
        /// </summary>
        /// <remarks>
        /// <para>
        /// One would be right for a client that only ever talks to the server it connected to, and
        /// that was the assumption until migration existed. A handoff has an overlap window in which
        /// the client is deliberately holding the old authority and the new one at the same time and
        /// sending to both — with a budget of one, the second is refused a slot and its traffic is
        /// dropped, which reads as the successor never answering.
        /// </para>
        /// <para>
        /// Four rather than two so that a migration which has to walk past an unreachable successor
        /// while the previous transports are still winding down does not run out mid-handoff. Each
        /// slot is two 2 KB windows, so the whole budget is a few kilobytes.
        /// </para>
        /// </remarks>
        public int MaxSimultaneousAuthorities = 4;

        /// <summary>
        /// Ticks of silence from the authority before this client declares it lost. 0 disables the
        /// silence timer.
        /// </summary>
        /// <remarks>
        /// <b>0 disables the inference, not the observation.</b> A transport-level disconnect still
        /// raises <c>NetShiftClient.OnAuthorityLost</c>, because that is a fact the transport
        /// reported rather than something this client concluded from quiet. Suppressing it would
        /// mean a game that turned off the heuristic also stopped being told about connections it
        /// definitely lost.
        /// </remarks>
        /// <remarks>
        /// <para>
        /// Silence, not a transport disconnect, because the case migration exists for produces no
        /// disconnect at all: a host that crashes or loses power on a UDP transport simply stops
        /// answering, and nothing signals it. Waiting for a transport-level event would mean never
        /// migrating in exactly the scenario that matters most.
        /// </para>
        /// <para>
        /// <b>120 ticks is 2 seconds at 60 Hz, and the trade is real in both directions.</b> Too
        /// short and an ordinary lag spike or a GC pause on the host triggers a migration nobody
        /// needed, costing every client a reconnect. Too long and players stare at a frozen world
        /// before anything happens. This value is a starting point chosen to sit well clear of
        /// routine jitter, not a measured optimum — a game with a known player population should set
        /// it from its own telemetry rather than inherit this.
        /// </para>
        /// </remarks>
        public uint AuthorityTimeoutTicks = 120;

        /// <summary>
        /// Whether losing the authority automatically starts a migration down the pre-held
        /// succession. True so that migration works without wiring; set false to handle
        /// <c>NetShiftClient.OnAuthorityLost</c> yourself.
        /// </summary>
        /// <remarks>
        /// The default policy, not the mechanism. <c>OnAuthorityLost</c> fires either way and
        /// <c>NetShiftClient.MigrateToNextSuccessor</c> stays callable, so a game that wants to show
        /// a dialog, wait for a human, prefer a different peer, or return to a lobby turns this off
        /// and keeps every piece — see D8 in the migration brief.
        /// </remarks>
        public bool AutoMigrateOnAuthorityLoss = true;

        /// <summary>
        /// Ticks the client aims to run ahead of the server, on top of the measured one-way delay.
        /// Should match or slightly exceed the server's ServerInputBufferTicks, so an input lands
        /// just before the server needs it rather than just after.
        ///
        /// The clock controller steers towards this; it is not a one-time offset.
        /// </summary>
        public float TargetInputLeadTicks = 3f;

        /// <summary>
        /// Ceiling on ticks executed in a single FixedUpdate. Without a cap, one long frame makes
        /// Unity run several FixedUpdates back to back and the client replays them all in one
        /// frame, amplifying the stall that caused it.
        /// </summary>
        public int MaxTicksPerFrame = 4;

        // There is deliberately NO render-delay setting here.
        //
        // There used to be: `InterpolationDelayTicks`, subtracted from the client's own tick to
        // produce the render instant reported to the server. It was a second, independent estimate
        // of a number the presentation layer already knew exactly, on a different clock (this
        // client's, which leads the server's on purpose) and under the same name as
        // NetShiftPredictedBehaviour's own per-entity delay - which is measured from the newest
        // received SNAPSHOT and is a completely different instant. The two disagreed by 5 ticks at
        // 0 ms RTT and 15.5 at 200 ms.
        //
        // Configuring it could not have fixed that, because the terms that dominate the gap - the
        // clock lead and the trip time - are not config values. So the number is now REPORTED by
        // whatever drew the frame rather than configured: see NetShiftClient.ReportedRenderTick and
        // NetShiftPredictedBehaviour.RenderDelayBehindSnapshotTicks, which is the one remaining
        // delay knob and belongs to presentation.

        /// <summary>
        /// Run client-side prediction replay inside a dedicated PhysicsScene instead of the default
        /// one.
        ///
        /// Off by default, which is correct for immediate-mode movement: CharacterController.Move
        /// sweeps the default scene itself, so replay works without a stepped scene and avoids a
        /// wasted PhysX step per replayed tick.
        ///
        /// Turn it on for Rigidbody-driven prediction, which needs a scene that is actually
        /// simulated per replayed tick. Entities are then moved into that scene as they spawn, so
        /// their colliders remain visible to one another.
        /// </summary>
        public bool UseIsolatedPhysicsScene = false;
    }
}
