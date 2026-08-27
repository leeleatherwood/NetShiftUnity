// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Security.Content;
using BATTLEOVERRIDE.NetShift.LLAPI.Security.Edge;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{

    public enum AoiDimensionMode
    {
        QuadTree2D,
        QuadTree3D,
        Octree3D
    }

    [System.Serializable]
    public class NetShiftConfig
    {

        public int PingIntervalTicks = 60;

        public int TimeoutTicks = 600;

        // Ring-buffer capacity, in ticks, for a peer's un-executed input history
        // (PeerConnection.InputBuffer) - the window ProcessPeerInputs can still recover
        // real input from after a burst (e.g. the client catching up from its own hitch)
        // makes LastProcessedInputTick leap ahead of LastExecutedInputTick. 64 ticks is
        // only ~1.07s at 60Hz; 128 (~2.13s) gives real headroom for a bad stall without
        // meaningfully growing per-peer memory (capacity * 256 bytes).
        public int MaxInputBufferSize = 128;

        public float AoiCloseRange = 500f;
        public float AoiFarRange = 1000f;

        /// <summary>
        /// Ticks between sends for an entity in the OUTERMOST rate rung, i.e. the one that ends at
        /// <see cref="AoiFarRange"/>. 1 = every tick.
        ///
        /// This is the two-rung default ladder: close range every tick, everything else at this
        /// rate. For more than two rungs, fill in <see cref="AoiRateTierIntervals"/> and
        /// <see cref="AoiRateTierSplits"/>, which supersede it entirely.
        /// </summary>
        public uint AoiFarRangeLodRate = 5;

        /// <summary>
        /// Ticks between sends for each rung of the distance ladder, nearest first. Index 0 is the
        /// rung that ends at <see cref="AoiCloseRange"/>; the last entry is the rung that ends at
        /// <see cref="AoiFarRange"/>. Up to three rungs (the native word carries a two-bit band).
        ///
        /// <para>Null or empty means the two-rung default built from
        /// <see cref="AoiFarRangeLodRate"/>, which is what a shooter wants. The reason the machinery
        /// is here at all is that the MMO tier wants "near 60 Hz, mid 20, far 5" — three cadences —
        /// and rate control designed as a boolean has to be rebuilt to express that, where rate
        /// control designed as a ladder does not. <c>new uint[] { 1, 3, 12 }</c> at 60 Hz is exactly
        /// that ladder.</para>
        ///
        /// <para>The fourth rung of that ladder, "dormant", is deliberately NOT here: an entity
        /// whose state has not changed since a peer's baseline costs that peer nothing at any
        /// distance, with no configuration and no wake-up latency. See
        /// <c>FfiEntityStateHistoryInfo.LastChangeTick</c>.</para>
        /// </summary>
        public uint[] AoiRateTierIntervals;

        /// <summary>
        /// Outer radius of each rung in <see cref="AoiRateTierIntervals"/>, as a fraction of the
        /// span between <see cref="AoiCloseRange"/> and <see cref="AoiFarRange"/>. Index 0 is
        /// ignored — rung 0 ends at <c>AoiCloseRange</c>, which is already per-connection — and the
        /// last entry is forced to 1.0, because the last rung always ends at <c>AoiFarRange</c>.
        ///
        /// Must be the same length as <see cref="AoiRateTierIntervals"/> or both are ignored.
        /// </summary>
        public float[] AoiRateTierSplits;

        /// <summary>
        /// How far inside <see cref="AoiFarRange"/> the AOI ENTRY radius sits, as a fraction of it.
        /// 0.1 means an entity has to come within 90% of the far range to become visible, but is
        /// only dropped once it passes 100%.
        ///
        /// <para>Without this, one radius governs both entry and exit and an entity hovering at the
        /// boundary flips state every tick. That matters more than it reads: with ack-gated despawn
        /// working, every flicker is a real spawn/despawn round trip — a keyframe out and a removal
        /// record back — for an entity that has not meaningfully moved.</para>
        ///
        /// <para><b>Inward, not outward.</b> FishNet's <c>DistanceCondition</c> widens the hide
        /// distance past the show distance; doing it that way here would issue every range query at
        /// <c>AoiFarRange * (1 + h)</c>, which in 3D is a third more tree-walk candidates per peer
        /// per tick, and would quietly make <c>AoiFarRange</c> stop meaning "nothing past this is
        /// ever visible". Moving the entry radius inward costs nothing and keeps that promise.</para>
        ///
        /// <para>Clamped to 0..0.5 natively. 0 disables it and reproduces the pre-hysteresis visible
        /// set exactly, which is how the equivalence check in <c>NetShiftCore/examples/aoi_bench.rs</c>
        /// separates a digest that moved because of hysteresis from one that moved because of a
        /// regression.</para>
        ///
        /// <para><b>On by default at 0.1, and that is a measurement rather than a guess.</b> At
        /// 1,000 entities and one client on the benchmark harness (bouncing cubes, 50/150 ranges, a
        /// 250-unit world) 0.1 moved <c>BytesSentPerTick</c> mean from 1814.5 to 1678.8 — a 7.5%
        /// win from the spawn/despawn churn it suppresses — and moved the median from 729.5 to
        /// 754.5: fewer keyframe bursts, slightly fuller ordinary ticks. The committed baseline for
        /// that one median was raised deliberately to accept it.
        ///
        /// <para>The argument for defaulting to 0 is that it keeps <see cref="AoiFarRange"/> meaning
        /// exactly what it says, and that the right value depends on how fast a game's entities
        /// cross that range — which NetShift cannot know. That is true, and it is outweighed: an
        /// entity hovering at the boundary with no hysteresis flips state every tick, and now that
        /// despawn is encoded, every flip is a real spawn/despawn round trip and a visible pop.
        /// Shipping 0 ships that defect to every game that never touches the knob, which is most of
        /// them. A surprising radius is a documentation problem; a flickering entity is a
        /// correctness one.</para>
        ///
        /// <para>Slow entities barely flicker and pay only the slightly smaller view; fast ones
        /// flicker constantly and the win is larger than measured here. Set 0 to restore the exact
        /// <see cref="AoiFarRange"/> semantics.</para>
        /// </summary>
        public float AoiHysteresis = 0.1f;

        /// <summary>
        /// Ceiling on the snapshot bytes one connection may receive per second. 0 = uncapped.
        ///
        /// <para>Converted to a per-tick budget by <c>ServerSnapshotBroadcaster</c> and handed to the
        /// native packer, which packs in priority order — most overdue first, nearer band breaking a
        /// tie — until the budget is spent and DEFERS the rest with their send history intact. A
        /// deferred entity's priority grows on every tick it is skipped, so it overtakes; nothing
        /// is dropped, only reordered.</para>
        ///
        /// <para>Uncapped is not "unbounded": the 64 KB native staging buffer is still a ceiling.
        /// What a budget changes is what happens AT the ceiling. Without one the packer used to
        /// stop dead partway through an id-ordered list, so on a saturated connection the same low
        /// entity ids won every tick and everything above a threshold stopped updating permanently
        /// and silently.</para>
        /// </summary>
        public int MaxSnapshotBytesPerSecondPerPeer = 0;

        // Grace period for a newly-connected peer to send its first AuthMessage before
        // being disconnected as a failed handshake. Checked every tick against EVERY
        // connection regardless of auth state (see ConnectionManager.CheckTimeouts'
        // unauthenticatedOnly param, which NetShiftServer.ProcessTransportEvents now
        // passes true for) - it must cover a real join under bad conditions (e.g. a
        // client whose machine is stalling badly right as it connects), not just a
        // healthy LAN handshake. Matches TimeoutTicks so a slow join gets the same grace
        // period as an already-established connection.
        public int HandshakeTimeoutTicks = 600;
        [UnityEngine.Tooltip("When true, interpolates positions using Catmull-Rom splines for smoother movement, but may cause overshoot on sharp turns.")]
        public bool UseCatmullRomInterpolation = true;

        // Each fragment's wire payload is 8 bytes (tick + fragment index + total fragments
        // + chunk size) plus this many data bytes, and that whole thing has to fit inside
        // one sub-message - which MessageHeader.MAX_PAYLOAD_SIZE (ushort.MaxValue = 65535)
        // caps on both the write side (MessageHeader.Write throws past it) and the read
        // side (MessageRouter.RouteAll silently stops parsing the rest of the datagram
        // past it). The previous default of 65536 already broke this by 8 bytes for any
        // snapshot that actually needed a full-size fragment - such a fragment was
        // rejected/dropped on arrival, not "large but delivered". 65527 is the largest
        // value that still fits: 65527 + 8 = 65535.
        public int MaxFragmentChunkSize = 65527;
        public int MaxFragmentCount = 128;

        /// <summary>
        /// Hard ceiling, in seconds, on any RTT sample this peer will trust - both the
        /// internal clamp RttMonitor applies to a raw ping/pong sample, and the
        /// independent clamp the anti-lag-switch rewind window applies to
        /// PeerConnection.RoundTripTime before using it. Bounds the blast radius of a
        /// bad RTT source (a compromised transport, a forged Pong that slips past
        /// RttMonitor's sequence check, or a future unit-conversion bug) so it can widen
        /// the server's rewind window only up to a designer-chosen ceiling, never
        /// further.
        /// </summary>
        public float MaxCompensatedRttSeconds = 1.0f;

        public EdgeFilterConfig EdgeFilter = new EdgeFilterConfig();
        public ContentFilterConfig ContentFilter = new ContentFilterConfig();

        /// <summary>
        /// Shared secret for shard authentication. Used by both server and shard configs.
        /// </summary>
        public string ShardSecret { get; set; }

        /// <summary>
        /// Optional server password, proven the same way ShardSecret is: HMAC over the connection's
        /// single-use challenge nonce (see ShardAuthUtility, AuthMessage.PasswordProof), never sent
        /// in the clear. Null/empty disables the check entirely - the server does not issue a
        /// challenge nonce for password purposes at all in that case. Used by both server and
        /// client configs, same as ShardSecret.
        /// </summary>
        public string ServerPassword { get; set; }

        public NetShiftConfig Clone()
        {
            var clone = (NetShiftConfig)MemberwiseClone();
            clone.EdgeFilter = EdgeFilter?.Clone();
            clone.ContentFilter = ContentFilter?.Clone();
            return clone;
        }
    }

}
