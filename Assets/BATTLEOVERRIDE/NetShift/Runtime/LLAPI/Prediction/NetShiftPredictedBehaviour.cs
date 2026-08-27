// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using Unity.Collections;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    /// <summary>
    /// Which rung of the remote-interpolation degradation ladder produced the frame currently on
    /// screen. Reported so a test can assert that the ladder DEGRADES rather than only that it
    /// produces a plausible number — "it looked smooth" is true of a broken ladder too.
    ///
    /// The ladder itself is specified once, on <c>HitboxTimeline::get_interpolated_state</c> in
    /// <c>NetShiftCore/src/state/lag_comp.rs</c>.
    /// </summary>
    public enum NetShiftInterpolationRung
    {
        /// <summary>No usable snapshot: nothing was rendered this frame.</summary>
        None = 0,
        /// <summary>One control point. Held unchanged; never extrapolated past.</summary>
        Hold = 1,
        /// <summary>Two or three control points, or Catmull-Rom switched off.</summary>
        Lerp = 2,
        /// <summary>Four evenly spaced control points.</summary>
        CatmullRom = 3,
    }

    [RequireComponent(typeof(NetShiftEntity))]
    public abstract class NetShiftPredictedBehaviour<TInput, TState> : MonoBehaviour, IPredictedNetShiftEntity<TInput, TState>, INetShiftEntityPrediction, INativePredictableEntity
        where TInput : unmanaged, IInputData
        where TState : unmanaged, IStateData
    {
        // 1024: Power-of-two size for input/state ring buffers, allowing up to ~17 seconds of local history @ 60Hz before ACKs overwrite frames.
        private const int BUFFER_SIZE = 1024;
        private Unity.Collections.NativeArray<TInput> _inputBuffer;
        private Unity.Collections.NativeArray<TState> _stateBuffer;
        private Unity.Collections.NativeArray<TState> _serverStateBuffer;
        
        private uint _lastCapturedServerTick;
        private TState _lastCapturedServerState;

        /// <summary>
        /// When true, remote entities (other players or NPCs) smoothly interpolate their visual representations
        /// between received server state snapshots to eliminate network jitter. When false, they snap instantly.
        /// </summary>
        [Tooltip("Smoothly interpolate remote entities between snapshots to prevent jitter.")]
        public bool InterpolateRemoteEntities = false;

        /// <summary>
        /// Claimed by a component that takes responsibility for applying remote state itself (i.e. a
        /// remote interpolator). While nothing claims it, remote state is applied directly through
        /// RestoreState regardless of <see cref="InterpolateRemoteEntities"/>, so no configuration can
        /// leave a remote entity frozen.
        /// </summary>
        [System.NonSerialized]
        public bool HasRemoteStateConsumer;

        /// <summary>
        /// How far behind THE NEWEST RECEIVED SNAPSHOT remote entities are rendered, in ticks.
        /// Interpolation can only ever blend between two snapshots it already holds, so the render
        /// timeline has to sit far enough back that the next one has usually arrived. Too small and
        /// the buffer runs dry on every late packet and motion stutters; too large and remote players
        /// are visibly further in the past than they need to be.
        ///
        /// Two ticks covers one dropped or late snapshot at the default send cadence.
        ///
        /// <para>The reference frame is in the name on purpose. This was called
        /// <c>InterpolationDelayTicks</c>, which was also the name of a field on
        /// <c>NetShiftClientConfig</c> measured from the CLIENT'S OWN TICK - a different instant on a
        /// different clock, on a different type, spelled identically. The client reported one and
        /// displayed the other for as long as both existed. The config field is gone and this one
        /// says what it is measured from, so the two can no longer be confused for each other.</para>
        /// </summary>
        [Tooltip("Ticks behind the newest received snapshot at which remote entities are rendered.")]
        [UnityEngine.Serialization.FormerlySerializedAs("InterpolationDelayTicks")]
        public int RenderDelayBehindSnapshotTicks = 2;

        // Which tick each _serverStateBuffer slot actually holds. The ring is indexed by
        // tick % BUFFER_SIZE, so an unwritten slot returns a state from 1024 ticks ago rather than
        // nothing - fine for reconciliation, which only ever asks for ticks it just wrote, but not
        // for interpolation, which has to scan for the snapshots that bracket a render time and
        // must be able to tell a real snapshot from ring garbage. Especially so once SnapshotRate
        // throttles sends and most ticks legitimately have no snapshot at all.
        private Unity.Collections.NativeArray<uint> _serverStateTickTags;

        // uint.MaxValue as "empty" costs a false positive only if a session reaches tick 2^32-1,
        // which is 828 days at 60 Hz.
        private const uint EmptyTickTag = uint.MaxValue;

        private uint _newestRemoteTick;
        private bool _hasRemoteState;
        private float _renderTick;
        private bool _renderTickInitialised;

        private uint _lastProcessedClientTick;

        private TState _lastServerState;
        private uint _lastServerTick;
        private bool _hasServerState = false;
        private readonly NetDataWriter _predictionWriter = new NetDataWriter();

        public NetShiftEntity Identity { get; private set; }

        /// <summary>
        /// Seconds per simulation tick. This is the value <see cref="ExecuteInput"/> needs to turn
        /// per-second quantities into per-tick ones, and it must be the tick delta rather than
        /// <c>Time.deltaTime</c>: ExecuteInput also runs during rollback replay, where several
        /// ticks are resimulated inside a single frame and a frame delta would integrate all of
        /// them at the wrong rate.
        ///
        /// Falls back to <c>Time.fixedDeltaTime</c> before this entity has a peer, so it is safe to
        /// read from Awake and in edit mode instead of returning 0 and dividing by zero at the call
        /// site.
        /// </summary>
        protected float TickDeltaTime
        {
            get
            {
                var tick = Identity != null && Identity.Peer != null ? Identity.Peer.Tick : null;
                return tick != null ? tick.TickDeltaTime : UnityEngine.Time.fixedDeltaTime;
            }
        }

        [Header("Prediction Mode")]
        [SerializeField]
        private NetShiftPredictionMode _predictionMode = NetShiftPredictionMode.Enabled;
        public NetShiftPredictionMode PredictionMode => _predictionMode;

        protected virtual void Awake()
        {
            Identity = GetComponent<NetShiftEntity>();
            _inputBuffer = new Unity.Collections.NativeArray<TInput>(BUFFER_SIZE, Unity.Collections.Allocator.Persistent);
            _stateBuffer = new Unity.Collections.NativeArray<TState>(BUFFER_SIZE, Unity.Collections.Allocator.Persistent);
            _serverStateBuffer = new Unity.Collections.NativeArray<TState>(BUFFER_SIZE, Unity.Collections.Allocator.Persistent);
            _serverStateTickTags = new Unity.Collections.NativeArray<uint>(BUFFER_SIZE, Unity.Collections.Allocator.Persistent);
            for (int i = 0; i < BUFFER_SIZE; i++) _serverStateTickTags[i] = EmptyTickTag;
        }

        protected virtual void OnEnable()
        {
            NativePredictableEntityRegistry.ActiveEntities.Add(this);
            if (Identity != null)
            {
                Identity.OnControlGained += OnControlStatusChanged;
                Identity.OnControlLost += OnControlStatusChanged;
            }
            UpdateControllerRegistration();
        }

        protected virtual void OnDisable()
        {
            NativePredictableEntityRegistry.ActiveEntities.Remove(this);
            if (Identity != null)
            {
                Identity.OnControlGained -= OnControlStatusChanged;
                Identity.OnControlLost -= OnControlStatusChanged;
            }
            
            // Force unregister
            if (NativePredictableEntityRegistry.ActiveControllers.Contains(this))
            {
                NativePredictableEntityRegistry.ActiveControllers.Remove(this);
            }
        }

        private void OnControlStatusChanged()
        {
            UpdateControllerRegistration();
        }

        private void UpdateControllerRegistration()
        {
            if (Identity != null && Identity.IsController)
            {
                if (!NativePredictableEntityRegistry.ActiveControllers.Contains(this))
                {
                    NativePredictableEntityRegistry.ActiveControllers.Add(this);
                }
            }
            else
            {
                if (NativePredictableEntityRegistry.ActiveControllers.Contains(this))
                {
                    NativePredictableEntityRegistry.ActiveControllers.Remove(this);
                }
            }
        }

        protected virtual void OnDestroy()
        {
            if (_inputBuffer.IsCreated) _inputBuffer.Dispose();
            if (_stateBuffer.IsCreated) _stateBuffer.Dispose();
            if (_serverStateTickTags.IsCreated)
            {
                _serverStateTickTags.Dispose();
            }
            if (_serverStateBuffer.IsCreated)
            {
                _serverStateBuffer.Dispose();
            }
        }

        public TState GetServerState(uint tick)
        {
            if (!_serverStateBuffer.IsCreated) return default;
            TState state = _serverStateBuffer[(int)(tick % BUFFER_SIZE)];
            if (state.Tick == tick) return state;
            return default;
        }

        public TState GetPredictedState(uint tick)
        {
            TState state = _stateBuffer[(int)(tick % BUFFER_SIZE)];
            if (state.Tick == tick) return state;
            return default;
        }

        public abstract void ExecuteInput(TInput input, bool isResimulation);
        public abstract TState CaptureState();
        public abstract void RestoreState(TState state);

        /// <summary>
        /// Every remote snapshot this entity accepts, in ARRIVAL order, which is not tick order.
        ///
        /// <para>A snapshot that arrives behind a newer one is applied rather than dropped — it
        /// fills a hole the interpolator's control-point lattice would otherwise carry, and a
        /// lattice the server's per-tick hitbox history does not share is one the rewind cannot
        /// reproduce (see <c>StateReplicator.HandleStateSnapshot</c>). So an implementation that
        /// keeps its own presentation buffer must key it off <c>state.Tick</c>, which is always set,
        /// rather than off call order: two consecutive calls can go backwards in time.</para>
        /// </summary>
        public virtual void OnRemoteStateReceived(TState state)
        {
        }

        public virtual bool NeedsReconciliation(TState predictedState, TState serverState)
        {
            return true;
        }

        
        /// <summary>
        /// Decodes one input struct from a payload segment. The segment is the bound: a bit-packed
        /// payload ends mid-byte, so an over-reading codec has to run off the end of its own record
        /// rather than into whatever the sender put next - the same windowing the state path uses
        /// per entity.
        /// </summary>
        private static unsafe TInput DecodeInput(System.ArraySegment<byte> payload)
        {
            var codec = NetShiftInputCodec<TInput>.Deserialize;
            if (codec == null || payload.Array == null || payload.Count <= 0) return default;

            fixed (byte* basePtr = payload.Array)
            {
                var reader = new NetShiftBitReader(basePtr + payload.Offset, payload.Count);
                return codec(ref reader);
            }
        }

        void INetShiftEntityPrediction.ServerExecuteInput(System.ArraySegment<byte> payload, uint tick, bool isExtrapolated)
        {

            if (Identity.IsController)
                return;

            TInput input = DecodeInput(payload);

            if (input.IsExtrapolated)
            {
                var server = Identity.Peer as NetShiftServer;
                if (server != null && server.Players.TryGetPlayerByPlayerId(Identity.ControllerId, out var player))
                {
                    server.Kick(player.ConnectionId, "Cheat Detected: Malformed Input (IsExtrapolated flag modified)");
                }
                return;
            }
            
            input.IsExtrapolated = isExtrapolated;

            _lastProcessedClientTick = input.Tick; 
            
            ExecuteInput(input, false);
        }

        /// <summary>
        /// Newest tick on which <see cref="CaptureState"/> returned something different from the
        /// capture before it. 0 until the first capture.
        ///
        /// <para>Read by the native packer through <c>FfiEntityStateHistoryInfo.LastChangeTick</c>
        /// to skip any peer whose baseline already reflects the current state. Kept as a tick rather
        /// than as a bool because the question is per peer — "has anything changed since the frame
        /// THIS peer acked" — while the answer is per entity.</para>
        /// </summary>
        private uint _lastChangeTick;

        private unsafe TState GetOrCaptureServerState(uint tick)
        {
            if (_lastCapturedServerTick == tick) return _lastCapturedServerState;
            TState previous = _lastCapturedServerState;
            _lastCapturedServerState = CaptureState();
            _lastCapturedServerState.Tick = tick;

            // Entity-level change detection: ONE comparison per entity per tick, which the native
            // packer then reuses for every peer. Conservative in two directions on purpose - the
            // first capture always counts as a change, and a state type whose generator output
            // predates this (null HasChanged) is treated as always changing, so a missing codec
            // degrades to the old always-send behaviour rather than to silence.
            //
            // Comparing consecutive CAPTURES rather than consecutive ticks is what makes this exact
            // across gaps: if no capture between the peer's baseline B and now reported a change,
            // then state[B] equals state[now] by transitivity, and a baseline is always a tick this
            // entity was captured on because it is a tick it was SENT on.
            var hasChanged = NetShiftStateSerializerRegistry.Cache<TState>.HasChanged;
            if (_lastCapturedServerTick == 0 || hasChanged == null ||
                hasChanged(ref _lastCapturedServerState, ref previous))
            {
                _lastChangeTick = tick;
            }

            _lastCapturedServerTick = tick;
            _serverStateBuffer[(int)(tick % BUFFER_SIZE)] = _lastCapturedServerState;

            return _lastCapturedServerState;
        }

        void INetShiftEntityPrediction.ServerCaptureKeyframe(ref BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftBitWriter writer, uint serverTick)
        {
            TState current = GetOrCaptureServerState(serverTick);
            NetShiftStateSerializerRegistry.Cache<TState>.SerializeKeyframe?.Invoke(ref writer, ref current);
        }

        void INetShiftEntityPrediction.ServerCaptureDelta(ref BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftBitWriter writer, uint serverTick, uint baselineTick)
        {
            TState current = GetOrCaptureServerState(serverTick);
            TState baseline = _serverStateBuffer[(int)(baselineTick % BUFFER_SIZE)];
            NetShiftStateSerializerRegistry.Cache<TState>.SerializeDelta?.Invoke(ref writer, ref current, ref baseline);
        }

        void INetShiftEntityPrediction.ServerCaptureState(uint tick)
        {
            GetOrCaptureServerState(tick);
        }

        /// <summary>
        /// The half of <see cref="GetStateHistoryInfo"/> that cannot change for the lifetime of this
        /// behaviour: the state ring's address, its capacity and stride, and the two Burst function
        /// pointers. Rebuilt only until <see cref="_historyInfoLatched"/> goes true.
        /// </summary>
        private EntityStateHistoryInfo _historyInfo;

        /// <summary>
        /// Whether <see cref="_historyInfo"/>'s invariant half is final. See
        /// <see cref="GetStateHistoryInfo"/> for why this is not simply set on the first call.
        /// </summary>
        private bool _historyInfoLatched;

        /// <summary>
        /// The record the server broadcaster hands to native code once per entity per tick.
        ///
        /// <para><b>Five of its ten fields are invariant and are built once.</b>
        /// <c>StateBufferPtr</c> is safe to hold because <c>_serverStateBuffer</c> is private,
        /// assigned exactly once in <see cref="Awake"/>, and disposed only in
        /// <see cref="OnDestroy"/> — and a <c>NativeArray</c> has no resize, so its address cannot
        /// move in between. Pool reuse deactivates the GameObject rather than destroying it, so
        /// <c>Awake</c> does not run twice and the pointer survives recycling. <c>Capacity</c> is a
        /// const and <c>Stride</c> is <c>sizeof(TState)</c>.</para>
        ///
        /// <para><b>The other five are read fresh every call</b> — <c>EntityId</c>, <c>PrefabId</c>,
        /// <c>OwnerId</c> and <c>ControllerId</c> all live on <c>Identity</c> as plain settable
        /// properties that <c>AssignControl</c>, <c>RevokeControl</c>, <c>UpdateController</c>,
        /// <c>InternalSetController</c>, spawn and pool reuse all write. Caching those would need an
        /// invalidation hook on each one, and a missed hook means native code serializing an entity
        /// under a stale owner. Four inlined field reads is not worth that, so there is deliberately
        /// no invalidation machinery here at all.</para>
        ///
        /// <para><b>The latch is not just "first call wins".</b> The two function pointers come from
        /// generated codec registration, and if this ran before that registration the cache would
        /// freeze a null pointer in and the broadcaster would serialize nothing for this entity
        /// forever — which is exactly the defect that made the benchmark suite report 29 bytes over
        /// 3,600 ticks. So the invariant half is only latched once both pointers are actually
        /// created, and is rebuilt on every call until then.</para>
        /// </summary>
        public unsafe EntityStateHistoryInfo GetStateHistoryInfo()
        {
            if (!_historyInfoLatched)
            {
                _historyInfo.StateBufferPtr = Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(_serverStateBuffer);
                _historyInfo.Capacity = BUFFER_SIZE;
                _historyInfo.Stride = Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<TState>();
                _historyInfo.SerializeKeyframeRaw = NetShiftStateSerializerRegistry.Cache<TState>.SerializeKeyframeRaw;
                _historyInfo.SerializeDeltaRaw = NetShiftStateSerializerRegistry.Cache<TState>.SerializeDeltaRaw;
                _historyInfoLatched = _historyInfo.SerializeKeyframeRaw.IsCreated
                                   && _historyInfo.SerializeDeltaRaw.IsCreated;
            }

            _historyInfo.EntityId = Identity.NetShiftEntityId;
            _historyInfo.PrefabId = Identity.PrefabId;
            _historyInfo.OwnerId = Identity.OwnerId;
            _historyInfo.ControllerId = Identity.ControllerId;
            _historyInfo.LastChangeTick = _lastChangeTick;
            return _historyInfo;
        }

        public unsafe void ApplyShardState(byte[] data, int offset, int length, uint tick)
        {
            if (!_serverStateBuffer.IsCreated) return;
            if (length != Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<TState>()) return;

            // A shard writes the ring directly, bypassing CaptureState entirely - so the change
            // detection above never sees it. Stamping the tick here is what stops the packer
            // treating a shard-driven entity as dormant and withholding its updates from every
            // client. Conservative by construction: it declares a change whether or not the bytes
            // differ, which costs one delta and cannot cost a missed one.
            _lastChangeTick = tick;

            int bufferIndex = (int)(tick % BUFFER_SIZE);
            fixed (byte* src = &data[offset])
            {
                void* dst = (byte*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(_serverStateBuffer)
                            + (bufferIndex * Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<TState>());
                Unity.Collections.LowLevel.Unsafe.UnsafeUtility.MemCpy(dst, src, length);
            }
        }

        bool INetShiftEntityPrediction.IsHistoryBufferValid => _serverStateBuffer.IsCreated;

        bool INetShiftEntityPrediction.TryGetHistoricalTransform(uint tick, out UnityEngine.Vector3 position, out UnityEngine.Quaternion rotation)
        {
            position = UnityEngine.Vector3.zero;
            rotation = UnityEngine.Quaternion.identity;

            if (!_serverStateBuffer.IsCreated) return false;

            TState state = _serverStateBuffer[(int)(tick % BUFFER_SIZE)];
            if (state.Tick != tick) return false;

            if (state is INetShiftTransformState transformState)
            {
                position = transformState.Position;
                rotation = transformState.Rotation;
                return true;
            }

            return false;
        }

        public virtual void ClientPredictInput(TInput input, uint tick)
        {
            input.Tick = tick;

            _inputBuffer[(int)(tick % BUFFER_SIZE)] = input;

            if (_predictionMode != NetShiftPredictionMode.Disabled)
            {
                ExecuteInput(input, false);

                var state = CaptureState();
                state.Tick = tick;
                _stateBuffer[(int)(tick % BUFFER_SIZE)] = state;
            }
            else
            {
                // Prediction disabled
            }
        }



        void INetShiftEntityPrediction.ClientPredictInput(System.ArraySegment<byte> payload, uint tick)
        {
            ClientPredictInput(DecodeInput(payload), tick);
        }

        void INetShiftEntityPrediction.ClientReconcileKeyframe(ref BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftBitReader reader, uint serverTick, uint ackTick, uint currentTick)
        {
            if (NetShiftStateSerializerRegistry.Cache<TState>.DeserializeKeyframe != null)
            {
                NetShiftStateSerializerRegistry.Cache<TState>.DeserializeKeyframe(ref reader, out TState serverState);
                ClientReconcile(serverState, serverTick, ackTick, currentTick);
            }
        }

        bool INetShiftEntityPrediction.ClientReconcileDelta(ref BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftBitReader reader, uint baselineTick, uint serverTick, uint ackTick, uint currentTick)
        {
            // The ring is indexed by tick % BUFFER_SIZE, so an unwritten slot yields a state from up
            // to 1024 ticks ago rather than nothing. This read was the ONE of the four in this file
            // that did not check the tag - GetServerState, TryGetHistoricalTransform and
            // HasNewServerState all do - and the omission was invisible while the server sent every
            // entity every tick against one packet-level baseline. It stops being invisible the
            // moment an entity is absent from the baseline frame: the codec starts from
            // `typed = baseline`, so decoding against the wrong slot silently reverts every field
            // the delta does not carry.
            TState baseline = _serverStateBuffer[(int)(baselineTick % BUFFER_SIZE)];
            if (baseline.Tick != baselineTick) return false;

            if (NetShiftStateSerializerRegistry.Cache<TState>.DeserializeDelta != null)
            {
                NetShiftStateSerializerRegistry.Cache<TState>.DeserializeDelta(ref reader, ref baseline, out TState serverState);

                // A delta that ran off the end of its own record is NOT applied, and the caller
                // treats that the same way it treats a missing baseline: request keyframes.
                //
                // Under absolute encoding this was tolerable — a truncated record decoded some
                // fields correctly and left the rest holding the baseline, and the next snapshot
                // overwrote all of them. Under value-delta the fields it did decode were decoded
                // against a stream that had already lost synchronisation, and applying them makes
                // this state the BASELINE the next delta is differenced against. One truncated
                // record would then be wrong forever rather than for one frame.
                //
                // The reader's window is exactly this record's payload_len, which the writer set
                // from its own byte count, so a well-formed packet cannot reach this. That is the
                // point: it can only fire when something is genuinely wrong.
                if (reader.IsFailed) return false;

                ClientReconcile(serverState, serverTick, ackTick, currentTick);
            }
            return true;
        }

        /// <summary>
        /// True when the generator emitted a blend for TState, i.e. at least one field carries
        /// [NetShiftInterpolate]. Interpolation is opt-in per field, so a struct that says nothing
        /// keeps the snap-to-newest behaviour it already had.
        /// </summary>
        protected static bool HasGeneratedInterpolator
            => NetShiftStateSerializerRegistry.Cache<TState>.Interpolate != null;

        // --- Remote render clock ------------------------------------------------------------
        //
        // Deliberately the same control law as the tick clock in NetShiftClient
        // (UpdateClockEstimate): a proportional correction to the clock's RATE, capped at a
        // fraction that is invisible, with a hard snap kept only as an escape hatch for errors too
        // large to ease out. Two clocks with two different resync mechanisms is how one of them
        // ends up untested; these constants mirror ClientClockController's on purpose.
        //
        // What this replaces was a bare `_renderTick = target` whenever drift exceeded
        // RenderDelayBehindSnapshotTicks + 1 = 3 ticks. Against a throttled sender whose target advances in
        // steps of ticksPerSnapshot, a 3-tick band is INSIDE the ordinary staircase, so the escape
        // hatch fired continuously and the render clock jumped whole ticks at a time - which is
        // exactly the stepping the interpolator exists to remove, and it measured worse than not
        // interpolating at all.

        /// <summary>Widest render-rate correction, as a fraction. Mirrors MaxTickRateCorrection.</summary>
        private const float MaxRenderRateCorrection = 0.05f;

        /// <summary>Proportional gain on the render-clock error. Mirrors the tick clock's 0.02.</summary>
        private const float RenderClockGain = 0.02f;

        /// <summary>
        /// Error beyond which ease-in cannot catch up in reasonable time, ON TOP of the band the
        /// ordinary staircase already occupies. Mirrors ClockHardSnapTicks.
        /// </summary>
        private const float RenderClockHardSnapTicks = 30f;

        /// <summary>
        /// Measured spacing, in ticks, between consecutive received snapshots.
        ///
        /// The client is never told the server's SnapshotRate, and it does not need to be: the gaps
        /// between the snapshots it actually receives are the same number, and measuring them also
        /// covers a sender that drops or coalesces. Fast attack, slow decay, because the cost of
        /// under-estimating the stride (a resync band narrower than the staircase, i.e. the defect
        /// above) is far worse than over-estimating it.
        ///
        /// <para><b>Since "unchanged → emit nothing", this measures the CHANGE cadence, not the send
        /// cadence, and the two part company for an entity that goes quiet.</b> The server no longer
        /// emits a record for an entity whose state the peer already holds, so an entity that stands
        /// still for two seconds and then moves presents one two-second gap. The estimator's fast
        /// attack pins on it and takes ~70 further snapshots to decay back — during which the resync
        /// band is wider than it needs to be.</para>
        ///
        /// <para>That is over-estimation, which is the direction this deliberately errs in, and it
        /// costs nothing that is visible: the band only decides when the render clock gives up and
        /// snaps, and a band that is too wide snaps later rather than sooner. The lattice a frame is
        /// actually drawn on is <c>LastControlPointSpacing</c>, measured per frame from the control
        /// points in hand, and is unaffected. The client cannot do better without being told which
        /// gaps were silence and which were throttling, and that is a wire field this does not
        /// justify.</para>
        /// </summary>
        private float _snapshotStrideTicks = 1f;

        /// <summary>Measured spacing, in ticks, between the snapshots this entity receives.</summary>
        public float ObservedSnapshotStrideTicks => _snapshotStrideTicks;

        /// <summary>Where on the server's timeline this entity is currently being rendered.</summary>
        public float RemoteRenderTick => _renderTick;

        /// <summary>Which rung of the degradation ladder the last rendered frame used.</summary>
        public NetShiftInterpolationRung LastInterpolationRung { get; private set; }

        /// <summary>
        /// Spacing, in ticks, of the four control points the last rendered frame actually used —
        /// <c>t2 - t1</c>, the gap between the bracketing pair.
        ///
        /// <para>This is NOT <see cref="ObservedSnapshotStrideTicks"/>. That one is a smoothed
        /// estimate of the send cadence and only feeds the resync band; this is the lattice the
        /// frame was drawn on. They part company exactly when it matters: a dropped or reordered
        /// snapshot leaves a hole, the bracket widens to step over it, and the client is then
        /// splining on a lattice the server — whose hitbox history holds every tick, strided by the
        /// configured <c>ticksPerSnapshot</c> — is not on. <c>lag_comp.rs</c> says a stride mismatch
        /// diverges the two curves first-order, so "were the two sides on the same lattice?" needs
        /// to be answerable, and until this existed it was not.</para>
        ///
        /// <para>0 on the Hold rung and before the first blended frame: there is no bracket.</para>
        /// </summary>
        public uint LastControlPointSpanTicks { get; private set; }

        /// <summary>
        /// Drives remote entities along a render timeline held
        /// <see cref="RenderDelayBehindSnapshotTicks"/> behind the newest snapshot, blending the
        /// snapshots that bracket it.
        ///
        /// <para><b>Every rung reports the instant it drew</b> to
        /// <see cref="NetShiftClient.ReportRenderTick"/>, and that report - not any derived estimate
        /// - is what the client sends the server and what the server rewinds hitboxes to. The rung
        /// decides what the reported instant IS: the blending rungs drew at the render clock, but
        /// Hold drew snapshot <c>t1</c> unchanged, which can be a whole scan behind it. Reporting
        /// the render clock on the Hold rung would claim a moment nothing was ever drawn at, and it
        /// would do so precisely when the buffer has run dry - i.e. when the link is worst.</para>
        ///
        /// Runs in Update rather than FixedUpdate on purpose: this is a presentation concern, and
        /// the whole point is to produce motion at frame rate from state that only arrives at tick
        /// rate. Nothing here touches the simulation or the reconciliation buffers.
        ///
        /// <para><b>Degradation ladder — this is the wire contract, and both sides run it.</b> It is
        /// written down once, in the doc comment on <c>HitboxTimeline::get_interpolated_state</c> in
        /// <c>NetShiftCore/src/state/lag_comp.rs</c>; this is the client half. If the two sides pick
        /// different rungs the server rewinds a target to a position the client never rendered, and
        /// the player's shot is judged against geometry they never saw.</para>
        ///
        /// <list type="table">
        /// <item><term>4 control points, evenly spaced</term><description>Catmull-Rom</description></item>
        /// <item><term>2–3 (bracketing pair only)</term><description>Lerp</description></item>
        /// <item><term>1</term><description>Hold that snapshot unchanged</description></item>
        /// <item><term>0</term><description>Render nothing this frame</description></item>
        /// </list>
        ///
        /// <see cref="NetShiftConfig.UseCatmullRomInterpolation"/> forces the lerp rung however many
        /// control points are in hand — it is the mode switch, not a rung, and it is the same flag
        /// passed to the native rewind as <c>use_catmull</c>.
        ///
        /// "Evenly spaced" is load-bearing. A missing p0 or p3 is NOT substituted with its
        /// neighbour: Catmull-Rom with a duplicated endpoint is a clamped-tangent spline, a third
        /// curve different from both rungs, and the server would not reproduce it.
        ///
        /// <para><b>The top rung is not convex-hull-preserving, and that is a property of the
        /// contract, not a defect.</b> Uniform Catmull-Rom can leave the box its bracketing pair
        /// spans, so a remote entity that has been standing still and then starts moving dips
        /// BACKWARDS before it goes forwards. The amount is exact and bounded: over control points
        /// (0, 0, 0, d) - three stationary samples then a first moving one - the basis reduces to
        /// 0.5*(-d*t^2 + d*t^3), which bottoms out at -2d/27 at t = 2/3, where d is one lattice
        /// interval of travel. For monotone motion that is the worst case, and at constant velocity
        /// the spline reproduces the straight line exactly (Catmull_AgreesWithLerp_OnUniformCollinearPoints),
        /// so the dip appears only at a velocity discontinuity, only for one interval, and never
        /// accumulates.</para>
        ///
        /// <para><b>It must not be suppressed here.</b> The server rewinds hitboxes along this same
        /// basis over its own history, so it reproduces the dip and the shot is judged against
        /// exactly the geometry that was on screen - which is the whole point of the ladder being a
        /// contract rather than a client-side preference. Clamping the client's output into the
        /// bracket's hull would break that; clamping BOTH sides would flatten genuine curvature -
        /// the apex of a jump, the outside of a strafe arc - which is the only thing the top rung
        /// buys over the lerp rung. A game that would rather have the straight line than the tangent
        /// turns the top rung off with <c>UseCatmullRomInterpolation</c>, which moves both sides at
        /// once. <c>Catmull_UndershootsBelowItsControlPoints_AtAVelocityStep</c> pins the number and
        /// <c>RemoteInterpolation_NeverMovesBackwards_UnderJitter</c> bounds rendered motion by it,
        /// so anything larger is an out-of-order snapshot rather than the spline.</para>
        ///
        /// <para>Expect the top rung on a MINORITY of frames, and that is the intended trade. p3 sits
        /// a whole stride past the far bracket, so holding it always would mean rendering roughly two
        /// snapshot intervals in the past instead of one — 100 ms at 60 Hz / 20 Hz — and the render
        /// delay is exactly what the server rewinds hitboxes by. Buying a smoother tangent with 50 ms
        /// of extra hit-registration lag is a bad trade, and it buys nothing at constant velocity,
        /// where Catmull-Rom and lerp are the same curve. The ladder degrading on its own is the
        /// design; <see cref="LastInterpolationRung"/> is there so the mix stays observable rather
        /// than assumed.</para>
        /// </summary>
        protected virtual void Update()
        {
            if (!InterpolateRemoteEntities || !_hasRemoteState) return;
            if (Identity == null || Identity.IsController) return;
            if (Identity.Peer is NetShiftServer) return;
            if (_predictionMode != NetShiftPredictionMode.Disabled && Identity.IsController) return;

            var interpolate = NetShiftStateSerializerRegistry.Cache<TState>.Interpolate;
            if (interpolate == null) return;              // struct opted out; ClientReconcile snapped it
            if (HasRemoteStateConsumer) return;           // something else owns presentation
            if (!_serverStateTickTags.IsCreated) return;

            float tickDelta = UnityEngine.Time.fixedDeltaTime;
            if (tickDelta <= 0f) return;

            AdvanceRenderClock(tickDelta);

            uint floorTick = _renderTick <= 0f ? 0u : (uint)_renderTick;

            // Bounded scan: with SnapshotRate throttling, most ticks carry no snapshot at all, so
            // the bracketing pair can be several ticks apart. 64 covers any sane send cadence and
            // keeps this O(1) rather than walking the whole 1024-slot ring.
            const int MaxScan = 64;
            if (!TryFindSnapshotAtOrBefore(floorTick, MaxScan, out uint t1, out TState p1))
            {
                LastInterpolationRung = NetShiftInterpolationRung.None;
                LastControlPointSpanTicks = 0u;
                return;
            }
            if (!TryFindSnapshotAfter(t1, MaxScan, out uint t2, out TState p2))
            {
                // Rung 1: hold. One control point is not something to blend between, and
                // extrapolating past it puts the entity somewhere the server never authored.
                LastInterpolationRung = NetShiftInterpolationRung.Hold;
                LastControlPointSpanTicks = 0u;
                RestoreState(p1);
                ReportRenderedInstant(t1);
                return;
            }

            uint span = t2 - t1;
            float t = span == 0 ? 1f : (_renderTick - t1) / span;

            // Rung 3: Catmull-Rom, and only with all four control points genuinely in hand AT THE
            // SAME STRIDE. The server looks p0/p3 up at exactly one stride either side of the
            // bracketing pair, so anything else here is a curve it cannot reproduce.
            var catmull = NetShiftStateSerializerRegistry.Cache<TState>.InterpolateCatmull;
            if (catmull != null && span > 0 && UseCatmullRomInterpolation &&
                t1 >= span &&
                TryGetSnapshotExact(t1 - span, out TState p0) &&
                TryGetSnapshotExact(t2 + span, out TState p3))
            {
                LastInterpolationRung = NetShiftInterpolationRung.CatmullRom;
                LastControlPointSpanTicks = span;
                catmull(in p0, in p1, in p2, in p3, t, out TState splined);
                RestoreState(splined);
                ReportRenderedInstant(_renderTick);
                return;
            }

            // Rung 2: lerp.
            LastInterpolationRung = NetShiftInterpolationRung.Lerp;
            LastControlPointSpanTicks = span;
            interpolate(in p1, in p2, t, out TState blended);
            RestoreState(blended);
            ReportRenderedInstant(_renderTick);
        }

        /// <summary>
        /// Tells the owning client which instant on the SERVER's timeline this entity was just drawn
        /// at, so the render tick the client reports is measured rather than guessed.
        ///
        /// Only remote entities report. The local player is predicted at present time and is never a
        /// rewind target, so its render instant says nothing about what the shooter was aiming at.
        /// </summary>
        private void ReportRenderedInstant(float serverTimelineTick)
        {
            if (Identity == null || Identity.IsController) return;
            var client = Identity.Peer as BATTLEOVERRIDE.NetShift.LLAPI.NetShiftClient;
            if (client != null) client.ReportRenderTick(serverTimelineTick);
        }

        /// <summary>
        /// The same mode switch the native rewind is handed as <c>use_catmull</c>. Reading it off
        /// the peer's config rather than off a local field is what keeps the two sides in step:
        /// there is one setting, and turning it off turns the top rung off everywhere at once.
        /// </summary>
        private bool UseCatmullRomInterpolation
            => Identity != null && Identity.Peer != null && Identity.Peer.Config != null
               && Identity.Peer.Config.UseCatmullRomInterpolation;

        /// <summary>
        /// Moves the render clock one frame forward and eases it toward
        /// <c>newestSnapshot - RenderDelayBehindSnapshotTicks</c>.
        /// </summary>
        private void AdvanceRenderClock(float tickDelta)
        {
            float target = _newestRemoteTick - UnityEngine.Mathf.Max(0, RenderDelayBehindSnapshotTicks);

            if (!_renderTickInitialised)
            {
                _renderTick = target;
                _renderTickInitialised = true;
                return;
            }

            float error = _renderTick - target;

            // The band the ordinary staircase already occupies, and therefore the floor under any
            // "this is not ordinary drift" test. The target only moves when a snapshot lands, so it
            // is stale by up to one stride at all times, and the render clock sits a further
            // RenderDelayBehindSnapshotTicks back by design. Anything inside that is the mechanism working.
            float staircaseBand = UnityEngine.Mathf.Max(0, RenderDelayBehindSnapshotTicks) + _snapshotStrideTicks + 1f;

            if (UnityEngine.Mathf.Abs(error) > staircaseBand + RenderClockHardSnapTicks)
            {
                // Resume-from-sleep, a level load, or a peer that has been silent for a second:
                // easing in at ±5% would take minutes, so snap and carry on.
                _renderTick = target;
                return;
            }

            // Proportional correction on the RATE, not the position. The render clock is an
            // integrator, so proportional control converges on a ramp with no standing error - and
            // correcting the rate is invisible where correcting the position is a jump.
            float correction = UnityEngine.Mathf.Clamp(-error * RenderClockGain, -MaxRenderRateCorrection, MaxRenderRateCorrection);
            _renderTick += (UnityEngine.Time.deltaTime / tickDelta) * (1f + correction);
        }

        /// <summary>
        /// Folds one newly received snapshot tick into the measured send cadence.
        /// Fast attack, slow decay — see <see cref="_snapshotStrideTicks"/>.
        /// </summary>
        private void ObserveSnapshotSpacing(uint previousNewestTick, uint newTick)
        {
            if (!_hasRemoteState) return;                       // first snapshot: no gap to measure
            if (!TickManager.IsNewer(newTick, previousNewestTick)) return;

            float gap = newTick - previousNewestTick;
            if (gap < 1f) gap = 1f;
            if (gap > 64f) gap = 64f;                           // a resume-from-stall is not a cadence

            if (gap > _snapshotStrideTicks) _snapshotStrideTicks = gap;
            else _snapshotStrideTicks += (gap - _snapshotStrideTicks) * 0.05f;
        }

        private bool TryFindSnapshotAtOrBefore(uint tick, int maxScan, out uint foundTick, out TState state)
        {
            for (int i = 0; i < maxScan; i++)
            {
                uint candidate = tick - (uint)i;
                int slot = (int)(candidate % BUFFER_SIZE);
                if (_serverStateTickTags[slot] == candidate)
                {
                    foundTick = candidate;
                    state = _serverStateBuffer[slot];
                    return true;
                }
                if (candidate == 0) break;
            }
            foundTick = 0;
            state = default;
            return false;
        }

        private bool TryFindSnapshotAfter(uint tick, int maxScan, out uint foundTick, out TState state)
        {
            for (int i = 1; i <= maxScan; i++)
            {
                uint candidate = tick + (uint)i;
                int slot = (int)(candidate % BUFFER_SIZE);
                if (_serverStateTickTags[slot] == candidate)
                {
                    foundTick = candidate;
                    state = _serverStateBuffer[slot];
                    return true;
                }
            }
            foundTick = 0;
            state = default;
            return false;
        }

        /// <summary>Exact lookup — no scanning, so a control point is either at that tick or absent.</summary>
        private bool TryGetSnapshotExact(uint tick, out TState state)
        {
            int slot = (int)(tick % BUFFER_SIZE);
            if (_serverStateTickTags[slot] == tick)
            {
                state = _serverStateBuffer[slot];
                return true;
            }
            state = default;
            return false;
        }

        protected virtual void ClientReconcile(TState serverState, uint serverTick, uint ackTick, uint currentTick)
        {
            // The client only needs to rollback to the last snapshot (keyframe or delta)
            // and replay its local input since that frame.
            uint stateTick = serverTick;

            serverState.Tick = stateTick;



            _serverStateBuffer[(int)(stateTick % BUFFER_SIZE)] = serverState;
            if (_serverStateTickTags.IsCreated)
            {
                _serverStateTickTags[(int)(stateTick % BUFFER_SIZE)] = stateTick;
            }
            // Whether this snapshot is the newest this entity has seen, or one that arrived out of
            // order behind it. StateReplicator applies a reordered snapshot rather than dropping it
            // - it fills a hole the interpolator's control-point lattice would otherwise have, and
            // a lattice the server's per-tick hitbox history does not share is one the rewind
            // cannot reproduce - and the ring write above is indexed by tick, so filling that hole
            // is all it needs to do. Everything downstream of here is about the CURRENT instant,
            // and a snapshot from behind the newest is not evidence about that.
            bool advancesNewest = !_hasRemoteState || TickManager.IsNewer(stateTick, _newestRemoteTick);
            if (advancesNewest)
            {
                ObserveSnapshotSpacing(_newestRemoteTick, stateTick);
                _newestRemoteTick = stateTick;
                _hasRemoteState = true;
            }


            
            // Rewind and Replay logic is now handled globally by NetShiftPredictionManager
            
            if (Identity.Peer is NetShiftServer)
            {
                return;
            }

            if (!Identity.IsController || _predictionMode == NetShiftPredictionMode.Disabled)
            {
                OnRemoteStateReceived(serverState);

                // Checking the flag alone was the defect: with InterpolateRemoteEntities true and no
                // interpolator present, remote state was received and then applied by nobody, so every
                // remote entity sat frozen at its spawn pose. Requiring an actual claimant means the
                // state is always applied by something - the built-in interpolator in Update() below
                // counts as a claimant only when the state struct actually opted a field into
                // blending, so a struct with no [NetShiftInterpolate] fields still snaps here.
                //
                // `advancesNewest` because this branch is the SNAP path: it puts the entity on
                // screen at stateTick, and doing that for a reordered snapshot would drag it back
                // to an instant it has already moved past. The interpolated path has no such
                // problem - it reads the ring by tick, and the extra sample is exactly what it
                // wanted.
                if (advancesNewest && (!InterpolateRemoteEntities || !(HasRemoteStateConsumer || HasGeneratedInterpolator)))
                {
                    RestoreState(serverState);

                    // Snapping is a render too, and it is the honest answer for an entity with no
                    // interpolator: it is on screen at exactly the tick this snapshot describes.
                    // Without this the client would fall back to LatestSnapshotServerTick, which is
                    // the same number in the common case but not when this entity's own stream is
                    // behind the newest snapshot the client has accepted overall.
                    ReportRenderedInstant(stateTick);
                }
                return;
            }

            if (!_hasServerState || TickManager.IsNewer(stateTick, _lastServerTick))
            {
                if (NetShiftStateSerializerRegistry.Cache<TState>.DetectChanges != null && _hasServerState)
                {
                    NetShiftStateSerializerRegistry.Cache<TState>.DetectChanges(ref serverState, ref _lastServerState, this);
                }

                if (!_hasServerState)
                {
                    // Snap the transform/state to the server's initial spawn state immediately
                    RestoreState(serverState);

                    // Warm up buffers with the initial state to prevent any trash desyncs on startup
                    for (int i = 0; i < BUFFER_SIZE; i++)
                    {
                        _stateBuffer[i] = serverState;
                        _serverStateBuffer[i] = serverState;
                    }
                }

                _lastServerState = serverState;
                _lastServerTick = ackTick;
                _hasServerState = true;
                
                // Rewind and Replay logic is now handled globally by NetShiftPredictionManager
            }
        }

        #region NetShift Engine Internals

        // Explicit interface implementations that connect PredictedBehaviour to the low-level LLAPI prediction runner.
        // These are hidden from game-level autocomplete to avoid developer error.

        NetShiftPredictionMode INativePredictableEntity.PredictionMode => _predictionMode;

        bool INativePredictableEntity.HasNewServerState(uint tick)
        {
            if (!_serverStateBuffer.IsCreated) return false;
            TState serverState = _serverStateBuffer[(int)(tick % BUFFER_SIZE)];
            return serverState.Tick == tick;
        }

        uint INativePredictableEntity.EntityId => Identity.NetShiftEntityId;
        bool INativePredictableEntity.IsController => Identity.IsController;
        NetShiftPeer INativePredictableEntity.Peer => Identity.Peer;

        unsafe void* INativePredictableEntity.GetStateBufferPtr()
        {
            return Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(_stateBuffer);
        }

        unsafe void* INativePredictableEntity.GetServerStateBufferPtr()
        {
            return Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(_serverStateBuffer);
        }

        int INativePredictableEntity.StateStride => Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<TState>();
        int INativePredictableEntity.BufferSize => BUFFER_SIZE;

        bool INativePredictableEntity.NeedsReconciliation(uint serverTick, uint ackTick)
        {
            if (!_hasServerState) return false;
            
            uint checkTick = serverTick;
            if (Identity != null && Identity.IsController && Identity.Peer is BATTLEOVERRIDE.NetShift.LLAPI.NetShiftClient)
            {
                checkTick = ackTick;
            }

            TState predictedState = _stateBuffer[(int)(checkTick % BUFFER_SIZE)];
            TState serverState = _serverStateBuffer[(int)(serverTick % BUFFER_SIZE)];
            
            if (predictedState.Tick == checkTick)
            {
                return NeedsReconciliation(predictedState, serverState);
            }

            return true;
        }

        void INativePredictableEntity.RestoreStateFromBuffer(uint tick)
        {
            TState serverState = _serverStateBuffer[(int)(tick % BUFFER_SIZE)];
            RestoreState(serverState);

        }

        void INativePredictableEntity.ExecuteInputFromBuffer(uint tick, bool isResimulation)
        {
            var cachedInput = _inputBuffer[(int)(tick % BUFFER_SIZE)];
            if (cachedInput.Tick == tick)
            {
                ExecuteInput(cachedInput, isResimulation);
            }
        }

        unsafe void INativePredictableEntity.CaptureStateToBuffer(uint tick)
        {
            var correctedState = CaptureState();
            correctedState.Tick = tick;
            _stateBuffer[(int)(tick % BUFFER_SIZE)] = correctedState;
        }

        unsafe void INetShiftEntityPrediction.ApplyShardState(byte[] data, int offset, int length, uint tick)
        {
            if (data == null || length <= 0) return;
            if (NetShiftStateSerializerRegistry.Cache<TState>.DeserializeKeyframe != null)
            {
                fixed (byte* ptr = &data[offset])
                {
                    // Windowed to exactly this entity's payload. The NativeArray wrapper the
                    // DataStreamReader needed is gone with it - the bit reader takes the pointer
                    // and length directly.
                    var reader = new BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftBitReader(ptr, length);
                    NetShiftStateSerializerRegistry.Cache<TState>.DeserializeKeyframe(ref reader, out TState shardState);
                    shardState.Tick = tick;
                    _serverStateBuffer[(int)(tick % BUFFER_SIZE)] = shardState;
                }
            }
        }

        #endregion
    }
}


