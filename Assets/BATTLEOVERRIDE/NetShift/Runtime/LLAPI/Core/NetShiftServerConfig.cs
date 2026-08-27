// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{

    [System.Serializable]
    public class NetShiftServerConfig : NetShiftConfig
    {


        /// <summary>
        /// Asserted-identity values (see BATTLEOVERRIDE.NetShift.LLAPI.Transport.AssertedIdentity)
        /// trusted to connect as PeerRole.Admin - a raw SteamID64, or a netcode.io connect token's
        /// client_id. Deliberately keyed on what the TRANSPORT vouches for, never on anything the
        /// client claims in its own AuthMessage: admin roles belong at the application layer (this
        /// config), not the transport, per docs/NetShift_Transport_Plan.md, but the identity backing
        /// them still has to come from somewhere a client can't simply assert for itself.
        /// </summary>
        public System.Collections.Generic.HashSet<ulong> AdminAllowlist = new System.Collections.Generic.HashSet<ulong>();

        /// <summary>
        /// Ticks between authority heartbeats. <b>0 (off) by default.</b>
        /// </summary>
        /// <remarks>
        /// <para>
        /// A heartbeat makes silence from the authority <i>mean</i> something. Nothing else this
        /// server sends is guaranteed: the broadcaster skips snapshots with no records, so a settled
        /// world (a lobby, a paused match, a between-rounds screen) is legitimately silent, and pings
        /// are gated on wall-clock rather than ticks. A client measuring silence with no heartbeat
        /// will eventually declare a perfectly healthy but quiet host dead.
        /// </para>
        /// <para>
        /// <b>Off by default because it is not free, and because most deployments do not need it.</b>
        /// Enabling it costs a small datagram per client per interval — and, measured rather than
        /// assumed, it breaks two properties this codebase deliberately holds:
        /// <c>StaticWorld_CostsNothingOnTheWire</c> (a settled world must cost exactly zero, not "a
        /// little"), and interpolation smoothness, because a heartbeat's envelope carries a frame
        /// number that feeds the client's clock estimate and perturbs it under jitter.
        /// </para>
        /// <para>
        /// Most transports detect a lost authority without any of this: renet/netcode.io times a
        /// connection out, Steam raises a connection-closed event, and UTP produces a Disconnect.
        /// <c>NetShiftClient</c> reports those immediately and unconditionally, so the silence timer
        /// is a <i>fallback</i>. Turn heartbeats on when the transport cannot detect loss on its own
        /// (a purely in-memory or custom transport), or when the transport's own timeout is slower
        /// than the migration responsiveness the game wants.
        /// </para>
        /// <para>
        /// 15 ticks (0.25 s at 60 Hz) is a sensible value when enabled: comfortably under the
        /// client's default 120-tick timeout, so several must be missed before a loss is declared.
        /// </para>
        /// </remarks>
        public int AuthorityHeartbeatTicks = 0;

        public int SnapshotRate = 20;

        /// <summary>
        /// When true, snapshots are SENT at <see cref="SnapshotRate"/> instead of every tick.
        ///
        /// Off by default because it is not a free win: today a delta goes out every tick and
        /// SnapshotRate only governs keyframe cadence, so enabling this cuts bandwidth by roughly
        /// tickRate/SnapshotRate but leaves remote entities receiving state only every
        /// ticksPerSnapshot ticks. Without interpolation on the receiving end their motion steps
        /// visibly. Turn this on together with [NetShiftInterpolate] on the position/rotation fields
        /// of your replicated state and InterpolateRemoteEntities on the predicted behaviour.
        /// </summary>
        public bool ThrottleSendsToSnapshotRate = false;

        /// <summary>
        /// Ticks between two consecutive sends, i.e. the spacing of the snapshots a client actually
        /// receives. One when <see cref="ThrottleSendsToSnapshotRate"/> is off, because then a delta
        /// goes out every tick.
        ///
        /// Derived in one place rather than recomputed at each call site: this is the number the
        /// server broadcasts on, AND the stride the native lag compensator has to step its
        /// Catmull-Rom control points by. Those two must be the same number or the server rewinds
        /// along a different curve than the client rendered — see the "stride" paragraph on
        /// <c>HitboxTimeline::get_interpolated_state</c> in <c>NetShiftCore/src/state/lag_comp.rs</c>.
        /// The tangent at p1 is (p2 - p0)/2, so a stride mismatch diverges the two curves
        /// first-order: it does not shrink as the tick rate rises.
        ///
        /// <see cref="NetShiftServer.StartServer"/> refuses to start unless the tick rate divides
        /// evenly by <see cref="SnapshotRate"/>, so this is exact whenever a server is running.
        /// </summary>
        public int TicksPerSnapshot()
        {
            if (!ThrottleSendsToSnapshotRate) return 1;

            float fixedDelta = UnityEngine.Time.fixedDeltaTime;
            if (fixedDelta <= 0f) return 1;

            float tickRate = 1f / fixedDelta;
            int rate = UnityEngine.Mathf.Max(1, SnapshotRate);
            return UnityEngine.Mathf.Max(1, UnityEngine.Mathf.RoundToInt(tickRate / rate));
        }

        public int MaxHitboxHistoryTicks = 128;



        public int MaxConnections = 1024;

        public int MaxPlayers = 1024;
        public uint PlayerTimeoutTicks = 6000;

        /// <summary>
        /// The maximum expected entities on the server.
        /// Used to pre-allocate internal spatial mappings and position collections to avoid runtime garbage collection/re-allocation stutters.
        /// The default value of 10000 is chosen to cover typical massive scale game matches (e.g., MMOs or large-scale battle royales) safely.
        /// </summary>
        public int MaxEntities = 10000;

        /// <summary>
        /// Hard ceiling on how many entities one peer's AOI result may contain in a single tick.
        /// A peer whose candidate set exceeds this has the FURTHEST candidates dropped — the query
        /// keeps the nearest — and those entities receive no update at all that tick.
        ///
        /// <para>Sizes two persistent per-peer buffers in <see cref="ServerSnapshotBroadcaster"/>
        /// (visible ids, and the enter/exit list at twice this), so raising it costs
        /// <c>peers × this × 12</c> bytes of resident native memory. 1024 at 64 peers is ~0.8 MB.</para>
        ///
        /// <para>Read ONCE, when the broadcaster is constructed — changing it on a running server
        /// does nothing until the next one is built, because the buffers it sizes are allocated
        /// there.</para>
        ///
        /// <para>When this limit bites, the broadcaster raises <c>[AOI Backpressure]</c> and the
        /// <c>netshift_server_aoi_backpressure_truncated_count</c> counter. That is worth knowing
        /// about: since the visibility diff is built from the truncated set, a dropped entity is
        /// reported to the client as an EXIT and its replica despawns, so silent AOI truncation
        /// looks like spawn/despawn churn rather than like an entity that is merely late.</para>
        /// </summary>
        public int MaxVisibleEntitiesPerPeer = 1024;

        /// <summary>
        /// Build version this server accepts in AuthMessage.ClientVersion. A mismatched client is
        /// kicked at authentication rather than allowed to connect and desync later on a wire
        /// format it does not share. Set to 0 to accept any version.
        ///
        /// AuthMessage carried this field from the start but nothing ever read it.
        /// </summary>
        public uint RequiredClientVersion = 1;

        /// <summary>
        /// When true, any peer - client OR shard - whose <c>AuthMessage.PrefabManifestHash</c>
        /// disagrees with this server's is kicked at authentication.
        ///
        /// Companion to <see cref="RequiredClientVersion"/>: that gate catches a peer built against
        /// a different wire format, this one catches a peer that shares the wire format but whose
        /// prefab database was scanned from different content - so the same prefab id resolves to a
        /// different prefab on each side. That used to spawn the wrong prefab at the right position
        /// with no error anywhere.
        ///
        /// Shards are included because they resolve prefab ids off the same snapshots clients do
        /// (NetShiftShard extends NetShiftClient and inherits StateReplicator), and because the
        /// scanner emits a single prefab database that every build carries.
        ///
        /// The check is skipped regardless when the server's own manifest hash is 0, i.e. when the
        /// server has no prefab database and there is nothing to validate.
        ///
        /// Turn off only for a deliberately heterogeneous deployment, e.g. a spectator or telemetry
        /// client that never spawns replicated prefabs.
        /// </summary>
        public bool ValidatePrefabManifest = true;

        /// <summary>
        /// Extra slack, in SECONDS, allowed on top of a peer's RTT-derived expected render time
        /// when clamping how far back it may rewind hitboxes. Absorbs ordinary jitter without
        /// widening the anti-lag-switch bound into something exploitable.
        ///
        /// Expressed in seconds deliberately: this was previously a bare `20f` tick literal
        /// duplicated between NetShiftServer and NetShiftPhysics, which meant its real meaning
        /// silently changed with tick rate (400 ms at 50 Hz, 333 ms at 60 Hz) and the two copies
        /// were free to drift apart.
        ///
        /// Read once, by <see cref="NetShiftServer.StartServer"/>, and handed to the native clamp
        /// that applies it. Changing it on a running server does nothing until the next start.
        /// </summary>
        public float LagCompensationLeniencySeconds = 0.4f;

        public int ServerInputBufferTicks = 3;

        /// <summary>
        /// Consecutive ticks a peer's input may be missing before the server re-enters buffering
        /// and re-derives its playout cursor from the newest input actually received.
        ///
        /// Without this the cursor advances unconditionally once per tick forever. A wall-clock
        /// stall on either side (shader compile, level load, GC spike, alt-tab) permanently shifts
        /// the cursor past the newest input, the ring can never be hit again, and the peer replays
        /// one stale input for the rest of the match with no recovery short of reconnecting.
        ///
        /// 8 ticks is ~160 ms at 50 Hz: long enough to ride out ordinary jitter without re-arming,
        /// short enough that a real desync is corrected before it is visible.
        /// </summary>
        public int MaxConsecutiveInputMisses = 8;

        /// <summary>
        /// Consecutive ticks the server will keep replaying a peer's last known input while its
        /// buffer is starved. Past this the peer is given no input at all, so a character whose
        /// client has gone quiet comes to rest instead of running in the last-held direction.
        ///
        /// Must be lower than <see cref="MaxConsecutiveInputMisses"/> to have any effect, since
        /// re-arming resets the miss counter. The two thresholds give three bands: bridge brief
        /// jitter by extrapolating, then stand still, then re-derive the cursor.
        /// </summary>
        public int MaxExtrapolatedInputTicks = 4;

        /// <summary>
        /// Maximum size, in bytes, of a single input sub-command payload accepted from a
        /// client. Payloads larger than this are rejected in HandleInput rather than
        /// stored - without this cap a single oversized payload is later re-parsed as a
        /// long sequence of entityId/length/payload records in ProcessPeerInputs, each
        /// one triggering a full ServerExecuteInput call.
        /// </summary>
        public int MaxInputPayloadBytes = 256;

        /// <summary>
        /// Maximum number of entity input records ProcessPeerInputs will execute per
        /// peer per tick when draining a stored input payload. Bounds the per-tick cost
        /// of a single peer's input regardless of how many records happen to be packed
        /// into the payload.
        /// </summary>
        public int MaxEntitiesPerInputBatch = 8;

        public AoiDimensionMode DimensionMode = AoiDimensionMode.Octree3D;

        /// <summary>
        /// If true, the server will initialize and step physics inside an isolated PhysicsScene.
        /// Mandatory when running multiple concurrent match shards in the same process.
        /// </summary>
        public bool UseIsolatedPhysicsScene = false;

        /// <summary>
        /// The minimum bounds of the game world for spatial partitioning (AOI queries).
        /// Default is -10000 on all axes representing a 20km game world extent.
        /// </summary>
        public UnityEngine.Vector3 WorldBoundsMin = new UnityEngine.Vector3(-10000f, -1000f, -10000f);

        /// <summary>
        /// The maximum bounds of the game world for spatial partitioning (AOI queries).
        /// Default is 10000 on all axes representing a 20km game world extent.
        /// </summary>
        public UnityEngine.Vector3 WorldBoundsMax = new UnityEngine.Vector3(10000f, 1000f, 10000f);

        /// <summary>
        /// Close-range AOI distance, in metres, given to a connection that has not had one set
        /// explicitly. Applied when an entity is first spawned for that connection.
        ///
        /// Lives on the config rather than on the HLAPI runner because the spawn path that reads it
        /// is LLAPI: with the defaults only reachable through <c>NetShiftRunner.Instance</c>, an
        /// LLAPI-only game got 0 for both ranges and every client saw nothing at all.
        /// </summary>
        public float DefaultAoiCloseRange = 1000f;

        /// <summary>
        /// Far-range AOI distance, in metres, for a connection with none set. See
        /// <see cref="DefaultAoiCloseRange"/>.
        /// </summary>
        public float DefaultAoiFarRange = 2000f;
    }
}
