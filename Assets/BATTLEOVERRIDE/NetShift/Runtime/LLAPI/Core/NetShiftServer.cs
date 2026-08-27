// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using System;
using System.Collections.Generic;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using Unity.Collections;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics;
using UnityEngine.Jobs;
using UnityEngine.SceneManagement;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.LLAPI
{
    /// <summary>
    /// Interface for custom Area of Interest (AOI) filtering logic.
    /// To filter out an entity (e.g., due to stealth or teams), set its ID in the peerVisibleEntities array to 0 or uint.MaxValue.
    /// </summary>
    public interface IAoiLogicFilter
    {
        Unity.Jobs.JobHandle ScheduleAoiFilterJob(
            uint tick, 
            int peerCount,
            int maxEntitiesPerPeer,
            Unity.Collections.NativeArray<uint> peerVisibleEntities, 
            Unity.Collections.NativeArray<int> peerVisibleCounts, 
            Unity.Jobs.JobHandle dependency
        );
    }

    public class NetShiftServer : NetShiftPeer
    {
        public static NetShiftServer Instance { get; private set; }
        public NetShiftShard Shard { get; private set; }

        public PlayerManager Players { get; private set; }

        private UnityEngine.PhysicsScene _localPhysicsScene;
        private UnityEngine.SceneManagement.Scene _localScene;

        public UnityEngine.PhysicsScene LocalPhysicsScene => _localPhysicsScene;
        public UnityEngine.SceneManagement.Scene LocalScene => _localScene;

        protected override void OnInitialized()
        {
            Instance = this;
        }

        protected override void OnShutdown()
        {
            if (Instance == this) Instance = null;
            if (_localScene.isLoaded)
            {
                UnityEngine.SceneManagement.SceneManager.UnloadSceneAsync(_localScene);
            }
        }

        public static float RenderTick { get; private set; }

        public override bool IsServer => true;
        public override bool IsClient => false;

        public ConnectionManager Connections { get; private set; }

        // Authenticator removed for Rust native handshake

        private const float STATS_UPDATE_INTERVAL = 1.0f;
        private float lastStatsTime;

        // Simple cap to prevent a burst of transport events in one Poll() (e.g. a
        // connection flooding malformed/duplicate packets) from stalling the server tick
        // indefinitely - mirrors the same reasoning as HandleInput's
        // InputsProcessedThisTick cap.
        private const int MAX_TRANSPORT_EVENTS_PER_TICK = 4096;

        public NetShiftServerConfig ServerConfig => (NetShiftServerConfig)base.Config;

        // -------------------------------------------------------------------------------------
        // Authority transfer (docs/NetShift_Migration_And_Transfer_Plan.md §2.2, D8)
        //
        // MECHANISM, NOT POLICY. This server moves authority when told to. It does not decide when
        // that should happen, who the target should be, or whether a peer that comes back should
        // get authority returned - those are the game's, and a developer building something the
        // brief never imagined (a latency optimiser that reshuffles the host continuously to
        // minimise whole-session RTT) must be able to build it on this without fighting it.
        // -------------------------------------------------------------------------------------

        /// <summary>
        /// The ordered succession this server maintains, highest priority first. Only entries that
        /// have acknowledged readiness are eligible — see <see cref="DesignateSuccessor"/>.
        /// </summary>
        private readonly List<SuccessionCandidate> _succession = new List<SuccessionCandidate>();

        /// <summary>One candidate authority and whether it has finished warming.</summary>
        private sealed class SuccessionCandidate
        {
            public ulong PeerId;
            public HandoffCredential Credential;
            public bool Ready;
        }

        /// <summary>
        /// Raised after this server has handed authority away and stood down. The argument is the
        /// generation the new authority serves at.
        /// </summary>
        public event Action<ulong, uint> OnAuthorityTransferred;

        /// <summary>
        /// Raised when a designated successor reports it is warm and ready to be promoted.
        /// </summary>
        public event Action<ulong> OnSuccessorReady;

        /// <summary>
        /// Hands authority to <paramref name="targetPeerId"/> at generation N+1. Returns false when
        /// the transfer was refused, leaving this server authoritative and unchanged.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>The primitive everything else is built on.</b> Callable at any time, for any reason,
        /// by any policy — a graceful shutdown, a death-detection policy, a latency optimiser, or a
        /// game handing authority back to a host that reconnected (§D9, which needs no special case:
        /// it is an ordinary transfer at a higher generation). It is public API with its own tests
        /// rather than an internal step of death-handling, because a migration strategy the library
        /// did not anticipate has to be able to reach it.
        /// </para>
        /// <para>
        /// Refuses only for reasons of <i>well-formedness</i> — an unknown or unwarmed target, or a
        /// saturated generation counter. It deliberately does not judge whether the target is a
        /// <i>good</i> choice; that is the policy's prerogative.
        /// </para>
        /// </remarks>
        public bool TransferAuthorityTo(ulong targetPeerId)
        {
            if (!IsRunning)
            {
                Logger.Warning($"[Authority] Refusing to transfer to {targetPeerId}: this server is not running.");
                return false;
            }

            var candidate = _succession.Find(c => c.PeerId == targetPeerId);
            if (candidate == null)
            {
                Logger.Warning($"[Authority] Refusing to transfer to {targetPeerId}: not in the succession.");
                return false;
            }

            // The core decides whether this is legal and what generation results. Both checks it
            // makes are ones the managed side cannot do correctly on its own: readiness gating, and
            // refusing to promote into a saturated counter (which would hand authority to a peer
            // whose traffic every other peer then discards).
            uint newGeneration = 0;
            if (NetShiftCoreNative.IsBound && NativeContext != 0)
            {
                newGeneration = NetShiftCoreNative.netshift_authority_plan_transfer(
                    NativeContext, targetPeerId, candidate.Ready ? 1 : 0);
            }

            if (newGeneration == 0)
            {
                Logger.Warning(
                    $"[Authority] Refusing to transfer to {targetPeerId}: the core rejected the plan " +
                    $"(ready={candidate.Ready}). A designated-but-unwarmed successor is the usual cause.");
                return false;
            }

            // Tell every client where to go BEFORE standing down. Ordering matters: once this
            // server stops being authoritative it has nothing anyone should still be acting on, and
            // a client that missed the instruction would have to fall back to its pre-held list.
            var handoff = new HandoffMessage
            {
                TargetPeerId = targetPeerId,
                Credential = candidate.Credential,
                TargetGeneration = newGeneration,
            };
            BroadcastMessage(MessageType.Handoff, handoff, SendMode.Reliable | SendMode.Immediate);

            // Adopt the new generation locally so anything still framed this tick is stamped with
            // it, and so this server's own fence now treats its previous self as superseded.
            RaiseAuthorityGeneration(newGeneration);

            Logger.Info($"[Authority] Transferred authority to peer {targetPeerId} at generation {newGeneration}.");
            OnAuthorityTransferred?.Invoke(targetPeerId, newGeneration);
            return true;
        }

        /// <summary>
        /// Raised after this server has taken authority via <see cref="PromoteToAuthority"/>.
        /// </summary>
        public event Action<uint> OnPromotedToAuthority;

        /// <summary>
        /// Chooses which peers are warm successors. Substitutable wholesale; defaults to
        /// <see cref="DefaultSuccessionPolicy"/> so migration works without configuration.
        /// </summary>
        /// <remarks>
        /// Setting this to null disables automatic succession management entirely, which is a
        /// legitimate choice: a game driving <see cref="DesignateSuccessor"/> and
        /// <see cref="TransferAuthorityTo"/> itself wants no policy second-guessing it.
        /// </remarks>
        public INetShiftSuccessionPolicy SuccessionPolicy { get; set; } = new DefaultSuccessionPolicy();

        /// <summary>
        /// The game's decision about whether to admit an incoming peer. Null admits anyone who
        /// satisfies the built-in build-compatibility and capacity gates.
        /// </summary>
        /// <remarks>
        /// Null by default on purpose: see <see cref="INetShiftAdmissionAuthorizer"/> for why the
        /// library declines to pick a trust model, and for what "null" actually costs on a server
        /// that accepts transfers.
        /// </remarks>
        public INetShiftAdmissionAuthorizer AdmissionAuthorizer { get; set; }

        /// <summary>
        /// How many warm successors <see cref="RefreshSuccession"/> maintains. 2 is "backup and
        /// tertiary" — the brief's convention, not a structural limit.
        /// </summary>
        /// <remarks>
        /// Depth is a priced knob, not a free one: every warm successor carries a full-state stream
        /// and, on a relay, its own live allocation with keepalive. A chain of N survives N−1
        /// consecutive failures without re-warming, and setting this to the peer count makes every
        /// peer warm — which is what a continuous host-shuffler needs and is the same mechanism at
        /// its limit.
        /// </remarks>
        public int SuccessionDepth { get; set; } = 2;

        /// <summary>
        /// Re-applies <see cref="SuccessionPolicy"/> to the current peers, designating newcomers and
        /// dropping peers the policy no longer wants.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Peers already in the chain are <b>not</b> re-designated when they are re-selected. That
        /// is the point of diffing rather than rebuilding: re-designating a warm peer would make it
        /// warm up again — on Unity Relay, request a fresh cloud allocation — and a succession that
        /// churned its allocations every refresh would be worse than no succession at all.
        /// </para>
        /// <para>
        /// Returns whether the chain changed, so a caller can avoid a pointless fan-out.
        /// </para>
        /// </remarks>
        /// <summary>
        /// Membership test written out rather than using <c>Contains</c>: on an
        /// <see cref="IReadOnlyList{T}"/> that name resolves to Unity Collections'
        /// <c>FixedStringMethods.Contains</c> extension unless <c>System.Linq</c> is in scope, which
        /// fails to compile in a way that reads as a type error rather than a name collision.
        /// </summary>
        private static bool SelectionContains(IReadOnlyList<ulong> selection, ulong peerId)
        {
            for (int i = 0; i < selection.Count; i++)
            {
                if (selection[i] == peerId) return true;
            }
            return false;
        }

        public bool RefreshSuccession()
        {
            if (!IsRunning || SuccessionPolicy == null) return false;

            var candidates = new List<AuthorityCandidate>();
            foreach (var conn in Connections.All)
            {
                if (conn == null || conn.PlayerId == 0 || !conn.HasAuthenticated) continue;
                // A shard is a worker node, not a player that can host the session.
                if (conn.IsShard) continue;
                candidates.Add(new AuthorityCandidate(
                    conn.PlayerId,
                    conn.RoundTripTime,
                    conn.ConnectedAtTick,
                    conn.State == PeerState.Connected));
            }

            var selected = SuccessionPolicy.SelectSuccessors(candidates, SuccessionDepth);
            if (selected == null) return false;

            bool changed = false;

            // Drop anyone the policy no longer wants. Done first so a peer that merely moved rank
            // is not removed and re-added.
            for (int i = _succession.Count - 1; i >= 0; i--)
            {
                if (!SelectionContains(selected, _succession[i].PeerId))
                {
                    _succession.RemoveAt(i);
                    changed = true;
                }
            }

            for (int rank = 0; rank < selected.Count; rank++)
            {
                ulong peerId = selected[rank];
                int existing = _succession.FindIndex(c => c.PeerId == peerId);
                if (existing < 0)
                {
                    DesignateSuccessor(peerId, rank);
                    changed = true;
                }
                else if (existing != rank)
                {
                    // Reorder without re-designating: the peer is already warm, and telling it to
                    // warm again would cost it a fresh relay allocation for nothing.
                    var candidate = _succession[existing];
                    _succession.RemoveAt(existing);
                    _succession.Insert(Mathf.Clamp(rank, 0, _succession.Count), candidate);
                    changed = true;
                }
            }

            if (changed) FanOutSuccessionList();
            return changed;
        }

        /// <summary>
        /// Takes authority at <paramref name="generation"/>, continuing the previous authority's
        /// world rather than starting a new one.
        /// </summary>
        /// <param name="generation">
        /// The generation to serve at — normally the <c>TargetGeneration</c> from the
        /// <see cref="HandoffMessage"/>, or the value the death-detection policy computed. Must
        /// supersede whatever this peer currently holds, or the promotion is refused: an authority
        /// serving at a generation nobody considers newest would have all its traffic discarded by
        /// the very fence meant to protect it.
        /// </param>
        /// <param name="continueFromTick">
        /// The tick the previous authority had reached. The world continues from here rather than
        /// restarting at 0 — clients hold state, prediction buffers and ack history indexed by that
        /// timeline, and resetting it would invalidate all three at once.
        /// </param>
        /// <remarks>
        /// <para>
        /// This is what makes migration cheaper than transfer, and the reason is worth stating: a
        /// warm successor has been receiving the host's state all along, so it <b>already shares the
        /// host's entity id space and tick timeline</b>. It continues; it does not reconcile. A
        /// transfer target shares neither, which is the hard half of §3.
        /// </para>
        /// <para>
        /// Returns false when the promotion is refused, leaving this server exactly as it was.
        /// </para>
        /// </remarks>
        /// <summary>
        /// Takes over the world a warm successor's client has been maintaining, then promotes.
        /// </summary>
        /// <param name="source">
        /// The peer whose registry holds the inherited world — on a warm successor, its own
        /// <see cref="NetShiftClient"/>.
        /// </param>
        /// <remarks>
        /// <para>
        /// <b>Nothing is copied, moved or respawned.</b> Entities are <c>MonoBehaviour</c>s living
        /// in the scene, and a <see cref="NetShiftEntityRegistry"/> is an index over them rather
        /// than an owner — <c>Register</c> is pure managed bookkeeping with no native calls at all.
        /// So adoption is: point each entity at its new peer, and index it here. The GameObjects
        /// never move, their transforms are untouched, and their ids are the ones the previous host
        /// issued. That is precisely §2.3's "it already has the host's entity ids and tick, so it
        /// continues rather than restarts".
        /// </para>
        /// <para>
        /// Reassigning <see cref="NetShiftEntity.Peer"/> is what flips role-dependent behaviour:
        /// <c>IsServerMainOwner</c>, <c>HasAuthority</c> and the control checks all branch on the
        /// peer's <i>type</i>, so an entity that was a client-side replica becomes server-authoritative
        /// by that assignment alone.
        /// </para>
        /// <para>
        /// <b>What does not carry over, deliberately:</b> per-peer replication baselines start
        /// empty, which is correct — arriving clients have no baselines either and everything
        /// keyframes, a path already built and tested. Hitbox history also starts empty, so lag
        /// compensation has no rewind depth until <c>MaxHitboxHistoryTicks</c> have accumulated.
        /// That gap is inherent to promotion rather than a defect: the successor was never
        /// recording hitboxes because it was not the authority. It self-heals, and it is worth
        /// knowing about rather than discovering.
        /// </para>
        /// </remarks>
        public bool AdoptWorldFrom(NetShiftPeer source, uint generation, uint continueFromTick)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (ReferenceEquals(source, this))
            {
                throw new ArgumentException("A server cannot adopt its own world.", nameof(source));
            }

            // Snapshot the source's entities before touching anything: Register mutates this
            // server's registry, and the source collection is a live view of its own dictionary.
            var inherited = new List<INetShiftEntity>(source.NetShiftEntities.All);

            foreach (var entity in inherited)
            {
                if (entity == null || entity.NetShiftEntityId == 0) continue;
                if (entity is NetShiftEntity concrete) concrete.Peer = this;
                NetShiftEntities.Register(entity);
            }

            Logger.Info($"[Authority] Adopted {inherited.Count} entities from {source.GetType().Name}.");
            return PromoteToAuthority(generation, continueFromTick);
        }

        public bool PromoteToAuthority(uint generation, uint continueFromTick)
        {
            if (!IsRunning)
            {
                Logger.Error("[Authority] Cannot promote: this server is not running.");
                return false;
            }

            // The fence must accept us as newer, or every peer discards what we send. Asking the
            // core rather than comparing here keeps the one definition of "newer" in one place.
            if (!RaiseAuthorityGeneration(generation))
            {
                Logger.Warning(
                    $"[Authority] Refusing to promote at generation {generation}: it does not supersede " +
                    $"{AuthorityGeneration}. An authority nobody considers newest is an authority " +
                    "whose traffic every peer drops.");
                return false;
            }

            // Continue the timeline. Ticks are the index for client state, prediction buffers and
            // ack history alike, so this is not cosmetic.
            Tick.ContinueFrom(continueFromTick);

            // And continue the id space. Without this the next spawn reissues an id the previous
            // host already gave out - two entities sharing one wire identity, silently.
            uint idFloor = NetShiftEntities.ReseedIdAllocatorAboveRegistered();

            Logger.Info(
                $"[Authority] Promoted to authority at generation {generation}, continuing from tick " +
                $"{continueFromTick} with {NetShiftEntities.Count} entities (next entity id {idFloor}).");

            OnPromotedToAuthority?.Invoke(generation);
            return true;
        }

        /// <summary>
        /// Adds or updates a peer in the succession and tells it to warm up. The peer is not
        /// eligible for promotion until it acknowledges readiness.
        /// </summary>
        /// <param name="rank">
        /// Position in the chain, 0 being first to promote. Clamped into range.
        /// </param>
        /// <remarks>
        /// Depth is the caller's choice and is not limited to "backup and tertiary" — that is the
        /// default policy's convention, not a structure. A game that wants every peer warm (which is
        /// what a continuous host-shuffler needs) designates every peer, and the mechanism is
        /// identical at that limit.
        /// </remarks>
        public void DesignateSuccessor(ulong peerId, int rank)
        {
            if (peerId == 0) throw new ArgumentException("PlayerId 0 is the unassigned sentinel.", nameof(peerId));

            var existing = _succession.Find(c => c.PeerId == peerId);
            if (existing != null) _succession.Remove(existing);

            rank = Mathf.Clamp(rank, 0, _succession.Count);
            _succession.Insert(rank, existing ?? new SuccessionCandidate { PeerId = peerId });

            // PlayerId, not connection id: the succession names durable player identities, because a
            // successor that reconnects keeps its place in the chain while its connection id does not.
            var conn = Connections.All.Find(c => c.PlayerId == peerId);
            if (conn == null)
            {
                Logger.Warning($"[Authority] Designated peer {peerId} is not connected; it will not warm up.");
                return;
            }

            SendMessage(conn.ConnectionId, MessageType.SuccessionDesignate,
                new SuccessionDesignateMessage { Rank = rank, AuthorityGeneration = AuthorityGeneration },
                SendMode.Reliable);
        }

        /// <summary>Removes a peer from the succession entirely.</summary>
        public bool RemoveSuccessor(ulong peerId)
        {
            int removed = _succession.RemoveAll(c => c.PeerId == peerId);
            if (removed > 0) FanOutSuccessionList();
            return removed > 0;
        }

        /// <summary>The current succession, highest priority first, with readiness.</summary>
        public IReadOnlyList<(ulong PeerId, bool Ready)> Succession
            => _succession.ConvertAll(c => (c.PeerId, c.Ready));

        /// <summary>
        /// Sends every client the ordered, ready succession so each holds its own copy before it is
        /// needed. See <see cref="SuccessionListMessage"/> for why this cannot wait until a failure.
        /// </summary>
        public void FanOutSuccessionList()
        {
            var ready = _succession.FindAll(c => c.Ready);
            var entries = new Messages.System.SuccessionEntry[ready.Count];
            for (int i = 0; i < ready.Count; i++)
            {
                entries[i] = new Messages.System.SuccessionEntry
                {
                    PeerId = ready[i].PeerId,
                    Credential = ready[i].Credential,
                };
            }

            BroadcastMessage(MessageType.SuccessionList,
                new SuccessionListMessage { AuthorityGeneration = AuthorityGeneration, Entries = entries },
                SendMode.Reliable);
        }

        private void HandleSuccessionReady(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var msg = NetShiftSerializer.Deserialize<SuccessionReadyMessage>(payload);
            var candidate = _succession.Find(c => c.PeerId == msg.PeerId);
            if (candidate == null)
            {
                Logger.Warning($"[Authority] Peer {msg.PeerId} reported ready but is not in the succession.");
                return;
            }

            if (!msg.Credential.IsWellFormed())
            {
                // A successor that cannot describe how to reach it is not ready, whatever it says.
                // Accepting this would put an undialable entry in every client's pre-held list.
                Logger.Warning($"[Authority] Peer {msg.PeerId} reported ready with a malformed credential; ignoring.");
                return;
            }

            candidate.Credential = msg.Credential;
            candidate.Ready = true;
            Logger.Info($"[Authority] Successor {msg.PeerId} is warm.");
            OnSuccessorReady?.Invoke(msg.PeerId);

            // Every client needs the new entry in hand before it is needed, not after.
            FanOutSuccessionList();
        }

        public event Action<PeerConnection> OnClientReady;

        public event Action<PeerConnection> OnClientLeft;

        public event Action<uint, uint, ArraySegment<byte>, uint, float> OnInputReceived;

        public delegate void CaptureSnapshotDelegate(uint tick, uint connectionId, ref NativeList<byte> outputBuffer);
        public event CaptureSnapshotDelegate OnCaptureSnapshot;
        
        public delegate void HitValidationResponseDelegate(uint requestId, bool isHit, UnityEngine.Vector3 hitPoint, UnityEngine.Vector3 hitNormal, uint hitEntityId, byte hitboxType);
        public event HitValidationResponseDelegate OnHitValidationResponse;

        public IAoiLogicFilter AoiLogicFilter { get; set; }


        private ServerSnapshotBroadcaster _snapshotBroadcaster;
        public uint[] HostAckHistory = new uint[1024];

        // Reused across input packets so deserialization never allocates a reader.
        private readonly BATTLEOVERRIDE.NetShift.LLAPI.Serialization.NetDataReader _inputReader =
            new BATTLEOVERRIDE.NetShift.LLAPI.Serialization.NetDataReader();

        internal void InvokeOnCaptureSnapshot(uint tick, uint connectionId, ref Unity.Collections.NativeList<byte> targetBuffer)
        {
            OnCaptureSnapshot?.Invoke(tick, connectionId, ref targetBuffer);
        }

        public override void Initialize(ITransport transport, NetShiftConfig config, INetworkLogger logger = null)
        {
            if (config == null) config = new NetShiftServerConfig();
            else if (!(config is NetShiftServerConfig)) throw new ArgumentException("NetShiftServer requires NetShiftServerConfig");
            base.Initialize(transport, config, logger);

            if (Prefabs == null)
            {
                Logger.Warning("[NetShift] Server starting with a null Prefabs registry. Replicated spawn requests will fail.");
            }

#if UNITY_EDITOR
            if (NetShiftCoreNative.netshift_security_set_config != null)
#endif
            {
                // Fail SECURE on a null config. `?? false` meant that nulling either filter config
                // silently disabled it, overwriting the Rust side's secure-by-default with the
                // least safe value - the opposite of what an absent configuration should mean.
                NetShiftCoreNative.netshift_security_set_config(
                    NativeContext,
                    (byte)((config.EdgeFilter?.Enabled ?? true) ? 1 : 0),
                    (uint)(config.EdgeFilter?.MaxPacketsPerSecond ?? 1000),
                    (uint)(config.EdgeFilter?.MaxBytesPerSecond ?? 1024*1024),
                    (uint)(config.EdgeFilter?.StrikesBeforeKick ?? 50),
                    (byte)((config.ContentFilter?.Enabled ?? true) ? 1 : 0),
                    (uint)(config.ContentFilter?.MaxPayloadSizeForInput ?? 256),
                    (uint)(config.ContentFilter?.MaxInputsPerSecondPerConnection ?? 80),
                    (uint)(config.ContentFilter?.StrikesBeforeKick ?? 10)
                );
            }

            // Authoritative re-configure now that the real ServerConfig is known -
            // HitboxRewinder.Awake may have already set up the lag compensator with a
            // fallback default if it ran before this Initialize (MonoBehaviour Awake
            // order between separate components isn't guaranteed).
            if (NetShiftCoreNative.IsBound && NativeContext != 0)
            {
                NetShiftCoreNative.netshift_configure_lag_compensator(NativeContext, ServerConfig.MaxHitboxHistoryTicks);

                // The client samples its Catmull-Rom control points at the spacing snapshots
                // actually arrive at; the rewind has to sample at the same spacing or the two run
                // different curves. Optional export: a core that predates it keeps striding by 1,
                // which is exactly today's behaviour, so this cannot regress anything.
                NetShiftCoreNative.TrySetInterpolationStride(NativeContext, ServerConfig.TicksPerSnapshot());

                // Hand the native input cursor its bounds. Once, and here specifically: base
                // .Initialize calls netshift_reset_replication_state, which drops every per-session
                // timing structure including these cursors, so configuring any earlier is undone.
                //
                // The second argument MUST be the capacity actually handed to
                // `new PeerConnection(id, capacity)` - ConnectionManager.AddConnection passes
                // config.MaxInputBufferSize, and `config` there is this same cloned NetShiftConfig,
                // so Config.MaxInputBufferSize is that capacity by construction. It sizes the core's
                // mirror of the ring's occupancy, which applies the same tick % capacity overwrite
                // rule; a different number and the mirror starts reporting slots present that the
                // real ring has already overwritten.
                if (Config.MaxInputBufferSize > MaxMirroredInputRingCapacity)
                {
                    Logger.Error($"[NetShift] MaxInputBufferSize is {Config.MaxInputBufferSize}, above the " +
                                 $"{MaxMirroredInputRingCapacity}-slot ceiling the native input cursor mirrors. " +
                                 "The mirror will be sized smaller than the real input ring and the two will " +
                                 "disagree about which ticks are still present. Lower MaxInputBufferSize.");
                }

                NetShiftCoreNative.netshift_input_cursor_configure(
                    NativeContext,
                    (uint)UnityEngine.Mathf.Max(0, ServerConfig.ServerInputBufferTicks),
                    (uint)UnityEngine.Mathf.Max(1, Config.MaxInputBufferSize),
                    ServerConfig.MaxConsecutiveInputMisses,
                    ServerConfig.MaxExtrapolatedInputTicks);
            }
        }

        /// <summary>
        /// Largest input-ring capacity the native cursor will mirror, from
        /// <c>InputCursorConfig::MAX_RING_CAPACITY</c>. The core clamps to it so a bad config cannot
        /// ask for a gigabyte of occupancy mirror per peer; duplicated here only so the clamp is
        /// reported rather than applied silently.
        /// </summary>
        private const int MaxMirroredInputRingCapacity = 4096;



        public void StartServer()
        {
            Prefabs?.Initialize();
            float tickRateFloat = 1f / UnityEngine.Time.fixedDeltaTime;
            int tickRateInt = UnityEngine.Mathf.RoundToInt(tickRateFloat);
            if (tickRateInt % ServerConfig.SnapshotRate != 0)
            {
                Logger.Error($"[NetShift] Failed to start server! The server tick rate ({tickRateInt} Hz) must be evenly divisible by the configured SnapshotRate ({ServerConfig.SnapshotRate} Hz) to generate keyframes exactly on tick boundaries.");
                return;
            }

            RenderTick = 0f;
            LastRewindResolution = default;
            FloorBoundRewindCount = 0;

            // Hand the native rewind clamp its tuning. Here rather than in Initialize because
            // Time.fixedDeltaTime is the one input that is not on ServerConfig, and a project is
            // free to set its fixed timestep any time before it starts a server; the tick-rate
            // check above has just read the same value, so the two cannot disagree.
            //
            // Unlike the clock controller and the input cursor, this survives
            // netshift_reset_replication_state - the clamp holds tuning and no per-session state,
            // so ordering against Initialize does not matter and re-tuning is all a restart needs.
            //
            // Seconds, not ticks, for the leniency. See NetShiftServerConfig
            // .LagCompensationLeniencySeconds and the header of NetShiftCore/src/timing/rewind.rs.
            if (NetShiftCoreNative.IsBound && NativeContext != 0)
            {
                NetShiftCoreNative.netshift_rewind_clamp_configure(
                    NativeContext,
                    UnityEngine.Time.fixedDeltaTime,
                    (uint)UnityEngine.Mathf.Max(0, ServerConfig.MaxHitboxHistoryTicks),
                    ServerConfig.MaxCompensatedRttSeconds,
                    ServerConfig.LagCompensationLeniencySeconds);
            }

            // Authentication handled natively by renet_netcode in Rust
            // Wait for PeerConnected event from Rust to establish peer.

            if (Connections != null) Connections.Dispose();
            if (Players != null)
            {
                Players.Dispose();
                Players = null;
            }
            Connections = new ConnectionManager(Config);
            _snapshotBroadcaster = new ServerSnapshotBroadcaster(this);
            // We no longer blindly forward OnPeerAuthenticated to OnClientReady here.
            // OnClientReady will be invoked manually in HandleAuth once the AuthMessage provides the PlayerId.
            Connections.OnPeerDisconnected += peer => {
                if (_snapshotBroadcaster != null)
                {
                    _snapshotBroadcaster.OnPeerDisconnected(peer);
                }
                OnClientLeft?.Invoke(peer);
            };

            var serverConfig = (NetShiftServerConfig)Config;
            Players = new PlayerManager(serverConfig.MaxPlayers, serverConfig.PlayerTimeoutTicks);
            Players.OnPlayerAbandoned += HandlePlayerAbandoned;
            

            if (serverConfig.UseIsolatedPhysicsScene)
            {
                UnityEngine.SceneManagement.CreateSceneParameters parameters = 
                    new UnityEngine.SceneManagement.CreateSceneParameters(UnityEngine.SceneManagement.LocalPhysicsMode.Physics3D);
                _localScene = UnityEngine.SceneManagement.SceneManager.CreateScene("NetShift_ServerPhysicsScene", parameters);
                _localPhysicsScene = _localScene.GetPhysicsScene();
            }

            unsafe
            {
                // RustNativeTransport installs the native transport itself, via StartTokioServer.
                //
                // Every OTHER ITransport needs this. Snapshots are written and sent by native code
                // (broadcaster.rs -> SERVER_TRANSPORT.send_packet), and SERVER_TRANSPORT was only
                // ever populated on the tokio path - so a server running on any managed transport
                // broadcast into a None and sent no state at all. Connections, messages and inputs
                // all worked, which is what made it look fine: the only thing missing was
                // replication. That covers the shipped UnityRelayTransport and MultiplexTransport,
                // MemoryTransport, and any ITransport a game supplies of its own.
                //
                // InitializeUnityTransport installs a delegating transport that turns each native
                // send into a SendPacket event; DrainNativeSends below forwards those through
                // Transport. The command already existed and nothing had ever dispatched it.
                if (!(Transport is RustNativeTransport))
                {
                    NetShiftCoreNative.SafeDispatch(
                        NativeContext,
                        NetShiftCoreNative.FfiCommandType.InitializeUnityTransport,
                        null, 0, "InitializeUnityTransport");
                }
            }

            Transport.StartServer();
            IsRunning = true;
            LocalConnectionId = 0;

            Logger.Info("Server started.");
        }

        /// <summary>
        /// The rewind clamp's own account of the last resolution it produced: the tick it landed on,
        /// how deep that rewind is, the floor it was permitted, and which bounds fired. Always
        /// populated after the first resolution, zeroed by <see cref="StartServer"/>.
        ///
        /// Published for the same reason <see cref="NetShiftClient.LastClockUpdate"/> is: the
        /// arithmetic now lives in <c>NetShiftCore/src/timing/rewind.rs</c>, which an integrator
        /// cannot read. "Why did this shot miss a target the shooter saw?" has to stay answerable
        /// without the core's source, and <see cref="NetShiftCoreNative.RewindResolution.FloorTick"/>
        /// plus the flags are the whole answer. Reading this needs no recompile, which the verbose
        /// log below does.
        ///
        /// Overwritten per peer per lag-compensated resolution, so it is a probe and not a log; for
        /// the one question that genuinely needs a total, see <see cref="FloorBoundRewindCount"/>.
        /// </summary>
        public NetShiftCoreNative.RewindResolution LastRewindResolution { get; private set; }

        /// <summary>
        /// How many times the anti-lag-switch floor has moved a peer's claim since
        /// <see cref="StartServer"/>. The countable form of
        /// <c>REWIND_FLAG_FLOOR_BOUND</c>: a rate rather than a sample, which is what a studio
        /// actually needs to answer "is this bound doing anything on my live server, and to whom?"
        ///
        /// Expected to be near zero. An honest peer clears the floor at any latency
        /// (<c>ReplicatedScenarioTests.LagCompensation_RewindsToRenderedPosition_*</c> and the
        /// core's own <c>honest_client_is_never_clamped_at_any_latency</c> both assert it), so a
        /// population with a non-trivial rate here is a population containing either a lag switch
        /// or a link far worse than the leniency was tuned for - and those are distinguishable by
        /// whether the same peers keep appearing.
        /// </summary>
        public uint FloorBoundRewindCount { get; private set; }

        /// <summary>
        /// Resolves the historical tick a peer is permitted to rewind to, clamping its
        /// self-reported render tick between the newest tick and an RTT-derived floor.
        ///
        /// The bound itself lives in <c>NetShiftCore/src/timing/rewind.rs</c> — pure arithmetic over
        /// ticks, seconds and a measured RTT, with no engine concept in it. What stays here is the
        /// engine glue: where the tick and the RTT come from, and what the answer is used for.
        ///
        /// <c>requestedRenderTick</c> is the instant the client reports having actually DRAWN, on
        /// this server's timeline — see <c>NetShiftClient.ReportedRenderTick</c>. It is not an
        /// estimate derived from the client's own clock; one of those leads this timeline on
        /// purpose, so it arrived here newer than server-now and resolved to <paramref name="tick"/>
        /// at every ping, which is why this bound went years without being observed doing anything.
        ///
        /// Bounding a claimed rewind against measured RTT is the anti-lag-switch check — a client
        /// cannot buy extra rewind by lying about when it rendered. That is why
        /// <see cref="PeerConnection.RoundTripTime"/> goes across raw, negative "not measured yet"
        /// sentinel included: the core must see the measurement, including its absence, rather than
        /// a value this side has already decided something about.
        ///
        /// Single entry point shared by ProcessPeerInputs and the NetShiftPhysics per-player
        /// overload; these were previously duplicated blocks with their own copies of the leniency
        /// literal.
        /// </summary>
        public float ResolveRewindTick(PeerConnection peer, uint tick, float requestedRenderTick)
        {
            // No core, or a null `out` / panic on the other side: no rewind. That is the safe
            // direction and the same one the core itself takes for a request it cannot trust —
            // garbage buys no compensation rather than unbounded compensation. It is not a managed
            // reimplementation of the bound and must never become one; a server whose clamp is
            // missing compensates nobody, loudly, instead of compensating everybody, silently.
            if (!NetShiftCoreNative.IsBound || NativeContext == 0) return tick;

            if (NetShiftCoreNative.netshift_resolve_rewind_tick(
                    NativeContext,
                    tick, requestedRenderTick, peer.RoundTripTime, out var resolution) == 0)
            {
                return tick;
            }

            LastRewindResolution = resolution;
            if (resolution.FloorBound) FloorBoundRewindCount++;

#if NetShift_VERBOSE
            Logger.Verbose(
                $"[Rewind] peer={peer.ConnectionId} tick={tick} requested={requestedRenderTick:F2}t " +
                $"rtt={peer.RoundTripTime:F4}s -> render={resolution.RenderTick:F2}t " +
                $"depth={resolution.RewindTicks:F2}t floor={resolution.FloorTick:F2}t " +
                $"flags=0x{resolution.Flags:X}" +
                (resolution.FloorBound ? " FLOOR-BOUND" : string.Empty));
#endif

            return resolution.RenderTick;
        }

        /// <summary>
        /// Moves a spawned or recycled entity into the server's isolated physics scene when one is
        /// in use. Without this the scene stayed empty, so enabling UseIsolatedPhysicsScene routed
        /// every authoritative query (NetShiftPhysicsExtensions.GetActivePhysicsScene) into a scene
        /// containing nothing — characters fell through the world and no shot ever hit.
        /// </summary>
        public override void MoveIntoSimulationScene(UnityEngine.GameObject go)
        {
            if (!ServerConfig.UseIsolatedPhysicsScene || go == null || !_localScene.isLoaded) return;

            // SceneManager.MoveGameObjectToScene rejects non-root objects, so move the root.
            var root = go.transform.root != null ? go.transform.root.gameObject : go;
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root, _localScene);
        }

        /// <summary>
        /// Server post-tick work: player bookkeeping, snapshot broadcast, and the isolated physics
        /// step. Runs after the tick has executed and advanced, preserving the previous ordering.
        ///
        /// Lives here rather than in a FixedUpdate override so that PlaybackTick drives it too.
        /// </summary>
        /// <summary>
        /// Sends the authority heartbeat on its tick cadence, so that a client measuring silence is
        /// measuring something real. See <see cref="NetShiftServerConfig.AuthorityHeartbeatTicks"/>.
        /// </summary>
        /// <remarks>
        /// Broadcast rather than per-connection because every authenticated peer needs it and the
        /// output buffer coalesces a broadcast into one datagram per client anyway. Unreliable
        /// because a lost heartbeat is not worth retransmitting — the next one is 15 ticks away and
        /// the timeout is eight times that, so losing one costs nothing and retransmitting it would
        /// put stale liveness evidence on the wire.
        /// </remarks>
        private void TickAuthorityHeartbeat()
        {
            int interval = ServerConfig.AuthorityHeartbeatTicks;
            if (interval <= 0) return;
            if (Tick.CurrentTick % (uint)interval != 0) return;
            if (Connections == null || Connections.Authenticated.Count == 0) return;

            BroadcastMessage(MessageType.Heartbeat, SendMode.Unreliable);
        }

        protected override void PostTick()
        {
            if (!IsRunning) return;

            TickAuthorityHeartbeat();

            if (Players != null)
            {
                Players.Tick(Tick.CurrentTick);
            }

            // SnapshotRate throttling is opt-in via ServerConfig.ThrottleSendsToSnapshotRate.
            //
            // With it off (the default) a delta goes out every tick and SnapshotRate only decides
            // how often a full keyframe is emitted, so bandwidth is roughly tickRate/SnapshotRate
            // times what the inspector implies. With it on, sends drop to the configured rate - but
            // remote entities then only receive state every ticksPerSnapshot ticks, so anything
            // watching them needs real interpolation or their motion visibly steps.
            //
            // Hence the opt-in: turning this on without [NetShiftInterpolate] fields on the
            // replicated state trades bandwidth for visible stutter, and that is a decision the game
            // makes, not a default the library imposes.
            if (Tick.CurrentTick > 0 && _snapshotBroadcaster != null)
            {
                bool due = true;
                if (ServerConfig.ThrottleSendsToSnapshotRate)
                {
                    // Same helper the native lag compensator's control-point stride is derived from,
                    // deliberately: the cadence sends actually go out on and the stride the rewind
                    // samples at have to be one number, not two formulas that agree today.
                    due = (Tick.CurrentTick % (uint)ServerConfig.TicksPerSnapshot()) == 0;
                }

                if (due)
                {
                    _snapshotBroadcaster.Broadcast(Tick.CurrentTick);
                    DrainNativeSends();
                }
            }

            if (ServerConfig.UseIsolatedPhysicsScene)
            {
                UnityEngine.Physics.SyncTransforms();
                _localPhysicsScene.Simulate(UnityEngine.Time.fixedDeltaTime);
            }
        }

        // Sized for one snapshot datagram. A larger native event reports the size it needs and is
        // dropped rather than truncated - a half-written snapshot would decode as garbage records.
        private byte[] _nativeSendBuffer = new byte[64 * 1024];

        /// <summary>
        /// Forwards packets the native broadcaster produced into the managed transport.
        ///
        /// Only used when the transport is NOT RustNativeTransport, which drains the same queue
        /// itself. See the note in StartServer: without this the native side has nowhere to send
        /// and replication is silently absent.
        /// </summary>
        private unsafe void DrainNativeSends()
        {
            if (Transport is RustNativeTransport) return;
#if UNITY_EDITOR
            if (NetShiftCoreNative.netshift_poll_event == null) return;
#endif
            if (NativeContext == 0) return;

            fixed (byte* bufferPtr = _nativeSendBuffer)
            {
                int eventType = 0;
                uint connectionId = 0;
                byte channelId = 0;
                int dataLen = 0;

                // Bounded so a runaway native queue cannot stall the tick loop indefinitely.
                for (int guard = 0; guard < 4096; guard++)
                {
                    int pollResult = NetShiftCoreNative.netshift_poll_event(
                        NativeContext, &eventType, &connectionId, &channelId,
                        bufferPtr, _nativeSendBuffer.Length, &dataLen);

                    if (pollResult == 0) break;

                    if (pollResult == -2)
                    {
                        Logger.Warning($"[NetShift] Native send of {dataLen} bytes exceeds the " +
                                       $"{_nativeSendBuffer.Length}-byte forwarding buffer; packet dropped.");
                        continue;
                    }

                    if (eventType != (int)NetShiftCoreNative.FfiEventType.SendPacket) continue;
                    if (dataLen <= 0 || dataLen > _nativeSendBuffer.Length) continue;

                    // channel 0 is the reliable channel in channel_from_id's mapping; everything
                    // else the broadcaster emits is unreliable snapshot traffic.
                    var mode = channelId == 0 ? SendMode.Reliable : SendMode.Unreliable;
                    Transport.Send(connectionId, new System.ArraySegment<byte>(_nativeSendBuffer, 0, dataLen), mode);
                }
            }
        }

        protected override void ProcessTransportEvents()
        {
            if (Connections != null)
            {
                // unauthenticatedOnly: true - this is specifically the failed-handshake
                // check. Without the filter, an already-authenticated peer having a brief
                // stall got disconnected against this short threshold instead of the
                // general TimeoutTicks check below (in OnTick), which is what's meant to
                // police it.
                Connections.CheckTimeouts(Tick.CurrentTick, (uint)ServerConfig.HandshakeTimeoutTicks, unauthenticatedOnly: true);
                var timedOut = Connections.GetTimedOutConnections();

                for (int j = 0; j < timedOut.Count; j++)
                {
                    uint connId = timedOut[j];
                    Logger.Warning($"Peer {connId} handshake timed out. Disconnecting.");
                    
                    var kickMsg = new KickMessage
                    {
                        Reason = "Handshake timeout"
                    };
                    SendMessage(connId, MessageType.Kicked, kickMsg, SendMode.Reliable);
                    Transport.Disconnect(connId);
                    Connections.RemoveConnection(connId);
                }
            }

            int totalTransportEvents = transportEvents.Count;
            int processableTransportEvents = totalTransportEvents;
            if (totalTransportEvents > MAX_TRANSPORT_EVENTS_PER_TICK)
            {
                Logger.Warning($"Received {totalTransportEvents} transport events this tick, exceeding the cap of {MAX_TRANSPORT_EVENTS_PER_TICK}; processing the first {MAX_TRANSPORT_EVENTS_PER_TICK} and dropping the rest.");
                processableTransportEvents = MAX_TRANSPORT_EVENTS_PER_TICK;
            }

            for (int i = 0; i < totalTransportEvents; i++)
            {
                var evt = transportEvents[i];

                if (i >= processableTransportEvents)
                {
                    // Beyond the cap - still return this event's pooled buffer, just skip
                    // actually processing it.
                    if (evt.Data.Array != null) evt.Dispose();
                    continue;
                }

                switch (evt.Type)
                {
                    case TransportEventType.Connected:
                        if (!(Transport is RustNativeTransport))
                        {
#if UNITY_EDITOR
                            if (NetShiftCoreNative.netshift_security_peer_connected != null)
#endif
                            {
                                NetShiftCoreNative.netshift_security_peer_connected(NativeContext, evt.ConnectionId);
                            }
                        }
                        OnPeerConnected(evt.ConnectionId);
                        break;
 
                    case TransportEventType.Disconnected:
                        if (!(Transport is RustNativeTransport))
                        {
#if UNITY_EDITOR
                            if (NetShiftCoreNative.netshift_security_peer_disconnected != null)
#endif
                            {
                                NetShiftCoreNative.netshift_security_peer_disconnected(NativeContext, evt.ConnectionId);
                            }
                        }
                        OnPeerDisconnected(evt.ConnectionId);
                        if (Players != null) Players.HandleDisconnect(evt.ConnectionId, Tick.CurrentTick);
                        break;
 
                    case TransportEventType.DataReceived:
                        if (!(Transport is RustNativeTransport))
                        {
                            unsafe
                            {
                                fixed (byte* ptr = evt.Data.Array)
                                {
                                    byte* dataPtr = ptr + evt.Data.Offset;
                                    int pass = 1;
#if UNITY_EDITOR
                                    if (NetShiftCoreNative.netshift_security_check_packet != null)
#endif
                                    {
                                        pass = NetShiftCoreNative.netshift_security_check_packet(NativeContext, evt.ConnectionId, dataPtr, evt.Data.Count);
                                    }
                                    if (pass == 2)
                                    {
                                        // Content filter hit strikes_before_kick - the
                                        // connection must be fully disconnected, not just
                                        // have this one packet dropped, or it can keep
                                        // sending indefinitely and never actually get
                                        // kicked. Kick() also sends a KickMessage first,
                                        // matching the pattern used elsewhere for reasoned
                                        // rejections (e.g. HandleAuth).
                                        if (evt.Data.Array != null) evt.Dispose();
                                        Kick(evt.ConnectionId, "Content filter violation");
                                        break;
                                    }
                                    if (pass == 0)
                                    {
                                        if (evt.Data.Array != null) evt.Dispose();
                                        break;
                                    }
                                }
                            }
                        }

                        var peer = Connections?.GetByConnectionId(evt.ConnectionId);
                        if (peer != null)
                        {
                            peer.LastActivityTick = Tick.CurrentTick;
                        }

                        Stats.BytesReceivedThisTick += evt.Data.Count;
                        Stats.TotalBytesReceived += evt.Data.Count;
                        
                        int messageCount = Router.RouteAll(peer, evt.ConnectionId, evt.Data);
                        Stats.MessagesReceivedThisTick += messageCount;
                        
                        if (evt.Data.Array != null)
                        {
                            evt.Dispose();
                        }
                        break;
                }
            }
            transportEvents.Clear();
        }

        protected override void OnTick(uint tick)
        {

            Connections.CheckTimeouts(tick, (uint)ServerConfig.TimeoutTicks);
            var timedOut = Connections.GetTimedOutConnections();
            for (int i = 0; i < timedOut.Count; i++)
            {
                uint connId = timedOut[i];
                Logger.Info($"Connection {connId} timed out.");
                Kick(connId, "Timed out");
            }

            // Sampled unconditionally every tick (not gated to STATS_UPDATE_INTERVAL) and
            // before ProcessPeerInputs specifically because ProcessPeerInputs' lag-comp
            // rewind-window math reads peer.RoundTripTime - gating this to once/second
            // meant that math ran against up to a second of stale RTT.
            SampleRoundTripTimes();

            ProcessPeerInputs(tick);

            foreach (var peer in Connections.Authenticated)
            {
                if (peer.LastProcessedInputTick > 0)
                {
                    SendMessage(peer.ConnectionId, MessageType.Ack, SendMode.Unreliable);
                }
            }

            Rewinder.RecordTick(tick);



            UpdateNetworkStats();
        }



        /// <summary>
        /// Plays one tick of each peer's input out of its ring.
        ///
        /// The cursor and its starvation state machine live in
        /// <c>NetShiftCore/src/timing/input_cursor.rs</c> - bootstrapping, the burst skip, the
        /// extrapolate/hold/re-arm bands and the resync mark are all decided there. This method
        /// asks what to do and does it. Everything it does is engine-shaped: reading opaque bytes
        /// out of the managed ring, and driving prediction against them.
        /// </summary>
        private void ProcessPeerInputs(uint tick)
        {
            if (!NetShiftCoreNative.IsBound || NativeContext == 0) return;

            foreach (var peer in Connections.Authenticated)
            {
                if (peer.LastProcessedInputTick == 0)
                    continue;

                if (NetShiftCoreNative.netshift_input_cursor_advance(
                        NativeContext,
                        peer.ConnectionId, peer.LastProcessedInputTick, tick, out var cursor) == 0)
                {
                    // The core writes `cursor` only on a non-zero return, so there is nothing to
                    // act on and no basis for moving this peer's playout on.
                    continue;
                }

                var action = (NetShiftCoreNative.CursorAction)cursor.Action;

                // GetAckFrame, ServerSnapshotBroadcaster and NetShiftPhysics all read
                // LastExecutedInputTick, so the managed copy has to keep tracking the core's cursor
                // even though nothing in this method decides anything from it any more.
                peer.LastExecutedInputTick = cursor.CursorTick;
                peer.ConsecutiveInputMisses = cursor.ConsecutiveMisses;
                peer.IsInputBufferBuffering =
                    action != NetShiftCoreNative.CursorAction.Execute &&
                    action != NetShiftCoreNative.CursorAction.Extrapolate &&
                    action != NetShiftCoreNative.CursorAction.Hold;

                if ((cursor.Flags & NetShiftCoreNative.CURSOR_FLAG_CLAMPED) != 0)
                {
                    Logger.Warning($"Peer {peer.ConnectionId} input cursor derived from tick " +
                                   $"{peer.LastProcessedInputTick} was too far from server tick {tick}; " +
                                   $"clamped onto the server timeline at {cursor.CursorTick}.");
                }

                if (action == NetShiftCoreNative.CursorAction.Rearm)
                {
                    Logger.Warning($"Peer {peer.ConnectionId} input starved past the miss cap; " +
                                   "re-arming input buffering to resynchronise the cursor.");
                    continue;
                }

                // Idle, Buffering and Hold all execute nothing.
                if (action != NetShiftCoreNative.CursorAction.Execute &&
                    action != NetShiftCoreNative.CursorAction.Extrapolate)
                {
                    continue;
                }

                bool isExtrapolated = action == NetShiftCoreNative.CursorAction.Extrapolate;
                float subTickOffset = 0f;

                if (!isExtrapolated)
                {
                    var exactInput = peer.InputBuffer.Get(cursor.CursorTick, out subTickOffset, out float inputRenderTick);

                    // Execute is only returned when the core's occupancy mirror says this slot holds
                    // an executable payload, so a miss here means the mirror and the real ring have
                    // drifted - the one failure netshift_input_cursor_record_input exists to prevent.
                    // Loud, because every playout decision after it is made against a wrong picture.
                    if (exactInput.Count < 4)
                    {
                        Logger.Error($"Peer {peer.ConnectionId}: the input cursor asked to execute tick " +
                                     $"{cursor.CursorTick} but the ring holds {exactInput.Count} bytes there. " +
                                     "The core's occupancy mirror has diverged from the managed input ring - " +
                                     "check that netshift_input_cursor_record_input is called with the same " +
                                     "tick and length as InputBuffer.Store, and that " +
                                     "netshift_input_cursor_configure was given the ring's real capacity.");
                        continue;
                    }

                    // Only an input that is actually present carries a render tick. InputBuffer.Get
                    // reports 0 for a ring-buffer miss, and 0 is a legitimate absolute tick, so
                    // feeding it straight to the clamp resolved every starved tick to the oldest
                    // tick the anti-lag-switch bound allows - the maximum rewind, applied precisely
                    // when the server knows least. Starved ticks replay LastKnownInput, so they
                    // replay its render tick as well; before any input has arrived it is NaN, which
                    // ResolveRewindTick answers with no rewind.
                    peer.LastKnownRenderTick = inputRenderTick + subTickOffset;

                    if (peer.LastKnownInput != null)
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(peer.LastKnownInput);
                    }

                    byte[] copy = System.Buffers.ArrayPool<byte>.Shared.Rent(exactInput.Count);
                    System.Buffer.BlockCopy(exactInput.Array, exactInput.Offset, copy, 0, exactInput.Count);
                    peer.LastKnownInput = copy;
                    peer.LastKnownInputLength = exactInput.Count;
                }

                // === Server-Side Lag Compensation Validation ===
                RenderTick = ResolveRewindTick(peer, tick, peer.LastKnownRenderTick);

                if (peer.LastKnownInput == null || peer.LastKnownInputLength < 6)
                    continue;

                int offset = 0;
                int entriesThisTick = 0;
                // Bounds the cost of a single peer's input to a fixed number of entity
                // records per tick, regardless of how many are packed into the stored
                // payload (HandleInput's MaxInputPayloadBytes check caps the payload's
                // total size, but a small per-record size still allows many records
                // within that cap - this is the second, independent bound).
                while (offset + 6 <= peer.LastKnownInputLength && entriesThisTick < ServerConfig.MaxEntitiesPerInputBatch)
                {
                    entriesThisTick++;
                    uint entityId = System.BitConverter.ToUInt32(peer.LastKnownInput, offset);
                    offset += 4;
                    ushort payloadLen = System.BitConverter.ToUInt16(peer.LastKnownInput, offset);
                    offset += 2;

                    if (offset + payloadLen > peer.LastKnownInputLength)
                    {
                        Logger.Warning($"Malformed input batch from Peer {peer.ConnectionId}: length exceeds buffer.");
                        break;
                    }

                    var commandPayload = new System.ArraySegment<byte>(peer.LastKnownInput, offset, payloadLen);
                    offset += payloadLen;

                    if (NetShiftEntities.TryGet(entityId, out var entity))
                    {
                        if (!Players.TryGetPlayerByConnectionId(peer.ConnectionId, out var player) || entity.ControllerId != player.PlayerId)
                        {
                            ulong maliciousPlatform = Players.TryGetPlayerByConnectionId(peer.ConnectionId, out var p) ? p.PlayerId : 0;
                            Logger.Warning($"Input Hijack Attempt! Peer {peer.ConnectionId} (PlayerId: {maliciousPlatform}) tried to execute input on Entity {entityId} controlled by {entity.ControllerId}");
                            continue;
                        }

                        // Cached accessor, not GetComponent: this runs per input per peer per tick.
                        var prediction = entity.EntityPrediction;
                        if (prediction != null)
                        {
                            prediction.ServerExecuteInput(commandPayload, tick, isExtrapolated);
                        }
                    }

                    OnInputReceived?.Invoke(peer.ConnectionId, entityId, commandPayload, tick, subTickOffset);
                }
            }
        }

        // EWMA smoothing factor for peer.RoundTripTime. Lag compensation's rewind-window
        // math (ProcessPeerInputs) reads this directly every tick, so an instantaneous
        // overwrite let a single noisy transport-level sample momentarily blow the rewind
        // window wide open or shut; smoothing trades a little responsiveness for a value
        // that doesn't jitter tick-to-tick.
        private const float ROUND_TRIP_TIME_EWMA_ALPHA = 0.1f;

        // The sole writer of PeerConnection.RoundTripTime (see its doc comment). Sampled
        // unconditionally every tick, unlike the rest of UpdateNetworkStats' stats which
        // stay throttled to STATS_UPDATE_INTERVAL - RTT specifically can't wait a second
        // to update since ProcessPeerInputs depends on a fresh value every tick.
        private void SampleRoundTripTimes()
        {
            foreach (var conn in Connections.Authenticated)
            {
                float sample = Transport.GetRoundTripTime(conn.ConnectionId);
                conn.RoundTripTime = conn.RoundTripTime < 0f
                    ? sample // first sample for this connection - nothing to blend with yet
                    : conn.RoundTripTime + (sample - conn.RoundTripTime) * ROUND_TRIP_TIME_EWMA_ALPHA;
            }
        }

        private void UpdateNetworkStats()
        {
#if UNITY_EDITOR
            if (NetShiftCoreNative.netshift_dispatch_command != null)
#endif
            {
                unsafe
                {
                    NetShiftCoreNative.FfiNetworkStats ffiStats = default;
                    int success = NetShiftCoreNative.SafeDispatch(NativeContext, NetShiftCoreNative.FfiCommandType.QueryStats, &ffiStats, sizeof(NetShiftCoreNative.FfiNetworkStats), "QueryStats");
                    if (success == 1)
                    {
                        Stats.BytesSentThisTick += (long)ffiStats.BytesSent;
                        Stats.MessagesSentThisTick += (int)ffiStats.MessagesSent;
                        Stats.TotalBytesSent += (long)ffiStats.BytesSent;
                    }
                }
            }

            if (UnityEngine.Time.unscaledTime - lastStatsTime >= STATS_UPDATE_INTERVAL)
            {
                lastStatsTime = UnityEngine.Time.unscaledTime;
                Stats.ConnectionCount = Connections.Count;
                float totalRtt = 0f;
                float totalLoss = 0f;
                int connCount = 0;

                foreach (var conn in Connections.Authenticated)
                {
                    // RoundTripTime itself is sampled/smoothed unconditionally every tick
                    // by SampleRoundTripTimes - only aggregate it here, don't re-fetch it.
                    conn.PacketLoss = Transport.GetPacketLoss(conn.ConnectionId);
                    if (conn.RoundTripTime >= 0f) totalRtt += conn.RoundTripTime;
                    totalLoss += conn.PacketLoss;
                    connCount++;
                }

                if (connCount > 0)
                {
                    Stats.AverageRTT = totalRtt / connCount;
                    Stats.AveragePacketLoss = totalLoss / connCount;
                }
            }
        }

        internal byte[] sharedSendBuffer = new byte[131072];

        internal void EnsureSendBufferSize(int requiredSize)
        {
            if (sharedSendBuffer.Length < requiredSize)
            {
                int newSize = sharedSendBuffer.Length * 2;
                while (newSize < requiredSize) newSize *= 2;
                sharedSendBuffer = new byte[newSize];
            }
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();

        }

        protected override void OnPeerConnected(uint connectionId)
        {
            var peer = Connections.AddConnection(connectionId, Tick.CurrentTick);
            if (peer == null)
            {
                Logger.Warning($"Connection {connectionId} rejected: server full");
                Transport.Disconnect(connectionId);
                return;
            }

            Transport.SetConnectionToken(connectionId, peer);

            Logger.Info($"Peer {connectionId} connected (Rust natively authenticated)");
            
            // With Rust renet_netcode, connection events imply successful authentication.
            // We just authenticate them immediately in C#.
            Connections.Authenticate(connectionId, connectionId.ToString());
            
            var welcomeMsg = new WelcomeMessage
            {
                ServerTick = Tick.CurrentTick,
                PeerId = connectionId.ToString()
            };
            SendMessage(connectionId, MessageType.Welcome, welcomeMsg, SendMode.Reliable);

            // Issue a single-use auth challenge to every connection when either shard auth or a
            // server password is configured - a regular client with no password configured simply
            // never responds to it (no handler registered for the case, or the handler declines
            // once it sees ServerPassword is empty on its own side; see
            // NetShiftClient.HandlePasswordChallenge). Skipped entirely when neither is configured,
            // since no Mac/PasswordProof could ever verify successfully anyway.
            if (!string.IsNullOrEmpty(ServerConfig.ShardSecret) || !string.IsNullOrEmpty(ServerConfig.ServerPassword))
            {
                peer.PendingAuthNonce = ShardAuthUtility.GenerateNonce();
                var challengeMsg = new ShardChallengeMessage { Nonce = peer.PendingAuthNonce };
                SendMessage(connectionId, MessageType.ShardChallenge, challengeMsg, SendMode.Reliable);
            }
        }

        protected override void OnPeerDisconnected(uint connectionId)
        {
            Logger?.Info($"Peer {connectionId} disconnected");
            Connections?.RemoveConnection(connectionId);

#if UNITY_EDITOR
            if (NetShiftCoreNative.netshift_prune_peer_replication != null)
#endif
            {
                NetShiftCoreNative.netshift_prune_peer_replication(NativeContext, connectionId);
            }

            // Both of these are keyed per connection and neither is bounded by anything, so
            // omitting them means the cursor table and the RTT maps grow for the life of the
            // process under ordinary connection churn. The managed RTT monitor these replaced had
            // a RemoveConnection nothing ever called, and did exactly that.
            if (NetShiftCoreNative.IsBound)
            {
                NetShiftCoreNative.netshift_input_cursor_remove_peer(NativeContext, connectionId);
                NetShiftCoreNative.netshift_rtt_remove_connection(NativeContext, connectionId);
            }
        }

        protected override void RegisterInternalHandlers()
        {
            // Router.Register(MessageType.AuthRequest, HandleAuthRequest); // Handled natively in Rust
            Router.Register(MessageType.Auth, HandleAuth);
            Router.Register(MessageType.Input, HandleInput);
            // NetShiftClient sends a bare Ack on every tick it has no input to send, precisely so
            // snapshot acknowledgement keeps flowing for an idle client. Nothing was registered to
            // receive it: the server logged "sent unregistered message type Ack" and dropped it, so
            // LastAcknowledgedSnapshotTick was only ever advanced by HandleInput. A client that
            // sends no input therefore never acknowledged anything, which left every ack-gated
            // despawn re-emitting forever and pinned the delta baseline at 0 so every snapshot that
            // peer received was a full keyframe.
            Router.Register(MessageType.Ack, HandleAck);
            Router.Register(MessageType.Ping, HandlePingWrapper);
            Router.Register(MessageType.Pong, HandlePongWrapper);
            Router.Register(MessageType.ShardStatePayload, HandleShardStatePayload);
            Router.Register(MessageType.HitValidationResponse, HandleHitValidationResponse);
            Router.Register(MessageType.ShardEntitySpawnRequest, HandleShardEntitySpawnRequest);
            Router.Register(MessageType.SuccessionReady, HandleSuccessionReady);
        }

        /// <summary>
        /// Advances a peer's acknowledged snapshot tick. Shared by <see cref="HandleInput"/> and
        /// <see cref="HandleAck"/> so the two cannot drift - the bug this consolidates was exactly
        /// one path having the logic and the other not existing.
        ///
        /// A reported 0 resets the baseline: that is the client asking for a keyframe after losing
        /// the snapshot it was deltaing against. Anything newer than the server's own tick is
        /// ignored rather than trusted, since it comes from the client.
        /// </summary>
        private void ApplySnapshotAck(PeerConnection peer, uint lastSnapshotTick)
        {
            if (lastSnapshotTick == 0)
            {
                peer.LastAcknowledgedSnapshotTick = 0;
            }
            else if (TickManager.IsNewer(lastSnapshotTick, peer.LastAcknowledgedSnapshotTick)
                     && TickManager.IsOlderOrEqual(lastSnapshotTick, Tick.CurrentTick))
            {
                peer.LastAcknowledgedSnapshotTick = lastSnapshotTick;
            }
        }

        /// <summary>
        /// A bare Ack carries its information in the envelope's ack frame rather than a payload -
        /// the client's GetAckFrame returns LatestServerTickReceived.
        /// </summary>
        private void HandleAck(object senderToken, uint connectionId, System.ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var peer = senderToken as PeerConnection;
            if (peer == null || peer.State != PeerState.Connected) return;
            ApplySnapshotAck(peer, ackFrame);
        }

        private void HandlePingWrapper(object senderToken, uint connectionId, System.ArraySegment<byte> payload, uint tick, uint ackFrame) => HandlePing(senderToken, connectionId, payload);
        private void HandlePongWrapper(object senderToken, uint connectionId, System.ArraySegment<byte> payload, uint tick, uint ackFrame) => HandlePong(senderToken, connectionId, payload);

        /// <summary>
        /// What a player is shown when their prefab database does not match the server's. Named
        /// rather than inlined so the reason a player reads and the reason a test asserts on cannot
        /// drift apart. It has to state the likely cause, because "mismatch" alone sends the player
        /// to a support forum and the developer to a debugger.
        /// </summary>
        public const string PrefabManifestMismatchReason =
            "Prefab database mismatch - your game build is out of date. Update or reinstall to match the server.";

        /// <summary>
        /// The same refusal aimed at whoever operates a shard. A shard is deployed infrastructure,
        /// not an installed game: nobody is going to "update or reinstall" it, and the message a
        /// player needs would send a shard operator looking in the wrong place. This one lands in
        /// the shard process log via NetShiftClient's Kicked handler.
        /// </summary>
        public const string ShardPrefabManifestMismatchReason =
            "Prefab database mismatch - this shard was built from different content than the main server. " +
            "Rebuild and redeploy the shard from the server's content.";

        private void HandleAuth(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var peer = senderToken as PeerConnection;

            // A connection may only authenticate once. Without this guard, one connection
            // can send Auth repeatedly with a different PlayerId each time; PlayerManager's
            // free-slot scan hands out a NEW slot on every call (only the most recently
            // claimed slot is released on disconnect), so a single peer can exhaust every
            // slot in PlayerManager.MaxPlayers. This applies to both the Client and Shard
            // roles below.
            if (peer == null || peer.HasAuthenticated)
            {
                Logger.Warning($"Duplicate or invalid Auth message from connection {connectionId}; kicking.");
                Kick(connectionId, "Duplicate auth");
                return;
            }

            var authMsg = NetShiftSerializer.Deserialize<AuthMessage>(payload);

            // The transport itself may already know who this connection is - a SteamID from Steam
            // networking, or the client_id from a validated netcode.io connect token - which is
            // strictly more trustworthy than a PlayerId the client merely wrote into its own
            // AuthMessage. When present, it overrides the client's claim outright rather than being
            // checked against it. Absent (Memory/loopback, or a backend not wired for identity) is
            // not a hole: shard auth below never trusted the transport either, and validates
            // identity at the application layer via Mac (and PasswordProof, below) instead.
            AssertedIdentity? assertedIdentity = Transport.GetAssertedIdentity(connectionId);
            if (assertedIdentity.HasValue)
            {
                authMsg.PlayerId = assertedIdentity.Value.Value;
            }

            // PlayerId 0 is the "unassigned" sentinel and must never reach a slot. NetShiftPlayerSession
            // .IsValid is `PlayerId != 0`, so a claimed slot holding 0 reads as permanently free:
            // PlayerManager.Tick never reclaims it, and the next legitimate player overwrites that
            // same index while the attacker's connection->index entry still points at it, handing
            // the attacker the victim's PlayerId. Worse, the input-authority check is
            // `entity.ControllerId != player.PlayerId`, and ControllerId defaults to 0 on any
            // entity never passed through GrantControl - so PlayerId 0 grants control of every
            // server-owned entity. The stock client self-assigns a non-zero id, so this is only
            // reachable from a modified one, which is exactly why it has to be rejected here.
            if (authMsg.PlayerId == 0)
            {
                Logger.Warning($"Rejecting Auth from connection {connectionId}: PlayerId 0 is reserved for 'unassigned'.");
                Kick(connectionId, "Invalid player id");
                return;
            }

            // Reject a mismatched build up front rather than letting it connect and desync later
            // against a wire format it does not share. 0 disables the check.
            if (ServerConfig.RequiredClientVersion != 0 && authMsg.ClientVersion != ServerConfig.RequiredClientVersion)
            {
                Logger.Warning($"Rejecting Auth from connection {connectionId}: client version {authMsg.ClientVersion} does not match required {ServerConfig.RequiredClientVersion}.");
                Kick(connectionId, "Client version mismatch");
                return;
            }

            // The version gate above catches a client compiled against a different wire format.
            // This catches the one that shares the wire format but disagrees about what the prefab
            // ids ON that wire mean - previously a silent wrong-prefab spawn at the right position,
            // with no error on either side and nothing in any log to trace it back to.
            //
            // A zero server-side hash means this server has no prefab database, so there is nothing
            // to validate and the check is skipped - the same "0 disables" convention
            // RequiredClientVersion uses above.
            //
            // This covers SHARDS as well as clients, because a shard resolves prefab ids off the
            // same wire: NetShiftShard extends NetShiftClient and inherits its snapshot handlers, so
            // StateReplicator reads a uint prefabId out of a server snapshot and calls
            // Prefabs.GetPooled with it. A stale shard spawns the wrong prefab by exactly the
            // mechanism a stale client does. There is also no such thing as a legitimately different
            // prefab set per role - the scanner emits ONE database, from every prefab in the
            // project, and Unity ships Resources/ wholesale into every player including headless.
            //
            // For a shard this rejects BEFORE the challenge nonce is consumed in the Shard branch
            // below. That does not weaken the single-use nonce rule: no Mac has been tested against
            // it, and the nonce lives on the PeerConnection, which the Kick tears down. This is a
            // build-compatibility gate, not an access control - a modified peer can claim any hash
            // it likes - so ordering it ahead of the Mac check costs nothing and keeps both build
            // gates in one place.
            if (ServerConfig.ValidatePrefabManifest)
            {
                uint serverManifestHash = Prefabs != null ? Prefabs.ManifestHash : 0u;
                if (serverManifestHash != 0u && authMsg.PrefabManifestHash != serverManifestHash)
                {
                    bool isShard = authMsg.Role == AuthRole.Shard;
                    Logger.Warning(
                        $"Rejecting Auth from connection {connectionId}: prefab manifest hash 0x{authMsg.PrefabManifestHash:X8} " +
                        $"does not match this server's 0x{serverManifestHash:X8}. The {(isShard ? "shard" : "client")} is almost " +
                        "certainly running a stale build - its prefab database was scanned from different content, so the same " +
                        $"prefab id means a different prefab on each side. {(isShard ? "Rebuild and redeploy the shard" : "Rebuild the client")} " +
                        "from the server's content, or set ValidatePrefabManifest = false to accept it anyway.");
                    Kick(connectionId, isShard ? ShardPrefabManifestMismatchReason : PrefabManifestMismatchReason);
                    return;
                }
            }

            // After the build-compatibility gates and before any slot is claimed. Those gates ask
            // "can this peer speak our protocol and understand our content"; this asks "should it be
            // here at all", which is the game's question and not the library's - see
            // INetShiftAdmissionAuthorizer. Null is the documented default and means the built-in
            // gates are the only ones.
            if (AdmissionAuthorizer != null)
            {
                var request = new AdmissionRequest(
                    connectionId,
                    authMsg.PlayerId,
                    assertedIdentity,
                    authMsg.Role == AuthRole.Shard);

                if (!AdmissionAuthorizer.IsAdmitted(in request, out string refusal))
                {
                    string stated = string.IsNullOrEmpty(refusal) ? "Not authorized" : refusal;
                    Logger.Warning(
                        $"Rejecting Auth from connection {connectionId}: the admission authorizer " +
                        $"refused PlayerId {authMsg.PlayerId} ({stated}).");
                    Kick(connectionId, stated);
                    return;
                }
            }

            if (authMsg.Role == AuthRole.Client)
            {
                if (!string.IsNullOrEmpty(ServerConfig.ServerPassword))
                {
                    // Single-use, consumed regardless of outcome - same reasoning as the shard
                    // nonce below: a connection that fails (or already used its nonce) must
                    // reconnect for a fresh one.
                    byte[] nonce = peer.PendingAuthNonce;
                    peer.PendingAuthNonce = null;

                    bool passwordValid = false;
                    if (nonce != null && authMsg.PasswordProof != null && authMsg.PasswordProof.Length == ShardAuthUtility.MacLength)
                    {
                        byte[] expectedProof = ShardAuthUtility.ComputeMac(ServerConfig.ServerPassword, nonce, authMsg.PlayerId);
                        passwordValid = System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(authMsg.PasswordProof, expectedProof);
                    }

                    if (!passwordValid)
                    {
                        Logger.Warning($"Rejecting Auth from connection {connectionId}: invalid server password.");
                        Kick(connectionId, "Invalid password");
                        return;
                    }
                }

                // PlayerManager throws if the server is at capacity (every slot Active)
                // or if this connection somehow already owns a slot. Handle that
                // explicitly here with a logged Kick rather than let it propagate to
                // MessageRouter.DispatchToHandler, which swallows handler exceptions
                // silently - a full server would otherwise leave the connecting player
                // in limbo with no indication anything went wrong.
                try
                {
                    // MUST be assigned BEFORE TryAuthenticatePlayer. That call raises
                    // OnPlayerAuthenticated synchronously, which spawns the player's
                    // entities, and NetShiftEntity.Instantiate resolves the owning
                    // PeerConnection by matching conn.PlayerId == controllerId (the
                    // GetByConnectionId path can't match, since controllerId is a 64-bit
                    // account id, not a transport connection id). With PlayerId still 0
                    // at that moment the lookup returns null, so the peer silently never
                    // receives its AoiCloseRange/AoiFarRange or its ObserverEntityIds -
                    // leaving a zero-size AOI query box anchored at the world origin and
                    // an effectively empty visible set, which starves the client of the
                    // snapshots its reconciliation depends on.
                    peer.PlayerId = authMsg.PlayerId;
                    peer.PlayerIdProvenance = assertedIdentity?.Provenance;

                    if (!Players.TryAuthenticatePlayer(connectionId, authMsg, out _))
                    {
                        // Rejected - don't leave a claimed PlayerId on a peer being kicked.
                        peer.PlayerId = 0;
                        peer.PlayerIdProvenance = null;
                        Logger.Warning($"Rejecting Auth from connection {connectionId}: session token mismatch for PlayerId {authMsg.PlayerId}.");
                        Kick(connectionId, "Invalid session token");
                        return;
                    }
                }
                catch (System.InvalidOperationException ex)
                {
                    peer.PlayerId = 0;
                    Logger.Warning($"Rejecting Auth from connection {connectionId}: {ex.Message}");
                    Kick(connectionId, "Server full");
                    return;
                }
                peer.HasAuthenticated = true;
                peer.Role = (assertedIdentity.HasValue && ServerConfig.AdminAllowlist.Contains(assertedIdentity.Value.Value))
                    ? PeerRole.Admin
                    : PeerRole.Player;
                Logger.Info($"Player authenticated on connection {connectionId} with ControllerId {authMsg.PlayerId}" + (peer.Role == PeerRole.Admin ? " (Admin)" : ""));

                OnClientReady?.Invoke(peer);
            }
            else if (authMsg.Role == AuthRole.Shard)
            {
                if (peer.State != PeerState.Connected) return;

                // Sharding not configured on this server - refuse outright rather than
                // compute/compare against an HMAC keyed with an empty secret.
                if (string.IsNullOrEmpty(ServerConfig.ShardSecret))
                {
                    Logger.Warning($"Shard auth REJECTED from ConnectionId={connectionId}: sharding is not configured on this server.");
                    Kick(connectionId, "Sharding not configured on this server");
                    return;
                }

                // Single-use: consumed here regardless of outcome. A connection that
                // fails (or that already used its nonce) must reconnect to get a fresh
                // one - the same nonce can never be presented twice, which is what turns
                // this into a genuine challenge-response instead of a replayable secret.
                byte[] nonce = peer.PendingAuthNonce;
                peer.PendingAuthNonce = null;

                bool macValid = false;
                if (nonce != null && authMsg.Mac != null && authMsg.Mac.Length == ShardAuthUtility.MacLength)
                {
                    byte[] expectedMac = ShardAuthUtility.ComputeMac(ServerConfig.ShardSecret, nonce, authMsg.PlayerId);
                    macValid = System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(authMsg.Mac, expectedMac);
                }

                if (macValid)
                {
                    peer.IsShard = true;
                    peer.PlayerId = authMsg.PlayerId;
                    peer.PlayerIdProvenance = assertedIdentity?.Provenance;
                    peer.HasAuthenticated = true;
                    Logger.Info($"Shard authenticated: ConnectionId={connectionId}, ShardId={authMsg.PlayerId}");

                    OnClientReady?.Invoke(peer);
                }
                else
                {
                    Logger.Warning($"Shard auth REJECTED from ConnectionId={connectionId}");
                    Kick(connectionId, "Invalid shard credentials");
                }
            }
        }

        private void HandleInput(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var peer = senderToken as PeerConnection;
            if (peer == null || peer.State != PeerState.Connected)
                return;

            if (Stats.InputsProcessedThisTick > 2000)
            {
                // Simple cap to prevent malicious input flooding from stalling the server tick
                return;
            }

            // Rent and deserialize in place. Deserialize<T>(payload) routes through Activator.CreateInstance,
            // which builds a fresh InputBatchMessage - including its 64-entry History array, ~6KB - for every
            // input packet, 60/sec/peer. Release() then pushed that brand new object into a pool nothing ever
            // rented from, so the pool filled up while every message still allocated.
            // SubTickOffset(4) + LastSnapshotTick(4) + HistoryCount(2). Reader primitives are unchecked, so a
            // short packet would throw - and a throw on this path costs an exception, a stack trace and the
            // formatted handler log, i.e. ~100KB. That is a cheap denial-of-service against a peer, so reject
            // undersized payloads before touching the reader.
            const int MIN_INPUT_BATCH_SIZE = 10;
            if (payload.Count < MIN_INPUT_BATCH_SIZE)
                return;

            var msg = MessagePool<InputBatchMessage>.Get();
            _inputReader.SetSource(payload.Array, payload.Offset, payload.Offset + payload.Count);
            msg.Deserialize(_inputReader);

            float subTickOffset = msg.SubTickOffset;
            uint ackTick = msg.LastSnapshotTick;

            ApplySnapshotAck(peer, msg.LastSnapshotTick);

            var history = msg.History;
            if (history != null)
            {
                for (int i = 0; i < msg.HistoryCount; i++)
                {
                    uint inputTick = history[i].Tick;
                    var b = history[i].Payload;

                    // Window against server time before anything else. IsOlderOrEqual is
                    // wrap-aware, so on its own ANY tick within +2^31 of LastProcessedInputTick
                    // reads as "newer" and is accepted - letting a client's first packet plant its
                    // own playout cursor at an arbitrary value, which then drives GetAckFrame and
                    // the client's replay window. lastSnapshotTick a few lines above is already
                    // clamped to Tick.CurrentTick this way; inputTick never was.
                    //
                    // The bound is the input ring's own size, so a future tick can never alias a
                    // slot that a legitimate tick still occupies.
                    int ticksFromNow = TickManager.TickDifference(inputTick, Tick.CurrentTick);
                    if (ticksFromNow > Config.MaxInputBufferSize || ticksFromNow < -Config.MaxInputBufferSize)
                    {
                        Logger.Warning($"Rejected out-of-window input tick {inputTick} from Peer {peer.ConnectionId} (server tick {Tick.CurrentTick}, delta {ticksFromNow}).");
                        continue;
                    }

                    if (TickManager.IsOlderOrEqual(inputTick, peer.LastProcessedInputTick))
                        continue;

                    if (b.Array == null)
                        continue;

                    if (b.Count > ServerConfig.MaxInputPayloadBytes)
                    {
                        Logger.Warning($"Rejected oversized input payload ({b.Count} bytes) from Peer {peer.ConnectionId}: exceeds MaxInputPayloadBytes ({ServerConfig.MaxInputPayloadBytes}).");
                        continue;
                    }

                    if (b.Count < 4)
                        continue;

                    // LastProcessedInputTick is advanced HERE, past every gate, not before them.
                    // It is the newest tick this peer is credited with having delivered: the
                    // playout cursor is bootstrapped from it, the buffer depth is measured against
                    // it, and it is the dedupe floor for everything that arrives later. Advancing
                    // it for a payload the server then declined to store let a peer sending
                    // oversized payloads drag the marker forward with no data behind it - the
                    // cursor would then be placed onto, and starve at, ticks that were never
                    // going to contain anything.
                    peer.LastProcessedInputTick = inputTick;

                    peer.InputBuffer.Store(inputTick, b, subTickOffset, history[i].RenderTick);

                    // Immediately beside the Store, with the same tick and the same length. This is
                    // the native cursor's only view of what the ring actually holds: it cannot be
                    // told whether a slot is occupied as an argument to advance(), because the tick
                    // in question is what advance() returns. Called from anywhere other than right
                    // here and the two views drift.
                    if (NetShiftCoreNative.IsBound)
                    {
                        NetShiftCoreNative.netshift_input_cursor_record_input(NativeContext, peer.ConnectionId, inputTick, b.Count);
                    }
                }
            }

            Stats.InputsProcessedThisTick += msg.HistoryCount;
            
            MessagePool<InputBatchMessage>.Release(msg);
        }

        private void HandleShardStatePayload(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var peer = senderToken as PeerConnection;
            if (peer == null || peer.State != PeerState.Connected || !peer.IsShard)
                return;

            var msg = NetShiftSerializer.Deserialize<ShardStatePayloadMessage>(payload);
            if (msg == null || msg.StateData.Array == null || msg.StateData.Count < 4) return;

            byte[] stateBytes = msg.StateData.Array;
            int offset = msg.StateData.Offset;
            int maxOffset = msg.StateData.Offset + msg.StateData.Count;
            
            int entityCount = System.BitConverter.ToInt32(stateBytes, offset);
            offset += 4;

            for (int i = 0; i < entityCount; i++)
            {
                if (offset + 8 > maxOffset) break;
                
                uint entityId = System.BitConverter.ToUInt32(stateBytes, offset);
                offset += 4;
                
                int payloadLen = System.BitConverter.ToInt32(stateBytes, offset);
                offset += 4;

                if (payloadLen < 0 || payloadLen > 1024 * 1024) break; // 1MB limit per entity state
                if (offset + payloadLen > maxOffset) break;

                if (NetShiftEntities.TryGet(entityId, out var entity))
                {
                    if (entity.OwnerId == peer.PlayerId)
                    {
                        var prediction = entity.EntityPrediction;
                        if (prediction != null)
                        {
                            prediction.ApplyShardState(stateBytes, offset, payloadLen, tick);
                        }
                    }
                }
                
                offset += payloadLen;
            }
        }



        private void HandleShardEntitySpawnRequest(object senderToken, uint connectionId, System.ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var peer = senderToken as PeerConnection;
            if (peer == null || !peer.IsShard) return;

            var msg = NetShiftSerializer.Deserialize<ShardEntitySpawnRequestMessage>(payload);
            if (msg == null) return;

            OnShardSpawnRequest?.Invoke(connectionId, msg);
        }

        public event System.Action<uint, ShardEntitySpawnRequestMessage> OnShardSpawnRequest;

        private void HandleHitValidationResponse(object senderToken, uint connectionId, System.ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var msg = NetShiftSerializer.Deserialize<HitValidationResponseMessage>(payload);
            if (msg == null) return;
            
            OnHitValidationResponse?.Invoke(msg.RequestId, msg.IsHit, msg.HitPoint, msg.HitNormal, msg.HitEntityId, msg.HitboxType);
        }

        public void SendHitValidationRequest(uint shardConnectionId, uint requestId, uint targetEntityId, float clientAckFrame, UnityEngine.Vector3 origin, UnityEngine.Vector3 direction, float maxDist)
        {
            var msg = new HitValidationRequestMessage
            {
                RequestId = requestId,
                TargetEntityId = targetEntityId,
                ClientAckFrame = clientAckFrame,
                RayOrigin = origin,
                RayDirection = direction,
                MaxDistance = maxDist
            };
            SendMessage(shardConnectionId, MessageType.HitValidationRequest, msg, SendMode.Reliable);
        }

        /// <summary>
        /// Adds a domain to a peer's observation set.
        /// </summary>
        public void AddPeerDomain(uint connectionId, uint domainId)
        {
            var peer = Connections.GetByConnectionId(connectionId);
            if (peer == null) return;
            if (!peer.ObservedDomainIds.Contains(domainId))
                peer.ObservedDomainIds.Add(domainId);
        }

        /// <summary>
        /// Removes a domain from a peer's observation set.
        /// </summary>
        public void RemovePeerDomain(uint connectionId, uint domainId)
        {
            var peer = Connections.GetByConnectionId(connectionId);
            if (peer == null) return;
            peer.ObservedDomainIds.Remove(domainId);
        }

        /// <summary>
        /// Moves an entity to a new replication domain.
        /// </summary>
        public void SetEntityDomain(INetShiftEntity identity, uint domainId)
        {
            if (identity == null) return;
            identity.DomainId = domainId;
        }

        /// <summary>
        /// Transfers entity ownership. Works for Server-to-Shard, Shard-to-Shard, or Shard-to-Server (0).
        /// </summary>
        public void TransferOwnership(INetShiftEntity identity, ulong newOwnerId)
        {
            if (identity == null) return;
            ulong oldOwner = identity.OwnerId;
            
            identity.OwnerId = newOwnerId;
            var msg = new EntityOwnershipChangeMessage
            {
                EntityId = identity.NetShiftEntityId,
                OwnerId = newOwnerId
            };
            BroadcastMessage(MessageType.NetShiftEntityOwnershipChange, msg, SendMode.Reliable);
            OnOwnershipTransferred?.Invoke(identity, oldOwner, newOwnerId);
        }

        public event System.Action<INetShiftEntity, ulong, ulong> OnOwnershipTransferred;

        public void Kick(uint connectionId, string reason)
        {
            var msg = new KickMessage
            {
                Reason = reason ?? "Kicked"
            };
            SendMessage(connectionId, MessageType.Kicked, msg, SendMode.Reliable);
            Transport.Disconnect(connectionId);
        }

        public void SendGameEvent(uint connectionId, byte[] eventPayload)
        {
            var msg = new GameEventMessage { EventData = eventPayload };
            SendMessage(connectionId, MessageType.GameEvent, msg, SendMode.Reliable);
        }

        public void BroadcastGameEvent(byte[] eventPayload)
        {
            var msg = new GameEventMessage { EventData = eventPayload };
            BroadcastMessage(MessageType.GameEvent, msg, SendMode.Reliable);
        }



        /// <summary>
        /// Delegates State Authority of this entity to a specific Shard by its ControllerId.
        /// The old shard (if any) will put the physics to sleep, and the new shard will wake it up and begin simulating.
        /// </summary>
        public void AssignShardOwnership(INetShiftEntity identity, ulong shardId)
        {
            if (identity == null) return;

            identity.OwnerId = shardId;
            
            // Re-broadcast the spawn to ensure everyone knows the new owner
            // (or we could introduce a specific OwnershipChangeMessage, but re-spawning/updating might suffice for now)
            var msg = new EntityOwnershipChangeMessage
            {
                EntityId = identity.NetShiftEntityId,
                OwnerId = shardId
            };
            BroadcastMessage(MessageType.NetShiftEntityOwnershipChange, msg, SendMode.Reliable);
        }

        /// <summary>
        /// Grants Input Authority to a specific Player via their persistent ControllerId.
        /// This allows the server to securely accept input commands from this player for this entity.
        /// </summary>
        public void GrantControl(INetShiftEntity entity, ulong ControllerId)
        {
            if (entity == null) return;
            entity.AssignControl(ControllerId);
        }

        /// <summary>
        /// Revokes Input Authority from whichever Player currently controls this entity.
        /// </summary>
        public void RevokeControl(INetShiftEntity entity)
        {
            if (entity == null) return;
            entity.RevokeControl();
        }

        public event System.Action<NetShiftPlayerSession, INetShiftEntity> OnPlayerAbandoned;

        private void HandlePlayerAbandoned(NetShiftPlayerSession player)
        {
            INetShiftEntity abandonedEntity = null;
            if (player.ControlledEntityId != 0 && NetShiftEntities.TryGet(player.ControlledEntityId, out abandonedEntity))
            {
                RevokeControl(abandonedEntity);
            }
            
            OnPlayerAbandoned?.Invoke(player, abandonedEntity);
        }

        /// <summary>
        /// Tells every observer that this entity changed hands. Public, not internal: it is what
        /// <see cref="INetShiftEntity.AssignControl"/> and <c>UpdateController</c> have to call to
        /// mean anything, and those are public members of a public interface that a game is
        /// expected to implement itself. As internal it was accessible only to entity types
        /// compiled into this same assembly, which made "bring your own INetShiftEntity" a
        /// contract nobody outside LLAPI could actually satisfy.
        /// </summary>
        public void BroadcastControllerChange(INetShiftEntity identity)
        {
            var msg = new EntityControllerChangeMessage
            {
                EntityId = identity.NetShiftEntityId,
                ControllerId = identity.ControllerId
            };
            BroadcastMessage(MessageType.NetShiftEntityControllerChange, msg, SendMode.Reliable);
        }

        public override void Shutdown()
        {
            if (Connections != null)
            {
                var allConns = System.Linq.Enumerable.ToArray(Connections.All);
                foreach (var conn in allConns)
                {
                    Kick(conn.ConnectionId, "Server shutting down");
                }
                Connections.Dispose();
                Connections = null;
            }

            if (_snapshotBroadcaster != null)
            {
                _snapshotBroadcaster.Dispose();
                _snapshotBroadcaster = null;
            }
            


            base.Shutdown();
        }

        protected override uint GetAckFrame(uint connectionId)
        {
            var conn = Connections.GetByConnectionId(connectionId);
            if (conn != null)
            {
                return conn.LastExecutedInputTick;
            }
            return 0;
        }
    }
}


