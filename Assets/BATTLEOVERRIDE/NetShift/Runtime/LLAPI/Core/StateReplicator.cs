// [NetShift LLAPI]
using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI;

using System;
using Unity.Collections;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    public sealed class StateReplicator : IDisposable
    {
        /// <summary>
        /// The part of a keyframe spawn header that is NOT the varint prefab index: owner u64 and
        /// controller u64. Mirrors SPAWN_HEADER_FIXED_BYTES in
        /// NetShiftCore/src/core/broadcaster.rs; the two have to move together.
        /// </summary>
        private const int SpawnHeaderFixedBytes = 8 + 8;

        /// <summary>
        /// Bytes of the 24-byte snapshot payload header left after the record count and the ack
        /// hint have been read. Mirrors SNAPSHOT_HEADER_BYTES / SNAPSHOT_ACK_HINT_OFFSET in
        /// NetShiftCore/src/core/broadcaster.rs; all three have to move together.
        /// </summary>
        private const int SnapshotHeaderPaddingBytes = 24 - 4 - 4;

        /// <summary>
        /// The record header's update_type byte. Mirrors the UPDATE_TYPE_* constants in
        /// NetShiftCore/src/core/broadcaster.rs.
        ///
        /// <para><see cref="UpdateTypeDelta"/> and <see cref="UpdateTypeDeltaAgainstAck"/> decode
        /// identically once the baseline tick is known; they differ only in where that tick comes
        /// from. The first names it, as a LEB128 age ahead of its state payload. The second does
        /// not, because its baseline IS the frame the packet's ack hint names — which is the case
        /// for every entity the server sends every tick, i.e. the close-range majority.</para>
        /// </summary>
        private const byte UpdateTypeDelta = 0;
        private const byte UpdateTypeSpawn = 1;
        private const byte UpdateTypeDespawn = 2;
        private const byte UpdateTypeDeltaAgainstAck = 3;

        public uint LastSnapshotTick { get; set; }

        /// <summary>
        /// Whether this client is asking the server to drop its per-entity baselines and send
        /// keyframes, because a delta named a baseline it no longer holds.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>A separate flag because this used to be signalled by setting
        /// <see cref="LastSnapshotTick"/> to 0, and those are two different facts.</b>
        /// <c>LastSnapshotTick</c> means "the newest tick I have applied", and it is also what
        /// <c>NetShiftClient.GetAckFrame</c> puts on the wire, where 0 is read by
        /// <c>NetShiftServer.ApplySnapshotAck</c> as "drop my baseline". Overloading one field with
        /// both meanings made requesting keyframes silently disable the reordering guard: the
        /// <c>isLate</c> test is <c>LastSnapshotTick != 0 &amp;&amp; ...</c>, so with the field
        /// zeroed the very next snapshot to arrive — however old — was classified as not-late,
        /// applied as though it were the newest, and written straight into
        /// <c>LastSnapshotTick</c>.
        /// </para>
        /// <para>
        /// The visible symptom is a remote entity jumping backwards, which is what
        /// <c>ReplicatedScenarioTests.RemoteInterpolation_NeverMovesBackwards_UnderJitter</c>
        /// reports as "a snapshot older than the one already rendered was applied". It needs a
        /// keyframe request and a reordered packet to coincide, so it took a change in handshake
        /// timing to make it reproduce — but nothing about it was ever specific to that change.
        /// </para>
        /// <para>
        /// Zeroing <c>LastSnapshotTick</c> is still correct in one place: arriving at a NEW
        /// authority, where the tick timeline itself is unrelated and "newest seen" genuinely has no
        /// meaning any more. See <c>NetShiftClient.DropReplicatedWorld</c>.
        /// </para>
        /// </remarks>
        public bool NeedsKeyframes { get; private set; }

        /// <summary>
        /// The snapshot tick to acknowledge on the wire, which is 0 while
        /// <see cref="NeedsKeyframes"/> is set.
        /// </summary>
        /// <remarks>
        /// One property because there are TWO ack routes -- the envelope ack frame and
        /// <c>InputBatchMessage.LastSnapshotTick</c> -- and them disagreeing is a defect this
        /// codebase has already fixed once. Both now read this, so they cannot drift: splitting
        /// "newest tick" from "send me keyframes" would otherwise have needed the same conditional
        /// written correctly in two places.
        /// </remarks>
        public uint AckTick => NeedsKeyframes ? 0u : LastSnapshotTick;

        /// <summary>
        /// Snapshots applied after a newer one had already arrived, i.e. reordering the client
        /// absorbed rather than dropped.
        ///
        /// Exposed because "the client blended on the server's lattice" is only meaningful evidence
        /// if reordering actually happened during the measurement - otherwise a run where the link
        /// behaved proves nothing about a run where it does not. See
        /// <c>RemoteInterpolation_StaysOnTheServersLattice_UnderJitter</c>.
        /// </summary>
        public int LateSnapshotsApplied { get; private set; }

        /// <summary>Snapshots that arrived too late, or too duplicated, to be worth applying.</summary>
        public int LateSnapshotsDiscarded { get; private set; }

        private NetShiftClient _client;

        // One report per replicator, not per packet: a client with no Prefabs registry hits this on
        // every spawn record of every snapshot.
        private bool _warnedMissingPrefabRegistry;

        // A circular array storing the last 32 applied snapshot ticks.
        // Value 32 is chosen as a power-of-two capacity that covers ~1.0 to 1.6 seconds of snapshot
        // history at typical snapshot rates (e.g. 20-30Hz). This provides sufficient room for baseline
        // tick verification under high network jitter and packet loss, without excess memory overhead.
        private readonly uint[] _appliedSnapshotTicks = new uint[32];
        private int _appliedSnapshotTicksCount = 0;
        private int _appliedSnapshotTicksWriteIndex = 0;
        private NativeList<byte> _tempBuffer;

        public StateReplicator(NetShiftClient client)
        {
            _client = client;
            _tempBuffer = new NativeList<byte>(1024 * 64, Allocator.Persistent);
        }

        /// <summary>
        /// How far behind <see cref="LastSnapshotTick"/> a reordered snapshot may still be applied.
        ///
        /// Matches the depth of <see cref="_appliedSnapshotTicks"/> on purpose: that array is the
        /// set of ticks whose state the client actually holds, so it is also the window in which a
        /// late snapshot can still be recognised as a duplicate. A snapshot older than that
        /// describes an instant the render clock passed long ago and every buffer has since
        /// overwritten, so applying it would be work with no reader.
        /// </summary>
        private const int LateSnapshotWindowTicks = 32;

        /// <summary>
        /// Whether the client holds the state for this tick, i.e. whether a snapshot stamped with it
        /// has already been applied.
        ///
        /// <para>This ring was write-only for a while. The packet-level "is this delta's baseline in
        /// my history?" gate that used to read it went away with per-entity baselines, and nothing
        /// replaced the reader - so an array was being maintained every packet for nobody. The
        /// duplicate check below is its reader again, and it is the same question the old gate
        /// asked: does the client already hold that tick?</para>
        /// </summary>
        private bool HasApplied(uint tick)
        {
            for (int h = 0; h < _appliedSnapshotTicksCount; h++)
            {
                if (_appliedSnapshotTicks[h] == tick) return true;
            }
            return false;
        }

        /// <summary>
        /// Opens a bit reader over exactly the remainder of the current entity's payload.
        ///
        /// The window is the whole point: a bit-packed payload ends mid-byte, so the codec cannot
        /// tell "my record is finished" from "keep reading" by position alone. Bounding it to
        /// [current, payloadEnd) makes an over-reading codec run off the end of its own record -
        /// where the reader reports IsFailed and returns zeroes - instead of decoding the next
        /// entity's header as field data.
        /// </summary>
        private unsafe NetShiftBitReader WindowPayload(int fromByte, int payloadEnd)
        {
            byte* basePtr = (byte*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(_tempBuffer.AsArray());
            return new NetShiftBitReader(basePtr + fromByte, payloadEnd - fromByte);
        }

        /// <summary>
        /// Applies a snapshot. Returns true if it was applied, false if it was discarded (a
        /// duplicate, reordered past the point of use, or a delta whose baseline the client no
        /// longer holds). Callers must not publish the snapshot's ack tick for reconciliation when
        /// this returns false.
        ///
        /// <para><b>A snapshot older than the newest one seen is not automatically useless.</b> The
        /// remote interpolator deliberately renders <c>RenderDelayBehindSnapshotTicks</c> behind the
        /// newest snapshot precisely so that reordering has somewhere to land, and every layer below
        /// this one is already indexed by tick rather than by arrival order:
        /// <c>NetShiftPredictedBehaviour.ClientReconcile</c> writes <c>_serverStateBuffer[tick %
        /// BUFFER_SIZE]</c> and only advances its notion of "newest" when the tick actually is
        /// newer, and <c>NetShiftClient.CommitSnapshotAck</c> is newness-gated too. Discarding a
        /// reordered snapshot here therefore threw away a datum the client had already paid for AND
        /// punched a hole in the interpolator's control-point lattice - a hole the server, whose
        /// hitbox history holds every tick, does not have. The client then splines across the gap on
        /// a wider lattice than the one the server rewinds on, which is exactly the divergence the
        /// "control-point stride" section of <c>HitboxTimeline::get_interpolated_state</c> says must
        /// not happen. <c>NetShiftCore/examples/lattice_divergence.rs</c> measures what that costs:
        /// at a throttled stride and a velocity discontinuity it reaches a player capsule's
        /// width.</para>
        ///
        /// <para><b>A late snapshot contributes state, never membership.</b> Its view of which
        /// entities exist is stale by definition and a newer packet has already delivered the
        /// authoritative one, so spawns and despawns are ignored on this path: replaying a stale
        /// spawn after a newer packet despawned that entity would resurrect it. State is the only
        /// thing a late packet carries that the newest one does not.</para>
        /// </summary>
        public bool HandleStateSnapshot(ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            _client.Stats.ReconciliationsThisTick++;


            _tempBuffer.ResizeUninitialized(payload.Count);
            NativeArray<byte>.Copy(payload.Array, payload.Offset, _tempBuffer.AsArray(), 0, payload.Count);
            var reader = new DataStreamReader(_tempBuffer.AsArray());

            // Reordered rather than new. Still worth applying while the interpolator's control
            // points can reach it - see the doc comment.
            //
            // LastSnapshotTick == 0 now means only one thing: no snapshot has been applied yet, so
            // there is nothing for this one to be late against. It USED to double as the "keyframes
            // please" sentinel, which meant a keyframe request switched this guard off and let the
            // next reordered packet through as though it were current - see NeedsKeyframes.
            bool isLate = LastSnapshotTick != 0 && !TickManager.IsNewer(tick, LastSnapshotTick);
            if (isLate)
                {
                    if (HasApplied(tick))
                    {
                        // A genuine duplicate. Silent: retransmits and fragment reassembly make this
                        // ordinary traffic, not a fault worth a line per occurrence.
                        LateSnapshotsDiscarded++;
                        return false;
                    }

                    // Unchecked so a tick counter wrap subtracts correctly rather than producing a
                    // huge positive and rejecting every snapshot after the wrap.
                    if (unchecked(LastSnapshotTick - tick) > LateSnapshotWindowTicks)
                    {
                        LateSnapshotsDiscarded++;
                        LogShift.LogWarning($"[StateReplicator] Snapshot tick {tick} arrived more than {LateSnapshotWindowTicks} ticks late (newest is {LastSnapshotTick}). Discarding.");
                        return false;
                    }
                }

                // The packet-level "is this delta's baseline in my history?" gate used to sit here
                // and discard the whole snapshot on a miss. There is no packet-level baseline any
                // more: a peer having exactly one was the defect per-entity baselines removed, and
                // each delta record now names the age of its own. The equivalent test is per record
                // and lives on the entity's own state ring - see the delta branch below.

                if (isLate) LateSnapshotsApplied++;
                else LastSnapshotTick = tick;
                bool needsKeyframe = false;

                _appliedSnapshotTicks[_appliedSnapshotTicksWriteIndex] = tick;
                _appliedSnapshotTicksWriteIndex = (_appliedSnapshotTicksWriteIndex + 1) % 32;
                if (_appliedSnapshotTicksCount < 32) _appliedSnapshotTicksCount++;

                // The snapshot payload header: the record count, the ack hint, then the padding
                // that puts the first record's state payload on a 16-byte boundary. Mirrors
                // SNAPSHOT_HEADER_BYTES in NetShiftCore/src/core/broadcaster.rs - the two have to
                // move together.
                //
                // The hint is the newest snapshot tick the SERVER believes this client has
                // acknowledged, which is not something the client can derive locally: its own
                // newest applied tick runs ahead of what the server has heard back.
                //
                // It is a hint and nothing more. Exactly one record type reads it - the one that
                // says "my baseline is that frame" - so it never overrides a baseline a record
                // named for itself, and no packet-level decision is taken on it. That distinction
                // is the whole reason a packet-level base tick is admissible here again: the field
                // this replaces was consulted for EVERY record regardless of whether the entity
                // had been in that frame, which is what made a throttled entity's settled fields
                // revert to whatever its ring slot happened to hold.
                int entityCount = reader.ReadInt();
                uint ackHint = reader.ReadUInt();
                for (int p = 0; p < SnapshotHeaderPaddingBytes; p++) reader.ReadByte();

                // Track which entities were received this tick for despawn tracking (if needed as fallback)
                // However, with explicit UpdateType == 2, we just process despawns directly.

                for (int i = 0; i < entityCount; i++)
                {
                    // The per-entity header is uint + byte + int = 9 bytes. This guard asked for 5,
                    // so a packet truncated mid-header fell through into ReadInt() reading past the
                    // end instead of breaking cleanly.
                    if (reader.GetBytesRead() + 9 > reader.Length)
                    {
                        break;
                    }

                    uint entityId = reader.ReadUInt();
                    byte updateType = reader.ReadByte();
                    int payloadLength = reader.ReadInt();

                    // payloadLength is transmitted per entity precisely so the parser can resynchronise
                    // on the record boundary. Until now it was only honoured on the two paths that
                    // SKIP an entity; on the paths that decode one, the reader advanced by whatever the
                    // codec happened to consume. One byte of disagreement between writer and reader and
                    // the next iteration parses payload bytes as an entity header, cascading garbage
                    // into arbitrary entities for the rest of the packet.
                    //
                    // Capturing the boundary here and forcing the position after every entity makes a
                    // codec bug corrupt one entity instead of all of them. It is also a hard
                    // prerequisite for bit-packing: a bit-packed payload flushes to a byte boundary and
                    // leaves 0-7 bits no codec will consume, which turns this from the exceptional case
                    // into the normal one. SeekSet resets the bit index and bit buffer, which is exactly
                    // the reset a bit reader needs at a record boundary.
                    int payloadStart = reader.GetBytesRead();

                    // Bounded against the bytes REMAINING rather than by forming payloadEnd and
                    // comparing that, because forming it first is where the check leaked: a record
                    // claiming int.MaxValue makes payloadStart + payloadLength overflow to roughly
                    // -2^31, which is neither a negative payloadLength nor an end past Length, so
                    // both halves passed and the record was trusted. SeekSet then accepted the
                    // negative position - it only rejects pos > Length - and the NEXT record header
                    // read from basePtr - 2^31. Measured, not reasoned: restoring the old form and
                    // running RecordClaimingOversizedPayload_StopsTheWalk segfaults the editor.
                    // That is a remote crash - the bytes come off the wire - and it survived because
                    // it needs a record AFTER the corrupt one, which no fixture built until now.
                    // reader.Length - payloadStart cannot itself overflow: the 9-byte guard above
                    // leaves payloadStart in [0, Length].
                    if (payloadLength < 0 || payloadLength > reader.Length - payloadStart)
                    {
                        break;
                    }

                    int payloadEnd = payloadStart + payloadLength;

                    if (updateType == UpdateTypeDespawn)
                    {
                        // Membership, so not from a late packet - see the doc comment. A newer
                        // packet has already delivered the authoritative view of who exists.
                        if (!isLate && _client.NetShiftEntities.TryGet(entityId, out var despawnEntity))
                        {
                            despawnEntity.ClientDespawn();
                        }
                        reader.SeekSet(payloadEnd);
                        continue;
                    }

                    if (payloadLength > 0)
                    {
                        if (updateType == UpdateTypeSpawn)
                        {
                            // The spawn header the native broadcaster writes: the prefab's manifest
                            // index as a LEB128 varint, then owner u64 and controller u64 - see
                            // SPAWN_HEADER_FIXED_BYTES in NetShiftCore/src/core/broadcaster.rs. The
                            // index is 1 byte for the first 127 prefabs and 2 up to 16,383, so the
                            // header is NOT a fixed width and a reader that assumed one would shift
                            // the owner, the controller AND the state window that follows - for
                            // every keyframe record in the packet.
                            //
                            // The varint bound is the RECORD, not the packet: TryReadVarInt stops
                            // at the end of the buffer, which on a truncated or corrupt record would
                            // let it run into the next entity's bytes. Checking the fixed remainder
                            // fits inside this record before consuming it keeps the damage to one
                            // entity, and the unconditional SeekSet below resynchronises.
                            if (!MessageHeader.TryReadVarInt(ref reader, out uint prefabId) ||
                                reader.GetBytesRead() + SpawnHeaderFixedBytes > payloadEnd)
                            {
                                reader.SeekSet(payloadEnd);
                                continue;
                            }

                            ulong ownerId = reader.ReadULong();
                            ulong controllerId = reader.ReadULong();

                            // `isLate` gates CREATION only: an entity a newer packet has already
                            // created still takes this record's state below, which is the whole
                            // reason for applying a reordered snapshot at all.
                            if (!_client.NetShiftEntities.TryGet(entityId, out var entity) && !isLate)
                            {
                                // NetShiftClient.Initialize deliberately only WARNS about a null
                                // Prefabs registry ("replicated spawn requests will fail"), so honour
                                // that contract instead of dereferencing it. Throwing here sent an
                                // NRE out through MessageRouter, which suppresses repeat exceptions
                                // per message type - so one missing registry silently discarded the
                                // remainder of every snapshot packet, not just the spawn it could
                                // not service, and said so exactly once.
                                if (_client.Prefabs == null)
                                {
                                    if (!_warnedMissingPrefabRegistry)
                                    {
                                        _warnedMissingPrefabRegistry = true;
                                        LogShift.LogWarning("[StateReplicator] Cannot spawn replicated entity: the client has no Prefabs registry. Spawns will be skipped; further occurrences suppressed.");
                                    }
                                }
                                else
                                {
                                    entity = _client.Prefabs.GetPooled(prefabId);
                                    if (entity != null)
                                    {
                                        entity.transform.position = UnityEngine.Vector3.zero;
                                        entity.transform.rotation = UnityEngine.Quaternion.identity;
                                        entity.OwnerId = ownerId;

                                        entity.ClientInitialize(_client, entityId, controllerId);
                                    }
                                }
                            }

                            if (entity != null && entity.EntityPrediction != null)
                            {
                                // Windowed from after the spawn header, which the outer reader
                                // above consumed byte-aligned, to the end of this record.
                                var stateReader = WindowPayload(reader.GetBytesRead(), payloadEnd);
                                entity.EntityPrediction.ClientReconcileKeyframe(ref stateReader, tick, ackFrame, _client.Tick.CurrentTick);
                            }
                            // No else-skip: the unconditional resync below lands on the record
                            // boundary whether the entity decoded, partially decoded, or was ignored.
                            // The hand-rolled skip this replaces had to know the spawn header's
                            // width, so it silently mis-skipped whenever that changed - which it has
                            // twice since, from 2+8+8 to 4+8+8 and now to varint+8+8, a width that
                            // is not even the same for every record.
                        }
                        else if (updateType == UpdateTypeDelta || updateType == UpdateTypeDeltaAgainstAck)
                        {
                            // Both delta types decode the same way once the baseline tick is known.
                            // All that differs is where the record says that tick comes from, and
                            // the baseline is PER RECORD either way: two entities in one snapshot
                            // routinely have different ones - one sent every tick, one throttled to
                            // far-range LOD - and encoding both against a single packet-level base
                            // tick is exactly what made the throttled one's settled fields revert to
                            // its spawn state.
                            uint baseTick;
                            if (updateType == UpdateTypeDeltaAgainstAck)
                            {
                                // No baseline field at all: the record's baseline is the frame the
                                // header's ack hint names. That is only ever emitted for an entity
                                // that WAS sent in that frame, so this is the record stating its own
                                // baseline in one byte of update_type rather than in a varint - not
                                // the packet dictating a baseline to it.
                                //
                                // A hint outside (0, tick) cannot name a frame this client could be
                                // holding, so the record is left unapplied rather than decoded
                                // against a slot chosen by arithmetic on a bad number.
                                if (ackHint == 0 || ackHint >= tick)
                                {
                                    reader.SeekSet(payloadEnd);
                                    continue;
                                }
                                baseTick = ackHint;
                            }
                            else
                            {
                                // The AGE of the baseline as a LEB128 varint - the same encoding,
                                // and the same "counted inside payloadLength", as the keyframe spawn
                                // header above. Age rather than an absolute tick because it is then
                                // almost always one byte: 127 ticks is 2.1 s at 60 Hz.
                                if (!MessageHeader.TryReadVarInt(ref reader, out uint baselineAge) ||
                                    baselineAge == 0 || baselineAge > tick)
                                {
                                    reader.SeekSet(payloadEnd);
                                    continue;
                                }
                                baseTick = tick - baselineAge;
                            }

                            if (_client.NetShiftEntities.TryGet(entityId, out var entity) && entity.EntityPrediction != null)
                            {
                                // Windowed from after the varint to the end of this record.
                                var stateReader = WindowPayload(reader.GetBytesRead(), payloadEnd);
                                if (!entity.EntityPrediction.ClientReconcileDelta(ref stateReader, baseTick, tick, ackFrame, _client.Tick.CurrentTick))
                                {
                                    // This client does not hold that entity's state at baseTick, so
                                    // there is nothing to decode against. The record is left
                                    // unapplied rather than decoded against whatever the ring slot
                                    // happens to hold - which is precisely the silent field
                                    // reversion this change exists to remove - and keyframes are
                                    // requested below.
                                    needsKeyframe = true;
                                }
                            }
                        }
                    }

                    // Unconditional: this is the invariant the loop depends on, not error handling.
                    reader.SeekSet(payloadEnd);
                }

                // A late packet's undecodable delta says nothing about the LIVE stream: the newest
                // snapshot is still current and its baseline chain is intact. Demanding a full
                // keyframe on the strength of a packet that is already stale would turn ordinary
                // reordering into a bandwidth spike, and would do it most often on exactly the
                // links that reorder most.
                if (needsKeyframe && !isLate)
                {
                    // Everything that DID decode has been applied; only the acknowledgement is
                    // withheld. 0 is what NetShiftServer.ApplySnapshotAck reads as "drop my
                    // baseline", after which every per-entity baseline resolves to "none" and the
                    // next snapshot is keyframes throughout. Both ack routes carry this number -
                    // see NetShiftClient.GetAckFrame.
                    LogShift.LogWarning($"[StateReplicator] Snapshot {tick} carried a delta whose baseline this client no longer holds. Requesting keyframes.");
                    NeedsKeyframes = true;
                }
                else if (!isLate)
                {
                    // A current snapshot decoded with every baseline it named present, so whatever
                    // was missing has been resupplied and the request can stop. Cleared only on a
                    // non-late packet: a reordered one says nothing about whether the newest state
                    // is complete.
                    NeedsKeyframes = false;
                }

                return true;
            }

        public bool HandleStateSnapshotDelta(ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            return HandleStateSnapshot(payload, tick, ackFrame);
        }

        public void Dispose()
        {
            if (_tempBuffer.IsCreated)
                _tempBuffer.Dispose();
        }
    }
}
