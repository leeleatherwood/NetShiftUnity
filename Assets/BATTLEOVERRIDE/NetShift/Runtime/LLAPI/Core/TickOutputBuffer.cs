// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI;
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    /// <summary>
    /// Accumulates a tick's outgoing messages into one datagram per (connection, reliability) and
    /// flushes them to the transport.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This class owns buffers and flushing. It does not own the format.</b> Every byte of
    /// framing it emits comes from <c>netshift_wire_append</c> — envelope placement, the ack
    /// refresh, the sub-message header, the payload copy and the MTU arithmetic, all in one call
    /// per queued message.
    /// </para>
    /// <para>
    /// It used to write the format itself, in duplicate: a <c>WriteEnvelopeHeader</c>,
    /// <c>WriteSubMessage</c> and <c>WriteVarInt</c> for <c>NativeList</c> (broadcast) and a second
    /// set of all three for <c>NativeArray</c> (directed), plus its own <c>GetVarIntSize</c> and its
    /// own envelope-ack refresh — none of which were the copies in <c>MessageHeader</c>, which were
    /// themselves not the copies in the Rust crate. The two halves had already drifted: the directed
    /// path counted the envelope against the MTU and the broadcast path did not, so a large enough
    /// broadcast produced an over-MTU datagram. Both halves are one call now, so there is one rule.
    /// </para>
    /// <para>
    /// The two storage backends are gone with them. Broadcast and directed traffic are both
    /// MTU-bounded datagrams, so both live in fixed <see cref="CHUNK_SIZE"/> slots of the same
    /// array — the broadcast slot is simply the last one. That is what lets a single
    /// <see cref="Append"/> serve every caller.
    /// </para>
    /// </remarks>
    public sealed class TickOutputBuffer : IDisposable
    {
        private const int CHUNK_SIZE = 2048; // Max MTU is 1200, so 2048 is more than enough
        private const int MAX_MTU_SIZE = 1200;

        private readonly NetShiftPeer peer;
        private readonly int maxConnections;

        /// <summary>Slot index the broadcast datagram occupies: one past the last connection.</summary>
        private readonly int broadcastSlot;

        // One CHUNK_SIZE window per slot, per reliability. Slots 0..maxConnections-1 hold directed
        // datagrams; the last is the broadcast datagram.
        private NativeArray<byte> reliableBuffers;
        private NativeArray<byte> unreliableBuffers;
        private NativeArray<int> reliableLengths;
        private NativeArray<int> unreliableLengths;

        private NativeList<uint> activeReliableConnections;
        private NativeList<uint> activeUnreliableConnections;

        /// <summary>
        /// Which slot each connection's datagram is accumulating in, for this tick only.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>Connection ids are not slot indices, and treating them as such was a real defect.</b>
        /// This class used to index its slot arrays directly by connection id, with a bounds check
        /// of <c>connectionId &gt;= maxConnections</c>. That holds only while ids happen to be small
        /// and dense — which they are on a single transport, and are not on a
        /// <see cref="Transport.MultiplexTransport"/>, whose ids pack the backend index into the top
        /// 8 bits. The first connection accepted on backend 1 is id 16,777,216, so every directed
        /// message to it was rejected with "exceeds MaxConnections" and silently dropped: a
        /// multiplexed server could route traffic but could not answer anybody on a second backend.
        /// </para>
        /// <para>
        /// The bound that was actually wanted is on the <i>number</i> of connections addressed in a
        /// tick, not on the numeric value of their ids, and that is what this enforces.
        /// </para>
        /// <para>
        /// Per tick rather than per connection lifetime, because the lifecycle already is: a peer
        /// flushes and then clears every tick, so slots can be handed out with a bump allocator and
        /// released wholesale. That needs no disconnect hook — and a slot table that had to be told
        /// about disconnects would leak one per departed peer if anything ever forgot.
        /// </para>
        /// </remarks>
        private readonly Dictionary<uint, int> slotByConnection;

        /// <summary>Next unused directed slot this tick. Reset by <see cref="Clear"/>.</summary>
        private int nextSlot;

        /// <summary>
        /// Whether a slot's connection is already in the matching active list, so it is enqueued
        /// once per tick however many messages it takes.
        /// </summary>
        /// <remarks>
        /// Replaces a "was the datagram empty before this message" test, which read as equivalent
        /// and was not: a message that triggers a mid-tick flush empties the datagram, so the
        /// following retry looked like the first write and added an already-listed connection a
        /// second time. Harmless in effect — the duplicate flush finds zero bytes and returns — but
        /// the list stops meaning what it says, and the next thing to trust it would be wrong.
        /// </remarks>
        private readonly bool[] reliableListed;
        private readonly bool[] unreliableListed;

        private int broadcastMessageCount;
        private int directedMessageCount;

        public int BroadcastMessageCount => broadcastMessageCount;
        public int DirectedMessageCount => directedMessageCount;
        public int TotalMessageCount => broadcastMessageCount + directedMessageCount;

        public TickOutputBuffer(NetShiftPeer peer, int maxConnections)
        {
            this.peer = peer;
            this.maxConnections = maxConnections;
            broadcastSlot = maxConnections;

            int slots = maxConnections + 1;
            reliableBuffers = new NativeArray<byte>(slots * CHUNK_SIZE, Allocator.Persistent);
            unreliableBuffers = new NativeArray<byte>(slots * CHUNK_SIZE, Allocator.Persistent);
            reliableLengths = new NativeArray<int>(slots, Allocator.Persistent);
            unreliableLengths = new NativeArray<int>(slots, Allocator.Persistent);

            activeReliableConnections = new NativeList<uint>(64, Allocator.Persistent);
            activeUnreliableConnections = new NativeList<uint>(64, Allocator.Persistent);

            slotByConnection = new Dictionary<uint, int>(maxConnections);
            reliableListed = new bool[maxConnections];
            unreliableListed = new bool[maxConnections];
        }

        /// <summary>
        /// The slot this connection's datagram accumulates in this tick, allocating one on first
        /// use. Returns -1 when every slot is already spoken for.
        /// </summary>
        private int ResolveSlot(uint connectionId)
        {
            if (slotByConnection.TryGetValue(connectionId, out int existing)) return existing;

            if (nextSlot >= maxConnections)
            {
                peer.Logger.Error(
                    $"[TickOutputBuffer] No directed slot left for connection {connectionId}: " +
                    $"{maxConnections} distinct connections were already addressed this tick " +
                    "(MaxConnections). The message is dropped.");
                return -1;
            }

            int slot = nextSlot++;
            slotByConnection[connectionId] = slot;
            return slot;
        }

        public void QueueBroadcast(MessageType type, uint frame, uint ackFrame, ArraySegment<byte> payload, SendMode mode)
        {
            bool reliable = IsReliable(mode);
            var outcome = Append(broadcastSlot, reliable, type, frame, ackFrame, payload);
            if (outcome == AppendOutcome.NeedsFlush)
            {
                // Full: flush what is queued and retry into an empty datagram. The retry cannot
                // report NeedsFlush again - an empty datagram either fits the message or is told
                // TooLarge, which Append has already logged.
                FlushBroadcastInternal(reliable ? SendMode.Reliable : SendMode.Unreliable);
                outcome = Append(broadcastSlot, reliable, type, frame, ackFrame, payload);
            }
            if (outcome != AppendOutcome.Written) return;
            broadcastMessageCount++;
        }

        public void QueueDirected(uint connectionId, MessageType type, uint frame, uint ackFrame, ArraySegment<byte> payload, SendMode mode)
        {
            int slot = ResolveSlot(connectionId);
            if (slot < 0) return;

            bool reliable = IsReliable(mode);

            var outcome = Append(slot, reliable, type, frame, ackFrame, payload);
            if (outcome == AppendOutcome.NeedsFlush)
            {
                FlushDirectedInternal(connectionId, reliable ? SendMode.Reliable : SendMode.Unreliable);
                outcome = Append(slot, reliable, type, frame, ackFrame, payload);
            }
            if (outcome != AppendOutcome.Written) return;

            var listed = reliable ? reliableListed : unreliableListed;
            if (!listed[slot])
            {
                listed[slot] = true;
                var activeList = reliable ? activeReliableConnections : activeUnreliableConnections;
                activeList.Add(connectionId);
            }

            directedMessageCount++;
        }

        /// <summary>
        /// Why an <see cref="Append"/> did not write. The distinction is load bearing: a message
        /// that needs a flush must be retried, and one that can never fit must NOT be — retrying it
        /// would send a datagram early for nothing and log the same failure twice.
        /// </summary>
        private enum AppendOutcome { Written, NeedsFlush, Rejected }

        /// <summary>
        /// Appends one sub-message to a slot's datagram through the core. This is the only place in
        /// the managed runtime that writes wire framing, and it writes none of it itself.
        /// </summary>
        private unsafe AppendOutcome Append(int slot, bool reliable, MessageType type, uint frame, uint ackFrame, ArraySegment<byte> payload)
        {
            if (!NetShiftCoreNative.IsBound)
            {
                peer.Logger.Error("[TickOutputBuffer] netshift_core is not bound; the wire format has no managed fallback.");
                return AppendOutcome.Rejected;
            }

            var buffers = reliable ? reliableBuffers : unreliableBuffers;
            var lengths = reliable ? reliableLengths : unreliableLengths;

            byte* slotPtr = (byte*)buffers.GetUnsafePtr() + (slot * CHUNK_SIZE);
            int written;
            fixed (byte* src = payload.Array)
            {
                byte* payloadPtr = payload.Array == null ? null : src + payload.Offset;
                // The fencing token comes off the peer rather than being threaded through every
                // Queue* overload: it is per-peer-per-tick state, it cannot change mid-tick from
                // this side, and the alternative is four more parameters on the hot queueing path
                // that every caller would pass the same value to.
                written = NetShiftCoreNative.netshift_wire_append(
                    slotPtr, CHUNK_SIZE, (uint)lengths[slot], MAX_MTU_SIZE,
                    frame, ackFrame, peer.AuthorityGeneration, (ushort)type, payloadPtr, (uint)payload.Count);
            }

            if (written >= 0)
            {
                lengths[slot] = written;
                return AppendOutcome.Written;
            }

            if (written == NetShiftCoreNative.WireNeedsFlush) return AppendOutcome.NeedsFlush;

            peer.Logger.Error(
                $"[TickOutputBuffer] Payload of type {type} ({payload.Count} bytes) cannot be framed " +
                $"within the {MAX_MTU_SIZE}-byte MTU. Dropping message. (core returned {written})");
            return AppendOutcome.Rejected;
        }

        public void Clear()
        {
            reliableLengths[broadcastSlot] = 0;
            unreliableLengths[broadcastSlot] = 0;

            // Every slot handed out this tick, rather than walking the active lists: a slot is
            // allocated on the first directed message and a connection only reaches an active list
            // once something was actually written for it, so the lists are a subset. Zeroing the
            // allocation range instead makes the reset total by construction — and it is bounded by
            // the connections addressed this tick, not by MaxConnections.
            for (int slot = 0; slot < nextSlot; slot++)
            {
                reliableLengths[slot] = 0;
                unreliableLengths[slot] = 0;
                reliableListed[slot] = false;
                unreliableListed[slot] = false;
            }

            slotByConnection.Clear();
            nextSlot = 0;

            activeReliableConnections.Clear();
            activeUnreliableConnections.Clear();

            broadcastMessageCount = 0;
            directedMessageCount = 0;
        }

        public void FlushAll()
        {
            FlushMode(SendMode.Reliable);
            FlushMode(SendMode.Unreliable);
        }

        private void FlushMode(SendMode mode)
        {
            FlushBroadcastInternal(mode);
            bool reliable = IsReliable(mode);
            var directedConns = reliable ? activeReliableConnections : activeUnreliableConnections;
            for (int i = 0; i < directedConns.Length; i++)
            {
                FlushDirectedInternal(directedConns[i], mode);
            }
        }

        private void FlushBroadcastInternal(SendMode mode)
        {
            bool reliable = IsReliable(mode);
            var buffers = reliable ? reliableBuffers : unreliableBuffers;
            var lengths = reliable ? reliableLengths : unreliableLengths;

            int len = lengths[broadcastSlot];
            if (len <= 0) return;

            byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(len);
            try
            {
                CopyOut(buffers, broadcastSlot, rented, len);
                peer.Transport.Broadcast(new ArraySegment<byte>(rented, 0, len), mode);
                peer.Stats.BytesSentThisTick += len;
                peer.Stats.TotalBytesSent += len;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
            lengths[broadcastSlot] = 0;
        }

        internal void FlushDirected(uint connectionId, SendMode mode) => FlushDirectedInternal(connectionId, mode);

        private void FlushDirectedInternal(uint connectionId, SendMode mode)
        {
            // No slot means nothing was ever queued for this connection this tick. Not an error:
            // FlushMode walks the active list for one reliability at a time, and a connection that
            // took only reliable traffic has no unreliable datagram to send.
            if (!slotByConnection.TryGetValue(connectionId, out int slot)) return;

            bool reliable = IsReliable(mode);
            var buffers = reliable ? reliableBuffers : unreliableBuffers;
            var lengths = reliable ? reliableLengths : unreliableLengths;

            int len = lengths[slot];
            if (len <= 0) return;

            byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(len);
            try
            {
                CopyOut(buffers, slot, rented, len);
                peer.Transport.Send(connectionId, new ArraySegment<byte>(rented, 0, len), mode);
                peer.Stats.BytesSentThisTick += len;
                peer.Stats.TotalBytesSent += len;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
            lengths[slot] = 0;
        }

        private static unsafe void CopyOut(NativeArray<byte> buffers, int slot, byte[] destination, int length)
        {
            byte* srcPtr = (byte*)buffers.GetUnsafeReadOnlyPtr() + (slot * CHUNK_SIZE);
            fixed (byte* dst = destination)
            {
                UnsafeUtility.MemCpy(dst, srcPtr, length);
            }
        }

        private static bool IsReliable(SendMode mode)
        {
            return (mode & SendMode.Reliable) != 0;
        }

        public void Dispose()
        {
            if (reliableBuffers.IsCreated) reliableBuffers.Dispose();
            if (unreliableBuffers.IsCreated) unreliableBuffers.Dispose();

            if (reliableLengths.IsCreated) reliableLengths.Dispose();
            if (unreliableLengths.IsCreated) unreliableLengths.Dispose();

            if (activeReliableConnections.IsCreated) activeReliableConnections.Dispose();
            if (activeUnreliableConnections.IsCreated) activeUnreliableConnections.Dispose();
        }
    }
}
