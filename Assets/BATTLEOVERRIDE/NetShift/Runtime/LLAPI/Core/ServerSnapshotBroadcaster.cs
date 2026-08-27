// [NetShift LLAPI]
using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI;

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;



namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    public sealed class ServerSnapshotBroadcaster : System.IDisposable
    {
        // ── Phase labels ─────────────────────────────────────────────────────────────────────
        //
        // Broadcast() was timed by exactly one label, PhaseTotal, and both AoiQueryBenchmarks and
        // SnapshotBroadcastBenchmarks read it — the first publishing it as "AoiQueryCpuMs", which
        // it never was: at 5000x100 that label reads ~26.8 ms while the native AOI query alone
        // measures 2.81 ms in NetShiftCore/examples/aoi_bench.rs at the same configuration. The
        // other ~24 ms had no attribution at all.
        //
        // The phases below partition the method. They are const strings rather than literals so a
        // metric and the code that produces it cannot drift apart, and so a reader can find every
        // consumer of a label from its declaration. The sum of the phases is slightly under
        // PhaseTotal — the difference is the peer-list copy and the capacity checks at the top of
        // the method, which are O(peers) and not worth their own scope.
        //
        // PhaseTotal is deliberately unchanged so the committed baseline stays comparable.
        public const string PhaseTotal = "netshift_server_snapshot_broadcast";

        /// <summary>
        /// The whole managed gather: ONE pass over every entity that reads its transform, captures
        /// its server state, and writes its <c>FfiEntityStateHistoryInfo</c> record.
        ///
        /// <para>This replaces three labels — <c>gather_positions</c>, <c>gather_state</c> and
        /// <c>marshal_entities</c> — which partitioned three separate passes that no longer exist.
        /// They measured 1.52 ms of the 2.24 ms broadcast at 1000x10 and 8.31 ms of 29.14 ms at
        /// 5000x100, and roughly half of that was redundant: the position was read six times per
        /// entity (interface-dispatched <c>transform</c> plus <c>get_position</c>, three times over)
        /// and then thrown into a per-tick TempJob hash map so that the third pass could look it
        /// back up, alongside a managed <c>Dictionary</c> lookup to recover a <c>DomainId</c> the
        /// first pass already held. All of that existed only because the third pass iterated a hash
        /// map instead of the entity list.</para>
        ///
        /// <para>Keeping any of the three would mean keeping a loop split whose only remaining
        /// purpose was to be timed separately, so they are gone rather than left reporting a stale
        /// value each tick.</para>
        /// </summary>
        public const string PhaseGather = "netshift_server_snapshot_broadcast_gather";

        /// <summary>Managed, O(peers): flatten observer ids, observed domains and pending despawns.</summary>
        public const string PhasePeerLists = "netshift_server_snapshot_broadcast_gather_peerlists";

        /// <summary>Managed, O(peers): fill the FfiPeerInfo array handed to Rust.</summary>
        public const string PhaseMarshalPeers = "netshift_server_snapshot_broadcast_marshal_peers";

        /// <summary>The ComputeAoi FFI call: spatial tree rebuild plus the per-peer visibility query.</summary>
        public const string PhaseAoiQuery = "netshift_server_snapshot_broadcast_aoi_query";

        /// <summary>
        /// The optional IAoiLogicFilter job, schedule and Complete. Recorded only on ticks where a
        /// filter is installed, so a scenario without one publishes no sample rather than a zero.
        /// </summary>
        public const string PhaseAoiFilter = "netshift_server_snapshot_broadcast_aoi_filter";

        /// <summary>The BroadcastSnapshotsFiltered FFI call: per-peer snapshot packing and send.</summary>
        public const string PhasePack = "netshift_server_snapshot_broadcast_pack";

        /// <summary>
        /// Managed: folding the native enter/exit list into the pending-despawn queue.
        ///
        /// <para>This was a per-peer merge-walk against <c>PreviousVisibleEntities</c>, and it was
        /// the largest single phase of the broadcast — 10.70 ms of 28.29 ms at 5000x100, larger than
        /// packing. It cost a full pass per peer to compute an XOR+sum hash of the visible set even
        /// on its unchanged fast path, then two or three more passes when the set had changed.</para>
        ///
        /// <para>It is gone because per-entity baselines need a per-(peer, entity) record anyway,
        /// and once that exists "what entered and left" falls out of the same lookup: an insert into
        /// the table is an enter, and a record not touched this tick is an exit. See
        /// <c>NetShiftCore/src/core/replication.rs</c>. What is left here is O(changes), not
        /// O(peers x visible) — in a settled world, nothing at all.</para>
        /// </summary>
        public const string PhaseVisibilityDiff = "netshift_server_snapshot_broadcast_visibility";

        private NetShiftServer _server;
        private List<PeerConnection> _cachedPeersList;

        // Desync gate scratch (docs/NetShift_Replay_And_Desync_Gate_Plan.md, Phase C). Reused
        // across ticks; grows only when the entity count grows past what it already holds. Only
        // ever touched while a recorder is active - see NoteStateHashForDesyncGate.
        private byte[] _hashScratch;
        private NetShiftCoreNative.FfiEntityStateBytes[] _hashEntityBytes;
        private const int HashScratchBytesPerEntity = 512;

        private struct PeerWorkspace
        {
            public NativeArray<byte> Buffer;
            public byte[] PacketBytes;
        }
        
        private PeerWorkspace[] _workspaces;

        // Persistent per-tick arrays — allocated once, resized on demand, cleared each tick.
        // Eliminates 9+ TempJob alloc/dispose cycles per broadcast.
        private NativeArray<uint> _baseTicksArray;
        private NativeArray<uint> _connectionIdsArray;
        private NativeArray<uint> _peerVisibleEntities;
        private NativeArray<int> _peerVisibleCounts;

        // Where the native side writes each peer's enter/exit list. Sized 2x the visible cap
        // because a tick can in principle turn over the whole set: every previously visible entity
        // exits and a whole new set enters. Never both full in practice, but a dropped exit is a
        // permanent client-side ghost, so the buffer is sized for the bound rather than the norm.
        private NativeArray<uint> _peerVisibilityChanges;
        private NativeArray<int> _peerVisibilityChangeCounts;

        /// <summary>
        /// Per peer, how many entities the native AOI found for it and then threw away because the
        /// result did not fit — see <c>FfiPeerInfo.DiscardedOutPtr</c>, which points into this.
        ///
        /// <para>This array existed, was allocated, resized and disposed, and was summed into the
        /// <c>[AOI Backpressure]</c> warning below — and nothing on either side of the FFI ever
        /// wrote it, because <c>FfiPeerInfo</c> had no field to write it through. A persistent
        /// NativeArray is zero-initialised, so the sum was always 0, the warning could never fire,
        /// and the one diagnostic for a peer being silently starved of distant entities was dead
        /// from the day it was written. Seeded to <see cref="DiscardedUnwritten"/> each tick so
        /// that state is now detectable rather than indistinguishable from a healthy zero.</para>
        /// </summary>
        private NativeArray<int> _peerDiscardedCounts;
        private NativeArray<float> _peerCloseRanges;
        private NativeArray<float> _peerFarRanges;
        private NativeArray<uint> _flatObserverIds;
        private NativeArray<int2> _peerObserverOffsets;
        private NativeArray<DataStreamWriter> _writersArray;
        private NativeArray<int> _representativeMap;
        private NativeArray<int> _payloadLengths;
        private int _lastPeerCapacity;
        private int _lastObserverCapacity;
        private JobHandle _backgroundTicksHandle;

        /// <summary>
        /// <see cref="NetShiftServerConfig.MaxVisibleEntitiesPerPeer"/>, read ONCE at construction.
        ///
        /// <para>Held in a field rather than re-read each tick because it sizes the persistent
        /// per-peer buffers allocated in the constructor, and <see cref="EnsurePeerArrays"/> only
        /// reallocates on a peer-count increase. Re-reading a config the integrator had since
        /// changed would hand Rust a <c>VisibleOutCapacity</c> larger than the buffer behind it,
        /// which is a native write past the end of a NativeArray rather than a wrong number.</para>
        /// </summary>
        private readonly int _maxVisibleEntitiesPerPeer;

        /// <summary>
        /// Seeded into every <see cref="_peerDiscardedCounts"/> slot before each dispatch. Negative
        /// is a value ComputeAoi cannot legitimately produce, so "the native side never wrote this"
        /// stays distinguishable from "the native side wrote a real 0" — the distinction whose
        /// absence let this metric read a healthy zero for its entire life.
        /// </summary>
        private const int DiscardedUnwritten = -1;

        /// <summary>
        /// Minimum ticks between two <c>[AOI Backpressure]</c> log lines.
        ///
        /// <para>Sustained truncation is a steady state, not an event: a world that exceeds the cap
        /// exceeds it on EVERY tick, so an unthrottled warning is 60 identical lines a second that
        /// bury everything else in the log. The counter behind it is still recorded every tick —
        /// throttling a metric would make the metric wrong. Only the human-readable line is rate
        /// limited, and it carries the peak seen since the previous one, so nothing is lost by
        /// suppressing the lines in between.</para>
        /// </summary>
        private const uint BackpressureLogIntervalTicks = 600;
        private uint _lastBackpressureLogTick;
        private bool _backpressureEverLogged;
        private int _backpressurePeakSinceLog;
        private bool _discardedUnwrittenReported;

        // Fallback used only when ServerConfig.WorldBounds is degenerate (e.g. a caller
        // that never set it, defaulting to Vector3.zero on both min and max - the exact
        // shape NetShiftCoreFFITests.cs's payload has). A zero-volume AABB would build a
        // zero-size spatial tree that force-inserts every entity into a single fallback
        // child (see octree.rs::subdivide), making them invisible to any localized query.
        private static readonly UnityEngine.Vector3 FallbackWorldBoundsMin = new UnityEngine.Vector3(-10000f, -1000f, -10000f);
        private static readonly UnityEngine.Vector3 FallbackWorldBoundsMax = new UnityEngine.Vector3(10000f, 1000f, 10000f);
        private bool _worldBoundsWarned;

        /// <summary>
        /// One rung of the rate ladder as the native payload wants it: three intervals, three
        /// splits and a count, resolved from <see cref="NetShiftConfig.AoiRateTierIntervals"/> or
        /// from the two-rung <see cref="NetShiftConfig.AoiFarRangeLodRate"/> default.
        ///
        /// <para>Resolved per broadcast rather than cached, because tests and tools change
        /// <c>AoiFarRangeLodRate</c> on a running server and expect the next tick to honour it —
        /// <c>FarLodEntity_KeepsItsSettledFields_OnEveryResidueOfTheOldKeyframeCadence</c> does
        /// exactly that. It is a handful of array reads per tick, not per peer.</para>
        /// </summary>
        private void ResolveRateLadder(out uint count, out uint i0, out uint i1, out uint i2,
                                       out float s0, out float s1, out float s2)
        {
            const int MaxTiers = 3;   // mirrors MAX_RATE_TIERS in NetShiftCore/src/spatial/aoi.rs
            var intervals = _server.ServerConfig.AoiRateTierIntervals;
            var splits = _server.ServerConfig.AoiRateTierSplits;

            uint[] resolvedIntervals;
            float[] resolvedSplits;
            if (intervals != null && splits != null &&
                intervals.Length == splits.Length &&
                intervals.Length >= 1 && intervals.Length <= MaxTiers)
            {
                resolvedIntervals = intervals;
                resolvedSplits = splits;
            }
            else
            {
                resolvedIntervals = new uint[] { 1, Math.Max(1u, _server.ServerConfig.AoiFarRangeLodRate) };
                resolvedSplits = new float[] { 0f, 1f };
            }

            count = (uint)resolvedIntervals.Length;
            i0 = resolvedIntervals[0];
            i1 = resolvedIntervals.Length > 1 ? resolvedIntervals[1] : 1u;
            i2 = resolvedIntervals.Length > 2 ? resolvedIntervals[2] : 1u;
            s0 = resolvedSplits[0];
            s1 = resolvedSplits.Length > 1 ? resolvedSplits[1] : 1f;
            s2 = resolvedSplits.Length > 2 ? resolvedSplits[2] : 1f;
        }

        /// <summary>
        /// The per-tick byte budget one connection's snapshot may take, from the per-second cap in
        /// config. 0 (uncapped) stays 0.
        ///
        /// <para>The conversion is the one place an engine concept legitimately enters: a rate in
        /// bytes per SECOND is what an operator provisions and what a bandwidth bill is measured in,
        /// and ticks per second is a Unity number. The core sees only a byte count per tick, which
        /// is why it needs no notion of wall-clock time at all.</para>
        /// </summary>
        private int SnapshotByteBudgetPerTick()
        {
            int perSecond = _server.ServerConfig.MaxSnapshotBytesPerSecondPerPeer;
            if (perSecond <= 0) return 0;
            float fixedDelta = UnityEngine.Time.fixedDeltaTime;
            if (fixedDelta <= 0f) return 0;
            float ticksPerSecond = 1f / fixedDelta;
            if (ticksPerSecond <= 0f) return 0;
            // At least one byte, so a misconfigured tiny cap throttles rather than mutes: the packer
            // exempts the first record of a packet from the budget for exactly this reason.
            return Math.Max(1, (int)(perSecond / ticksPerSecond));
        }

        private (UnityEngine.Vector3 min, UnityEngine.Vector3 max) GetValidatedWorldBounds()
        {
            var min = _server.ServerConfig.WorldBoundsMin;
            var max = _server.ServerConfig.WorldBoundsMax;
            bool degenerate = min.x >= max.x || min.y >= max.y || min.z >= max.z;
            if (degenerate)
            {
                if (!_worldBoundsWarned)
                {
                    _worldBoundsWarned = true;
                    UnityEngine.Debug.LogError($"[ServerSnapshotBroadcaster] ServerConfig.WorldBounds is degenerate (Min={min}, Max={max} - every axis must have Min < Max). " +
                        $"Falling back to {FallbackWorldBoundsMin}/{FallbackWorldBoundsMax}. Set WorldBoundsMin/Max to your actual world extents.");
                }
                return (FallbackWorldBoundsMin, FallbackWorldBoundsMax);
            }
            return (min, max);
        }

        public ServerSnapshotBroadcaster(NetShiftServer server)
        {
            _server = server;
            _cachedPeersList = new List<PeerConnection>(1024);
            
            _workspaces = new PeerWorkspace[64];
            for (int i = 0; i < _workspaces.Length; i++)
            {
                _workspaces[i] = new PeerWorkspace
                {
                    Buffer = new NativeArray<byte>(1024 * 128, Allocator.Persistent),
                    PacketBytes = new byte[1024 * 128 + MessageHeader.HEADER_SIZE]
                };
            }
            
            // Pre-allocate space for 10000 entities (e.g. 100 peers * 100 visible entities on average).
            // This avoids runtime dynamic resizing stutters while supporting dynamic expansion if exceeded.

            // Pre-allocate persistent arrays with sensible initial capacities
            int initialPeerCap = 64;
            int initialObserverCap = 128;

            // Null when a caller constructs a broadcaster against a server that was never
            // Initialize()d, which several tests do. Clamped to at least 1 because every buffer
            // below is sized by it and Rust divides the visible array into per-peer windows of
            // exactly this width.
            _maxVisibleEntitiesPerPeer = Math.Max(1, _server.ServerConfig?.MaxVisibleEntitiesPerPeer ?? 1024);
            int maxVisibleEntitiesPerPeer = _maxVisibleEntitiesPerPeer;

            _lastPeerCapacity = initialPeerCap;
            _lastObserverCapacity = initialObserverCap;

            _baseTicksArray = new NativeArray<uint>(initialPeerCap, Allocator.Persistent);
            _connectionIdsArray = new NativeArray<uint>(initialPeerCap, Allocator.Persistent);
            _peerVisibleEntities = new NativeArray<uint>(initialPeerCap * maxVisibleEntitiesPerPeer, Allocator.Persistent);
            _peerVisibleCounts = new NativeArray<int>(initialPeerCap, Allocator.Persistent);
            _peerVisibilityChanges = new NativeArray<uint>(initialPeerCap * maxVisibleEntitiesPerPeer * 2, Allocator.Persistent);
            _peerVisibilityChangeCounts = new NativeArray<int>(initialPeerCap, Allocator.Persistent);
            _peerDiscardedCounts = new NativeArray<int>(initialPeerCap, Allocator.Persistent);
            _peerCloseRanges = new NativeArray<float>(initialPeerCap, Allocator.Persistent);
            _peerFarRanges = new NativeArray<float>(initialPeerCap, Allocator.Persistent);
            _flatObserverIds = new NativeArray<uint>(initialObserverCap, Allocator.Persistent);
            _peerObserverOffsets = new NativeArray<int2>(initialPeerCap, Allocator.Persistent);
            _writersArray = new NativeArray<DataStreamWriter>(initialPeerCap, Allocator.Persistent);
            _representativeMap = new NativeArray<int>(initialPeerCap, Allocator.Persistent);
            _payloadLengths = new NativeArray<int>(initialPeerCap, Allocator.Persistent);

        }

        private void EnsureWorkspaces(int count)
        {
            if (_workspaces.Length >= count) return;
            int oldLen = _workspaces.Length;
            int newLen = oldLen * 2;
            while (newLen < count) newLen *= 2;
            Array.Resize(ref _workspaces, newLen);
            int bufferSize = Math.Max(1024 * 128, _server.ServerConfig.MaxFragmentChunkSize);
            for (int i = oldLen; i < newLen; i++)
            {
                _workspaces[i] = new PeerWorkspace
                {
                    Buffer = new NativeArray<byte>(bufferSize, Allocator.Persistent),
                    PacketBytes = new byte[bufferSize + MessageHeader.HEADER_SIZE]
                };
            }
        }

        /// <summary>
        /// Ensure peer-count-dependent persistent arrays have sufficient capacity.
        /// Disposes old arrays and reallocates only when capacity is insufficient.
        /// </summary>
        private void EnsurePeerArrays(int peerCount, int maxVisibleEntitiesPerPeer)
        {
            if (peerCount <= _lastPeerCapacity) return;

            int newCap = _lastPeerCapacity;
            while (newCap < peerCount) newCap *= 2;

            if (_baseTicksArray.IsCreated) _baseTicksArray.Dispose();
            if (_connectionIdsArray.IsCreated) _connectionIdsArray.Dispose();
            if (_peerVisibleEntities.IsCreated) _peerVisibleEntities.Dispose();
            if (_peerVisibleCounts.IsCreated) _peerVisibleCounts.Dispose();
            if (_peerVisibilityChanges.IsCreated) _peerVisibilityChanges.Dispose();
            if (_peerVisibilityChangeCounts.IsCreated) _peerVisibilityChangeCounts.Dispose();
            if (_peerDiscardedCounts.IsCreated) _peerDiscardedCounts.Dispose();
            if (_peerCloseRanges.IsCreated) _peerCloseRanges.Dispose();
            if (_peerFarRanges.IsCreated) _peerFarRanges.Dispose();
            if (_peerObserverOffsets.IsCreated) _peerObserverOffsets.Dispose();
            if (_writersArray.IsCreated) _writersArray.Dispose();
            if (_representativeMap.IsCreated) _representativeMap.Dispose();
            if (_payloadLengths.IsCreated) _payloadLengths.Dispose();

            _baseTicksArray = new NativeArray<uint>(newCap, Allocator.Persistent);
            _connectionIdsArray = new NativeArray<uint>(newCap, Allocator.Persistent);
            _peerVisibleEntities = new NativeArray<uint>(newCap * maxVisibleEntitiesPerPeer, Allocator.Persistent);
            _peerVisibleCounts = new NativeArray<int>(newCap, Allocator.Persistent);
            _peerVisibilityChanges = new NativeArray<uint>(newCap * maxVisibleEntitiesPerPeer * 2, Allocator.Persistent);
            _peerVisibilityChangeCounts = new NativeArray<int>(newCap, Allocator.Persistent);
            _peerDiscardedCounts = new NativeArray<int>(newCap, Allocator.Persistent);
            _peerCloseRanges = new NativeArray<float>(newCap, Allocator.Persistent);
            _peerFarRanges = new NativeArray<float>(newCap, Allocator.Persistent);
            _peerObserverOffsets = new NativeArray<int2>(newCap, Allocator.Persistent);
            _writersArray = new NativeArray<DataStreamWriter>(newCap, Allocator.Persistent);
            _representativeMap = new NativeArray<int>(newCap, Allocator.Persistent);
            _payloadLengths = new NativeArray<int>(newCap, Allocator.Persistent);

            _lastPeerCapacity = newCap;
        }

        /// <summary>
        /// Ensure observer ID flat array has sufficient capacity.
        /// </summary>
        private void EnsureObserverArray(int totalObservers)
        {
            if (totalObservers <= _lastObserverCapacity) return;

            int newCap = _lastObserverCapacity;
            while (newCap < totalObservers) newCap *= 2;

            if (_flatObserverIds.IsCreated) _flatObserverIds.Dispose();
            _flatObserverIds = new NativeArray<uint>(newCap, Allocator.Persistent);
            _lastObserverCapacity = newCap;
        }

        /// <summary>
        /// Hashes this tick's authoritative world state and appends it to the active recorder, if
        /// any - the desync gate's baseline (docs/NetShift_Replay_And_Desync_Gate_Plan.md, Phase
        /// C). A no-op unless a recorder is active, so this costs nothing on the common path.
        ///
        /// Reuses exactly the inputs the gather loop above already produced for the real packer:
        /// <c>info.StateBufferPtr</c> is the base of the entity's server-state ring
        /// (<see cref="Prediction.NetShiftPredictedBehaviour{TState}.GetStateHistoryInfo"/>), and
        /// <c>tick % info.Capacity</c> is the same slot index the delta baseline lookup uses for
        /// any other tick - <c>ServerCaptureState(tick)</c> (called earlier in the gather loop)
        /// just wrote this tick's state into exactly that slot. <c>SerializeKeyframeRaw</c> is the
        /// same Burst codec the packer calls for a real keyframe; this just calls it directly
        /// instead of crossing into Rust and back.
        ///
        /// <c>targetConnectionId</c> is fixed at 0 for every entity, every tick - not a real
        /// connection, and not <c>info.OwnerId</c> (a <c>ulong</c> player id in a different id
        /// space, not the <c>uint</c> connection id this parameter actually is). If a codec
        /// redacts a field by target, hashing always asks for connection 0's view, which is
        /// wrong as "the true unredacted state" but consistent - the same redaction is applied on
        /// both sides of any comparison this gate makes, which is the property a desync gate
        /// actually needs. Getting the genuinely unredacted view would need a codec contract this
        /// project does not have (a serialize call with no target at all).
        ///
        /// An entity with no latched serializer (no <see cref="Prediction.INetShiftEntityPrediction"/>,
        /// or one not yet latched) is skipped - it contributes nothing to the packer's own output
        /// either, so consistently excluding it here keeps the hash a function of what actually
        /// replicates.
        /// </summary>
        // Not a real connection - see the method doc above for why 0 is used unconditionally.
        private const uint HashTargetConnectionId = 0;

        private unsafe void NoteStateHashForDesyncGate(
            uint tick, NativeArray<NetShiftCoreNative.FfiEntityStateHistoryInfo> ffiEntities, int entityCount)
        {
            if (!NetShiftCoreNative.IsBound || _server.NativeContext == 0) return;
            if (NetShiftCoreNative.netshift_recording_is_active(_server.NativeContext) != 1) return;
            if (entityCount == 0)
            {
                ulong emptyHash = 0;
                NetShiftCoreNative.netshift_hash_world_state(null, 0, &emptyHash);
                NetShiftCoreNative.netshift_recording_note_state_hash(_server.NativeContext, tick, emptyHash);
                return;
            }

            int neededScratch = entityCount * HashScratchBytesPerEntity;
            if (_hashScratch == null || _hashScratch.Length < neededScratch)
                _hashScratch = new byte[neededScratch];
            if (_hashEntityBytes == null || _hashEntityBytes.Length < entityCount)
                _hashEntityBytes = new NetShiftCoreNative.FfiEntityStateBytes[entityCount];

            int usedEntities = 0;
            fixed (byte* scratchBase = _hashScratch)
            {
                for (int i = 0; i < entityCount; i++)
                {
                    var info = ffiEntities[i];
                    if (!info.SerializeKeyframeRaw.IsCreated || info.StateBufferPtr == null || info.Capacity <= 0)
                        continue;

                    byte* slotPtr = (byte*)info.StateBufferPtr + (tick % (uint)info.Capacity) * (uint)info.Stride;
                    byte* dest = scratchBase + (usedEntities * HashScratchBytesPerEntity);

                    int bytesWritten;
                    info.SerializeKeyframeRaw.Invoke(
                        dest, HashScratchBytesPerEntity, &bytesWritten, slotPtr, HashTargetConnectionId, info.ControllerId);

                    // Defensive: a codec reporting a negative or over-capacity length is not a
                    // shape this hash can trust, so skip rather than hash whatever garbage a
                    // buffer overrun would otherwise read.
                    if (bytesWritten < 0 || bytesWritten > HashScratchBytesPerEntity)
                        continue;

                    _hashEntityBytes[usedEntities] = new NetShiftCoreNative.FfiEntityStateBytes
                    {
                        EntityId = info.EntityId,
                        DataLen = (uint)bytesWritten,
                        DataPtr = dest,
                    };
                    usedEntities++;
                }

                ulong hash = 0;
                fixed (NetShiftCoreNative.FfiEntityStateBytes* entitiesPtr = _hashEntityBytes)
                {
                    NetShiftCoreNative.netshift_hash_world_state(entitiesPtr, usedEntities, &hash);
                }
                NetShiftCoreNative.netshift_recording_note_state_hash(_server.NativeContext, tick, hash);
            }
        }

        public void Dispose()
        {
            _backgroundTicksHandle.Complete();
            if (_workspaces != null)
            {
                for (int i = 0; i < _workspaces.Length; i++)
                {
                    if (_workspaces[i].Buffer.IsCreated) _workspaces[i].Buffer.Dispose();
                }
            }
            // Dispose persistent arrays
            if (_baseTicksArray.IsCreated) _baseTicksArray.Dispose();
            if (_connectionIdsArray.IsCreated) _connectionIdsArray.Dispose();
            if (_peerVisibleEntities.IsCreated) _peerVisibleEntities.Dispose();
            if (_peerVisibleCounts.IsCreated) _peerVisibleCounts.Dispose();
            if (_peerVisibilityChanges.IsCreated) _peerVisibilityChanges.Dispose();
            if (_peerVisibilityChangeCounts.IsCreated) _peerVisibilityChangeCounts.Dispose();
            if (_peerDiscardedCounts.IsCreated) _peerDiscardedCounts.Dispose();
            if (_peerCloseRanges.IsCreated) _peerCloseRanges.Dispose();
            if (_peerFarRanges.IsCreated) _peerFarRanges.Dispose();
            if (_flatObserverIds.IsCreated) _flatObserverIds.Dispose();
            if (_peerObserverOffsets.IsCreated) _peerObserverOffsets.Dispose();
            if (_writersArray.IsCreated) _writersArray.Dispose();
            if (_representativeMap.IsCreated) _representativeMap.Dispose();
            if (_payloadLengths.IsCreated) _payloadLengths.Dispose();
        }

        public void OnPeerDisconnected(PeerConnection peer)
        {
            _backgroundTicksHandle.Complete();
        }

        /// <summary>
        /// Queues an entity removal for one peer. Idempotent: an id already queued is not added
        /// twice, so an entity that repeatedly crosses the AOI boundary cannot grow the list.
        /// </summary>
        private static void QueueDespawn(PeerConnection peer, uint entityId)
        {
            if (entityId == 0 || entityId == AoiVisibility.EmptySlot) return;
            var pending = peer.PendingDespawns;
            if (!pending.IsCreated) return;
            for (int i = 0; i < pending.Length; i++)
            {
                if (pending[i].EntityId == entityId) return;
            }
            pending.Add(new PendingDespawn { EntityId = entityId, FirstEmittedTick = 0 });
        }

        /// <summary>
        /// Withdraws a queued removal because the entity became visible to this peer again before
        /// the despawn was acknowledged. Without this, the queued record would tear down the entity
        /// that the re-entry keyframe just recreated.
        /// </summary>
        private static void CancelDespawn(PeerConnection peer, uint entityId)
        {
            var pending = peer.PendingDespawns;
            if (!pending.IsCreated) return;
            for (int i = pending.Length - 1; i >= 0; i--)
            {
                if (pending[i].EntityId == entityId) pending.RemoveAtSwapBack(i);
            }
        }

        public void Broadcast(uint tick)
        {
            _backgroundTicksHandle.Complete();
            using var _ = StatShift.Measure(PhaseTotal);

            bool useOctree = _server.ServerConfig.DimensionMode == AoiDimensionMode.Octree3D;


            // There is deliberately no packet-level keyframe decision here any more. It used to be
            // `tick % ticksPerSnapshot == 0`, which handed EVERY peer a full keyframe for EVERY
            // entity on the same tick — one tick in three at 60 Hz / SnapshotRate 20 — and is why
            // every bandwidth metric's mean was ~2.5x its median. The native packer now decides per
            // (peer, entity): a record is a keyframe exactly when that entity has no baseline this
            // peer can decode against, which staggers itself and needs no cadence.

            // Use pre-sorted entity list from the registry — zero per-tick sort cost.
            var allEntities = _server.NetShiftEntities.AllSorted;
            int allEntitiesCount = allEntities.Count;

            _cachedPeersList.Clear();
            _cachedPeersList.AddRange(_server.Connections.Authenticated);
            int peerCount = _cachedPeersList.Count;
            if (peerCount == 0) return;

            int maxVisibleEntitiesPerPeer = _maxVisibleEntitiesPerPeer;
            EnsureWorkspaces(peerCount);
            EnsurePeerArrays(peerCount, maxVisibleEntitiesPerPeer);

            for (int i = 0; i < peerCount; i++)
            {
                _baseTicksArray[i] = _cachedPeersList[i].LastAcknowledgedSnapshotTick;
                _connectionIdsArray[i] = _cachedPeersList[i].ConnectionId;
            }

            // The FFI entity records. Written straight from the gather loop below, in
            // NetShiftEntityId order, because that is the order `allEntities` is already in.
            //
            // Rust does not care which order it gets them in — ComputeAoi buckets them into a hash
            // map by domain and the tree is a counting sort, BroadcastSnapshotsFiltered keys a hash
            // map by entity id, and the visible set each peer gets back is explicitly re-sorted by
            // (id, LOD) in aoi.rs before it is written out. The previous order was NativeHashMap
            // bucket order, i.e. arbitrary; sorted is strictly more deterministic and identical on
            // the wire.
            var ffiEntities = new NativeArray<NetShiftCoreNative.FfiEntityStateHistoryInfo>(
                allEntitiesCount, Allocator.Temp);

            // ── The managed gather ───────────────────────────────────────────────────────────
            //
            // One pass. Everything an entity contributes to this tick is read while that entity is
            // in hand: its transform, its captured state, and the ids the record carries.
            //
            // It was three passes, and two of them existed to undo the first. Pass 1 read the
            // position into a per-tick `TempJob` NativeHashMap sized 2x the entity count; pass 3
            // iterated THAT MAP rather than the entity list, so it had to copy the map back out
            // through `GetKeyValueArrays` (two more Temp allocations), look the position up again by
            // id, and go to the managed registry Dictionary a third time to recover a `DomainId`
            // that pass 1 had held in a local. At 5000 entities that was a 10,000-slot allocation,
            // 5,000 inserts, 5,000 native lookups and 5,000 managed lookups per tick, all to move
            // two fields between two loops over the same list.
            //
            // The position itself was read SIX times: `entity` is an interface, so each
            // `entity.transform.position.x` is an interface-dispatched `transform` fetch and a
            // `Transform.get_position` call, and it was written out per axis. It is read once now.
            // (`CaptureState()` reads it again, but that is the game's own code and its own
            // contract — see the note in the summary of this method's phase label.)
            unsafe
            {
                using (StatShift.Measure(PhaseGather))
                {
                    for (int i = 0; i < allEntitiesCount; i++)
                    {
                        var entity = allEntities[i];
                        uint entityId = entity.NetShiftEntityId;
                        var position = entity.transform.position;

                        // Cached prediction — no per-tick GetComponent call. Null for an entity
                        // with no NetShiftPredictedBehaviour: it still gets a record, so the AOI
                        // can see it, but with no serializer the packer emits nothing for it.
                        var prediction = entity.EntityPrediction;
                        var history = default(EntityStateHistoryInfo);
                        if (prediction != null)
                        {
                            prediction.ServerCaptureState(tick);
                            history = prediction.GetStateHistoryInfo();
                        }

                        ffiEntities[i] = new NetShiftCoreNative.FfiEntityStateHistoryInfo
                        {
                            EntityId = entityId,
                            DomainId = entity.DomainId,
                            Position = position,
                            Capacity = history.Capacity,
                            StateBufferPtr = history.StateBufferPtr,
                            Stride = history.Stride,
                            PrefabId = history.PrefabId,
                            OwnerId = history.OwnerId,
                            ControllerId = history.ControllerId,
                            SerializeKeyframeRaw = history.SerializeKeyframeRaw,
                            SerializeDeltaRaw = history.SerializeDeltaRaw,
                            // Computed inside ServerCaptureState above, one comparison per entity
                            // per tick. The packer uses it to skip every peer whose baseline
                            // already reflects this state, which is what makes a static world cost
                            // zero rather than ~10 bytes per entity per tick.
                            LastChangeTick = history.LastChangeTick
                        };
                    }
                }
            }

            // Desync gate (docs/NetShift_Replay_And_Desync_Gate_Plan.md, Phase C): hashes exactly
            // the entities and state the gather loop above just finished capturing. A no-op unless
            // a recorder is active, so this costs nothing on the common path.
            NoteStateHashForDesyncGate(tick, ffiEntities, allEntitiesCount);

                    NativeArray<uint> _flatDomainIds;
                    NativeArray<int2> _peerDomainOffsets;
                    NativeArray<uint> _flatDespawnIds;
                    NativeArray<int2> _peerDespawnOffsets;

                    using (StatShift.Measure(PhasePeerLists))
                    {
                    // 2. Build Observer Lists for Rust AOI
                    int totalObserversCount = 0;
                    for (int i = 0; i < peerCount; i++)
                    {
                        var peer = _cachedPeersList[i];
                        int obsCount = peer.ObserverEntityIds?.Count ?? 0;
                        totalObserversCount += (obsCount == 0) ? 1 : obsCount;
                    }

                    EnsureObserverArray(totalObserversCount);
                    
                    int observerWriteIndex = 0;
                    for (int i = 0; i < peerCount; i++)
                    {
                        var peer = _cachedPeersList[i];
                        _peerCloseRanges[i] = peer.AoiCloseRange;
                        _peerFarRanges[i] = peer.AoiFarRange;
                        int startOffset = observerWriteIndex;
                        int count = peer.ObserverEntityIds?.Count ?? 0;
                        
                        if (count > 0)
                        {
                            for (int obsIdx = 0; obsIdx < count; obsIdx++)
                            {
                                _flatObserverIds[observerWriteIndex] = peer.ObserverEntityIds[obsIdx];
                                observerWriteIndex++;
                            }
                        }
                        else
                        {
                            _flatObserverIds[observerWriteIndex] = 0; // Fallback
                            observerWriteIndex++;
                            count = 1;
                        }
                        
                        _peerObserverOffsets[i] = new int2(startOffset, count);
                    }

                    // 2b. Build Domain Observation Lists for Rust AOI
                    int totalDomainObservations = 0;
                    for (int i = 0; i < peerCount; i++)
                        totalDomainObservations += _cachedPeersList[i].ObservedDomainIds.Count;

                    if (totalDomainObservations < 1) totalDomainObservations = 1;
                    _flatDomainIds = new NativeArray<uint>(totalDomainObservations, Allocator.Temp);
                    _peerDomainOffsets = new NativeArray<int2>(peerCount, Allocator.Temp);
                    int domainOffset = 0;
                    for (int i = 0; i < peerCount; i++)
                    {
                        var domains = _cachedPeersList[i].ObservedDomainIds;
                        _peerDomainOffsets[i] = new int2(domainOffset, domains.Count);
                        for (int d = 0; d < domains.Count; d++)
                            _flatDomainIds[domainOffset + d] = domains[d];
                        domainOffset += domains.Count;
                    }

                    // 2b. Pack this tick's pending despawns per peer, same flat-array shape as domains.
                    //     Entries the peer has already acknowledged are dropped first; the rest are
                    //     stamped with the current tick on their first emission and then re-sent every
                    //     snapshot until acknowledged, because the snapshot channel is unreliable and a
                    //     single dropped despawn record is a permanent client-side ghost.
                    int totalDespawns = 0;
                    for (int i = 0; i < peerCount; i++)
                    {
                        var pendingPeer = _cachedPeersList[i];
                        var pending = pendingPeer.PendingDespawns;
                        if (!pending.IsCreated) continue;
                        for (int d = pending.Length - 1; d >= 0; d--)
                        {
                            var entry = pending[d];
                            if (entry.FirstEmittedTick != 0 &&
                                TickManager.IsOlderOrEqual(entry.FirstEmittedTick, pendingPeer.LastAcknowledgedSnapshotTick))
                            {
                                pending.RemoveAtSwapBack(d);
                            }
                        }
                        totalDespawns += pending.Length;
                    }

                    _flatDespawnIds = new NativeArray<uint>(totalDespawns > 0 ? totalDespawns : 1, Allocator.Temp);
                    _peerDespawnOffsets = new NativeArray<int2>(peerCount, Allocator.Temp);
                    int despawnOffset = 0;
                    for (int i = 0; i < peerCount; i++)
                    {
                        var pendingPeer = _cachedPeersList[i];
                        var pending = pendingPeer.PendingDespawns;
                        int start = despawnOffset;
                        if (pending.IsCreated)
                        {
                            for (int d = 0; d < pending.Length; d++)
                            {
                                var entry = pending[d];
                                if (entry.FirstEmittedTick == 0)
                                {
                                    entry.FirstEmittedTick = tick;
                                    pending[d] = entry;
                                }
                                _flatDespawnIds[despawnOffset++] = entry.EntityId;
                            }
                        }
                        _peerDespawnOffsets[i] = new int2(start, despawnOffset - start);
                    }
                    } // PhasePeerLists

                    // 3. Delegate to Rust FFI for Native AOI and Broadcasting
                    NativeArray<NetShiftCoreNative.FfiPeerInfo> ffiPeers;

                    unsafe
                    {
                        uint* visibleEntitiesBasePtr = (uint*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(_peerVisibleEntities);
                        int* visibleCountsBasePtr = (int*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(_peerVisibleCounts);
                        uint* obsPtr = (uint*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(_flatObserverIds);
                        uint* domainBasePtr = (uint*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(_flatDomainIds);
                        uint* despawnBasePtr = (uint*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(_flatDespawnIds);
                        uint* changesBasePtr = (uint*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(_peerVisibilityChanges);
                        int* changeCountsBasePtr = (int*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(_peerVisibilityChangeCounts);
                        int* discardedBasePtr = (int*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(_peerDiscardedCounts);
                        int visibilityChangeCapacity = maxVisibleEntitiesPerPeer * 2;

                        int snapshotByteBudget = SnapshotByteBudgetPerTick();

                        using (StatShift.Measure(PhaseMarshalPeers))
                        {
                        ffiPeers = new NativeArray<NetShiftCoreNative.FfiPeerInfo>(peerCount, Allocator.Temp);
                        for (int i = 0; i < peerCount; i++)
                        {
                            int startOffset = _peerObserverOffsets[i].x;
                            int obsCount = _peerObserverOffsets[i].y;

                            ffiPeers[i] = new NetShiftCoreNative.FfiPeerInfo
                            {
                                ConnectionId = _connectionIdsArray[i],
                                BaseTick = _baseTicksArray[i],
                                CloseRange = _peerCloseRanges[i],
                                FarRange = _peerFarRanges[i],
                                ObserverCount = obsCount,
                                ObservedDomainCount = _peerDomainOffsets[i].y,
                                ObserverEntitiesPtr = obsPtr + startOffset,
                                ObservedDomainsPtr = domainBasePtr + _peerDomainOffsets[i].x,
                                VisibleOutCapacity = maxVisibleEntitiesPerPeer,
                                LastExecutedInputTick = _cachedPeersList[i].LastExecutedInputTick,
                                VisibleOutPtr = visibleEntitiesBasePtr + (i * maxVisibleEntitiesPerPeer),
                                VisibleOutCount = visibleCountsBasePtr + i,
                                DespawnIdsPtr = despawnBasePtr + _peerDespawnOffsets[i].x,
                                DespawnCount = _peerDespawnOffsets[i].y,
                                VisibilityChangesCapacity = visibilityChangeCapacity,
                                VisibilityChangesPtr = changesBasePtr + (i * visibilityChangeCapacity),
                                VisibilityChangesCount = changeCountsBasePtr + i,
                                SnapshotByteBudget = snapshotByteBudget,
                                DiscardedOutPtr = discardedBasePtr + i
                            };
                            // BroadcastSnapshotsFiltered writes this, but ComputeAoi does not, and a
                            // peer whose pack is skipped (null visible pointers, or an FFI failure
                            // before the second dispatch) would otherwise be read against last
                            // tick's count.
                            _peerVisibilityChangeCounts[i] = 0;
                            // Seeded rather than cleared, and for two reasons. Slot i belongs to a
                            // DIFFERENT peer as soon as the connection list changes, so a dispatch
                            // that fails or returns early would otherwise report the previous
                            // occupant's truncation as this peer's. And a sentinel a healthy
                            // ComputeAoi cannot produce is what makes "the native side never wrote
                            // this" a reportable condition instead of a plausible zero.
                            _peerDiscardedCounts[i] = DiscardedUnwritten;
                            if (_connectionIdsArray[i] == _server.LocalConnectionId)
                            {
                                _server.HostAckHistory[tick % 1024] = _cachedPeersList[i].LastExecutedInputTick;
                            }
                        }
                        } // PhaseMarshalPeers

                        var (validWorldBoundsMin, validWorldBoundsMax) = GetValidatedWorldBounds();
                        ResolveRateLadder(out uint tierCount, out uint tierInterval0, out uint tierInterval1,
                                          out uint tierInterval2, out float tierSplit0, out float tierSplit1,
                                          out float tierSplit2);
                        var payload = new NetShiftCoreNative.BroadcastSnapshotsPayload
                        {
                            CurrentTick = tick,
                            TierCount = tierCount,
                            TierInterval0 = tierInterval0,
                            TierInterval1 = tierInterval1,
                            TierInterval2 = tierInterval2,
                            TierSplit0 = tierSplit0,
                            TierSplit1 = tierSplit1,
                            TierSplit2 = tierSplit2,
                            AoiHysteresis = _server.ServerConfig.AoiHysteresis,
                            MaxVisibleEntitiesPerPeer = maxVisibleEntitiesPerPeer,
                            UseOctree = useOctree ? (byte)1 : (byte)0,
                            PeerCount = peerCount,
                            PeersPtr = (NetShiftCoreNative.FfiPeerInfo*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(ffiPeers),
                            EntityCount = allEntitiesCount,
                            EntitiesPtr = (NetShiftCoreNative.FfiEntityStateHistoryInfo*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(ffiEntities),
                            MaxFragmentChunkSize = _server.ServerConfig.MaxFragmentChunkSize,
                            WorldBoundsMin = validWorldBoundsMin,
                            WorldBoundsMax = validWorldBoundsMax
                        };

                        int ffiResult = 0;
                        try
                        {
                            // 1. Dispatch Spatial AOI Query (Fills _peerVisibleEntities)
                            using (StatShift.Measure(PhaseAoiQuery))
                            {
                                ffiResult = NetShiftCoreNative.SafeDispatch(
                                    _server.NativeContext,
                                    NetShiftCoreNative.FfiCommandType.ComputeAoi,
                                    &payload,
                                    sizeof(NetShiftCoreNative.BroadcastSnapshotsPayload),
                                    "ComputeAoi"
                                );
                            }

                            if (ffiResult >= 0 && _server.AoiLogicFilter != null)
                            {
                                // 2. Execute Custom C# Logic Filter
                                using (StatShift.Measure(PhaseAoiFilter))
                                {
                                    var filterDependency = _server.AoiLogicFilter.ScheduleAoiFilterJob(
                                        tick,
                                        peerCount,
                                        maxVisibleEntitiesPerPeer,
                                        _peerVisibleEntities,
                                        _peerVisibleCounts,
                                        default
                                    );

                                    // TODO/WARNING: Calling .Complete() here synchronously blocks the Unity Main Thread
                                    // until the job finishes, negating parallelization benefits. A future architectural
                                    // optimization should decouple the network send phase (BroadcastSnapshotsFiltered)
                                    // to run in LateUpdate or via a job completion callback.
                                    filterDependency.Complete();
                                }
                            }

                            // 3. Dispatch Filtered Broadcast (Reads _peerVisibleEntities and sends)
                            if (ffiResult >= 0)
                            {
                                using (StatShift.Measure(PhasePack))
                                {
                                    ffiResult = NetShiftCoreNative.SafeDispatch(
                                        _server.NativeContext,
                                        NetShiftCoreNative.FfiCommandType.BroadcastSnapshotsFiltered,
                                        &payload,
                                        sizeof(NetShiftCoreNative.BroadcastSnapshotsPayload),
                                        "BroadcastSnapshotsFiltered"
                                    );
                                }
                            }
                        }
                        catch (System.Exception ex)
                        {
                            UnityEngine.Debug.LogError($"[FFI] Native exception during BroadcastSnapshots: {ex.Message}");
                            ffiResult = -1;
                        }

                        if (ffiResult < 0)
                        {
#if UNITY_EDITOR
                            if (UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode)
                            {
                                UnityEngine.Debug.LogError("[FFI] Broadcast failed, skipping output processing.");
                            }
#else
                            UnityEngine.Debug.LogError("[FFI] Broadcast failed, skipping output processing.");
#endif
                            ffiPeers.Dispose();
                            ffiEntities.Dispose();
                            return;
                        }
                    }
                    ffiPeers.Dispose();
                    ffiEntities.Dispose();



                    using (StatShift.Measure(PhaseVisibilityDiff))
                    {
                    // AOI backpressure: entities the native query found for a peer and then threw
                    // away because they did not fit under MaxVisibleEntitiesPerPeer. Written by
                    // ComputeAoi through FfiPeerInfo.DiscardedOutPtr — until that pointer existed
                    // this sum was structurally zero and everything below it was unreachable code.
                    //
                    // Worth a warning rather than only a metric because the failure is invisible
                    // from the game's side: the visibility diff is built from the truncated set, so
                    // a discarded entity is reported to the client as an EXIT and its replica is
                    // despawned. What an integrator sees is distant entities popping in and out,
                    // which reads as an art or streaming problem rather than a server cap.
                    int totalDiscarded = 0;
                    int worstPeerDiscarded = 0;
                    int unwrittenPeers = 0;
                    for (int i = 0; i < peerCount; i++)
                    {
                        int discarded = _peerDiscardedCounts[i];
                        if (discarded == DiscardedUnwritten)
                        {
                            unwrittenPeers++;
                            continue;
                        }
                        totalDiscarded += discarded;
                        if (discarded > worstPeerDiscarded) worstPeerDiscarded = discarded;
                    }

                    // The sentinel earning its keep. ComputeAoi writes this slot for every peer it
                    // processes, so a survivor means the native side did not report at all - a DLL
                    // predating the field, or an AOI path that returned before its output loop. The
                    // number below is then an undercount, and saying so is the whole point: a
                    // silent zero here is the defect this metric spent its life being.
                    if (unwrittenPeers > 0 && !_discardedUnwrittenReported)
                    {
                        _discardedUnwrittenReported = true;
                        LogShift.LogError(
                            $"[AOI Backpressure] ComputeAoi left the discard count unwritten for {unwrittenPeers} of " +
                            $"{peerCount} peer(s), so netshift_server_aoi_backpressure_truncated_count is an " +
                            "undercount and may read 0 on a server that is truncating. The usual cause is a native " +
                            "library older than the FfiPeerInfo.DiscardedOutPtr field - rebuild netshift_core and " +
                            "re-deploy Assets/Plugins/netshift_core.dll. Reported once per broadcaster.");
                    }

                    if (totalDiscarded > 0)
                    {
                        StatShift.RecordCounter("netshift_server_aoi_backpressure_truncated_count", totalDiscarded);

                        if (totalDiscarded > _backpressurePeakSinceLog) _backpressurePeakSinceLog = totalDiscarded;
                        // Unsigned subtraction, so this stays correct across a tick counter wrap.
                        if (!_backpressureEverLogged || tick - _lastBackpressureLogTick >= BackpressureLogIntervalTicks)
                        {
                            LogShift.LogWarning(
                                $"[AOI Backpressure] {totalDiscarded} entities dropped this tick across {peerCount} peer(s); " +
                                $"worst single peer {worstPeerDiscarded}, peak {_backpressurePeakSinceLog} since the previous " +
                                $"such warning. They exceeded ServerConfig.MaxVisibleEntitiesPerPeer = {maxVisibleEntitiesPerPeer}. " +
                                $"The FURTHEST candidates are the ones dropped, and a dropped entity leaves the peer's view - so " +
                                $"affected clients despawn those replicas and respawn them when they fit again. Raise the limit, " +
                                $"or reduce AoiFarRange so fewer candidates compete for it. " +
                                $"Further warnings are suppressed for {BackpressureLogIntervalTicks} ticks.");
                            _lastBackpressureLogTick = tick;
                            _backpressureEverLogged = true;
                            _backpressurePeakSinceLog = 0;
                        }
                    }

                    // Fold the native enter/exit list into each peer's pending-despawn queue.
                    //
                    // The diff itself is no longer computed here. The native packer keeps a
                    // per-(peer, entity) record for per-entity baselines, and an entity entering or
                    // leaving that table IS the transition — see
                    // NetShiftCore/src/core/replication.rs. What arrives is one packed uint per
                    // CHANGE: a bare id entered, `id | AoiVisibility.LodBit` exited. In a settled
                    // world the list is empty and this loop does nothing, where the merge-walk it
                    // replaces paid a full pass per peer to hash the visible set and discover the
                    // same thing.
                    int changeCapacity = maxVisibleEntitiesPerPeer * 2;
                    for (int i = 0; i < peerCount; i++)
                    {
                        int changeCount = _peerVisibilityChangeCounts[i];
                        if (changeCount <= 0) continue;

                        var peer = _cachedPeersList[i];
                        int changeOffset = i * changeCapacity;

                        for (int c = 0; c < changeCount; c++)
                        {
                            uint packed = _peerVisibilityChanges[changeOffset + c];
                            uint id = packed & AoiVisibility.IdMask;
                            if (id == 0 || id == AoiVisibility.EmptySlot) continue;

                            if ((packed & AoiVisibility.LodBit) != 0)
                            {
                                // Exited. Covers destroyed entities too: an unregistered entity
                                // drops out of the AOI result, so it surfaces here exactly like an
                                // out-of-range one.
                                QueueDespawn(peer, id);
                            }
                            else
                            {
                                // Entered. No explicit spawn is needed — the client instantiates
                                // from the keyframe record in the snapshot itself, and a re-entrant
                                // entity gets one because per-entity baselines resolve to "none"
                                // for it. But a despawn still queued from an earlier exit must be
                                // cancelled, or it would tear down what that keyframe just built.
                                CancelDespawn(peer, id);
                            }
                        }

                        // PreviousVisibleEntities is no longer an input to anything — the native
                        // table is — but WasEntityVisible/VisibleEntityCount are the only managed
                        // window onto a visibility set that native code produces, and several tests
                        // use them as their vacuity guard. Rebuilding it only on a tick that
                        // reported a change keeps it exact at O(visible) on those ticks and free on
                        // the rest.
                        var prev = peer.PreviousVisibleEntities;
                        if (!prev.IsCreated) continue;
                        prev.Clear();
                        int vCount = _peerVisibleCounts[i];
                        int offset = i * maxVisibleEntitiesPerPeer;
                        for (int v = 0; v < vCount; v++)
                        {
                            uint rawId = _peerVisibleEntities[offset + v];
                            uint visibleId = rawId & AoiVisibility.IdMask;
                            if (visibleId != 0 && visibleId != AoiVisibility.EmptySlot)
                            {
                                prev.Add(visibleId);
                            }
                        }
                    }
                    } // PhaseVisibilityDiff
        }

    }
}
