// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;
using System.Collections.Generic;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Connection
{

    public sealed class PeerConnection : IDisposable
    {

        public readonly uint ConnectionId;

        public PeerState State { get; internal set; }

        public string PeerId { get; internal set; }

        public bool IsShard { get; internal set; }

        /// <summary>
        /// Granted by NetShiftServer.HandleAuth from NetShiftServerConfig.AdminAllowlist, checked
        /// against <see cref="PlayerIdProvenance"/>'s asserted identity - never from anything the
        /// client claims, since AuthMessage carries no role-request field for exactly that reason.
        /// A connection with no transport-asserted identity (Memory/loopback, an unauthenticated
        /// backend) can never be granted this role, regardless of what PlayerId it presents.
        /// </summary>
        public PeerRole Role { get; internal set; } = PeerRole.Player;

        public ulong PlayerId { get; internal set; }

        /// <summary>
        /// Where <see cref="PlayerId"/> came from: null means the client claimed it in its own
        /// AuthMessage and nothing vouches for it; a value means the transport itself asserted this
        /// identity (e.g. a SteamID or a validated netcode.io client_id) and
        /// NetShiftServer.HandleAuth preferred it over whatever the client sent. Downstream code
        /// (admin roles, anti-cheat, logging) uses this to tell a verified identity from an
        /// unverified claim - the trust level travels with the connection because with
        /// multiplexing it varies per connection rather than per server.
        /// </summary>
        public IdentityProvenance? PlayerIdProvenance { get; internal set; }

        /// <summary>
        /// Set once the first successful Auth (or Shard auth) message from this
        /// connection has been processed. A connection that re-sends Auth after this is
        /// true is kicked rather than re-processed: without this guard, one connection
        /// can send Auth repeatedly with incrementing PlayerIds and claim every free
        /// PlayerManager slot, since only the most recently claimed slot is released on
        /// disconnect.
        /// </summary>
        public bool HasAuthenticated { get; internal set; }

        /// <summary>
        /// The single-use nonce issued to this connection via ShardChallengeMessage, or null if
        /// none is currently outstanding. Serves both shard auth (Mac) and password auth
        /// (PasswordProof) - whichever the connecting peer's role needs - since both are HMACs over
        /// the same nonce (see ShardAuthUtility). Cleared as soon as an Auth attempt consumes it
        /// (success or failure) - see NetShiftServer.HandleAuth. A connection retrying auth must
        /// wait for a fresh nonce, which only a new connection ever receives.
        /// </summary>
        public byte[] PendingAuthNonce { get; internal set; }


        /// <summary>
        /// Newest input tick this peer has been credited with delivering, i.e. the newest tick
        /// actually stored in <see cref="InputBuffer"/>. Advanced in NetShiftServer.HandleInput
        /// only once a payload has cleared every gate and been stored, so a marker exists only
        /// where data does. It is the dedupe floor for later arrivals and the tick the native
        /// playout cursor is bootstrapped from.
        /// </summary>
        public uint LastProcessedInputTick { get; internal set; }

        /// <summary>
        /// The input playout cursor: the input tick most recently executed for this peer.
        ///
        /// Owned by the native input cursor (<c>NetShiftCore/src/timing/input_cursor.rs</c>) and
        /// mirrored here every tick by NetShiftServer.ProcessPeerInputs, because three managed
        /// consumers read it: NetShiftServer.GetAckFrame stamps it into every outbound envelope as
        /// the ack frame, ServerSnapshotBroadcaster hands it to the native broadcaster and to
        /// HostAckHistory, and NetShiftPhysics resolves a shooter's rewind tick from it.
        /// </summary>
        public uint LastExecutedInputTick { get; internal set; }

        /// <summary>
        /// True while this peer's playout cursor has no valid position - waiting to be placed, or
        /// re-armed after starvation. Diagnostic mirror of the native cursor's phase, written each
        /// tick by ProcessPeerInputs; nothing decides anything from it.
        ///
        /// Exposed rather than left inside the core because otherwise no managed test could tell
        /// "the peer correctly came to rest" from "the peer never started", and a scenario that
        /// only asserts the absence of movement passes identically in both cases.
        /// </summary>
        public bool IsInputBufferBuffering { get; internal set; }

        /// <summary>
        /// EWMA-smoothed round-trip time in seconds, sourced solely from
        /// NetShiftServer.SampleRoundTripTimes (the transport's own RTT tracking) - this
        /// is the only writer. Starts at -1 (not yet sampled); code reading this before
        /// the first sample should treat a negative value as "unknown" rather than zero.
        /// </summary>
        public float RoundTripTime { get; internal set; } = -1f;

        public float PacketLoss { get; internal set; }

        public uint ConnectedAtTick { get; internal set; }

        public uint LastActivityTick { get; internal set; }

        public object UserData { get; set; }

        public InputBuffer InputBuffer { get; private set; }

        public uint LastAcknowledgedSnapshotTick { get; internal set; }

        public byte[] LastKnownInput { get; internal set; }
        public int LastKnownInputLength { get; internal set; }

        /// <summary>
        /// Client-reported render tick (including sub-tick offset) of the last input actually
        /// executed for this peer. NaN until one has been, which ResolveRewindTick reads as
        /// "unknown" and answers with no rewind at all.
        ///
        /// Ticks that starve replay <see cref="LastKnownInput"/>, so they must replay its render
        /// tick too. InputBuffer.Get reports 0 for a ring-buffer miss, and feeding that literal 0
        /// to the rewind clamp resolved to the oldest tick the anti-lag-switch bound permits -
        /// i.e. every starved tick silently applied the maximum rewind available.
        /// </summary>
        public float LastKnownRenderTick { get; internal set; } = float.NaN;

        public System.Collections.Generic.List<uint> ObserverEntityIds { get; private set; } = new System.Collections.Generic.List<uint>();
        
        /// <summary>
        /// The close range distance (in meters) for Area of Interest calculations.
        /// Configured dynamically by the game layer (e.g. scoping, sneaking, mobile platform scaling).
        /// </summary>
        public float AoiCloseRange;

        /// <summary>
        /// The far range distance (in meters) for Area of Interest calculations.
        /// Configured dynamically by the game layer (e.g. scoping, sneaking, mobile platform scaling).
        /// </summary>
        public float AoiFarRange;

        /// <summary>
        /// Consecutive server ticks this peer's input buffer has come up empty, as of the last
        /// tick. Diagnostic mirror of the native cursor's counter, written each tick by
        /// NetShiftServer.ProcessPeerInputs; the extrapolation cap and the buffering re-arm are
        /// decided in the core against its own copy.
        ///
        /// Read by tests to tell an executed tick from a starved one - a starved tick replays the
        /// previous input's render tick by design, so any measurement of rewind accuracy has to
        /// exclude it.
        /// </summary>
        public int ConsecutiveInputMisses;

        internal Unity.Collections.NativeList<uint> PreviousVisibleEntities;

        /// <summary>
        /// Entities this peer still has to be told about the removal of, paired with the tick the
        /// despawn record was first put on the wire (0 = queued but not yet emitted).
        ///
        /// Snapshots travel unreliably, so a single dropped despawn record would leave a permanent
        /// client-side ghost. Rather than repeating a fixed number of times, entries are re-emitted
        /// every snapshot until the peer acknowledges a snapshot at or after the tick they were
        /// first sent on, which is self-clearing and needs no tuned repeat count.
        /// </summary>
        internal Unity.Collections.NativeList<PendingDespawn> PendingDespawns;

        /// <summary>
        /// Number of entity removals still queued for this peer — emitted but not yet acknowledged.
        /// Diagnostic surface: the despawn records themselves are written into the snapshot by
        /// native code, so this queue is the only thing observable from managed code.
        /// </summary>
        public int PendingDespawnCount => PendingDespawns.IsCreated ? PendingDespawns.Length : 0;

        /// <summary>True if a removal for <paramref name="entityId"/> is queued for this peer.</summary>
        public bool HasPendingDespawn(uint entityId)
        {
            if (!PendingDespawns.IsCreated) return false;
            for (int i = 0; i < PendingDespawns.Length; i++)
            {
                if (PendingDespawns[i].EntityId == entityId) return true;
            }
            return false;
        }

        /// <summary>
        /// Entities this peer could see as of the last completed AOI pass.
        ///
        /// Public for the same reason as <see cref="PendingDespawnCount"/>: the visibility set is
        /// produced by native code, so without this there is no managed-side way to tell "the AOI
        /// correctly reports nothing visible" from "the AOI never ran". A despawn test that only
        /// asserts the absence of a despawn passes identically in both cases - which is exactly how
        /// a vacuous pass hides a real failure.
        /// </summary>
        public int VisibleEntityCount => PreviousVisibleEntities.IsCreated ? PreviousVisibleEntities.Length : 0;

        /// <summary>
        /// True if <paramref name="entityId"/> was in this peer's visible set after the last AOI
        /// pass. Masks the high bit, which the AOI uses to mark an entity as LOD-throttled rather
        /// than absent - a throttled entity is still visible.
        /// </summary>
        public bool WasEntityVisible(uint entityId)
        {
            if (!PreviousVisibleEntities.IsCreated) return false;
            for (int i = 0; i < PreviousVisibleEntities.Length; i++)
            {
                if ((PreviousVisibleEntities[i] & 0x7FFFFFFF) == entityId) return true;
            }
            return false;
        }

        /// <summary>
        /// The set of replication domains this peer observes. The peer receives
        /// snapshots and spawn/despawn events for entities in any of these domains.
        /// Initialized to [0] (global domain only).
        /// </summary>
        public System.Collections.Generic.List<uint> ObservedDomainIds { get; } = new System.Collections.Generic.List<uint> { 0 };



        public PeerConnection(uint connectionId, int maxInputBufferSize)
        {
            ConnectionId = connectionId;
            State = PeerState.Connecting;
            InputBuffer = new InputBuffer(maxInputBufferSize);
            IsInputBufferBuffering = true;
            LastActivityTick = 0;


            PreviousVisibleEntities = new Unity.Collections.NativeList<uint>(256, Unity.Collections.Allocator.Persistent);
            PendingDespawns = new Unity.Collections.NativeList<PendingDespawn>(32, Unity.Collections.Allocator.Persistent);
        }

        public void Dispose()
        {
            if (LastKnownInput != null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(LastKnownInput);
                LastKnownInput = null;
            }
            if (PreviousVisibleEntities.IsCreated) PreviousVisibleEntities.Dispose();
            if (PendingDespawns.IsCreated) PendingDespawns.Dispose();
        }
    }

    /// <summary>
    /// One queued entity removal for a single peer. See <see cref="PeerConnection.PendingDespawns"/>.
    /// </summary>
    internal struct PendingDespawn
    {
        public uint EntityId;

        /// <summary>Tick the record was first emitted on, or 0 if it has not been sent yet.</summary>
        public uint FirstEmittedTick;
    }

    public enum PeerState
    {

        Connecting,

        Connected,

        Disconnecting,

        Disconnected,
    }

    /// <summary>See <see cref="PeerConnection.Role"/>.</summary>
    public enum PeerRole
    {
        Player,
        Admin,
    }
}

