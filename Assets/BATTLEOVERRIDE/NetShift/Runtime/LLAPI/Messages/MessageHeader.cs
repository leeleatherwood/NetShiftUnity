// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using System;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    /// <summary>
    /// The managed side's view of the wire format. <b>It does not implement it.</b>
    /// </summary>
    /// <remarks>
    /// <para>
    /// A datagram is an 8-byte envelope — <c>[frame:u32][ackFrame:u32]</c>, little-endian — followed
    /// by zero or more sub-messages packed back to back, each prefixed
    /// <c>varint(type) varint(length)</c>. That format is defined in exactly one place,
    /// <c>NetShiftCore/src/wire</c>, and this class is a call-through to it.
    /// </para>
    /// <para>
    /// It used to be an implementation. So did <see cref="TickOutputBuffer"/>, separately and with
    /// its own varint writer; so did <c>core::broadcaster</c> and <c>content_filter</c> on the Rust
    /// side. Four transcriptions of one format, in two languages, with nothing in the build able to
    /// notice if one of them stopped matching the others — and this codebase has already produced
    /// that failure three times independently (a duplicated broadcaster that diverged in four ways,
    /// codecs whose format depended on the direction of travel, and this varint parser).
    /// </para>
    /// <para>
    /// What is left here that is genuinely managed:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <see cref="TryReadVarInt(ref Unity.Collections.DataStreamReader, out uint)"/>, which reads
    /// the varints <em>inside</em> a snapshot payload — the prefab manifest index on a keyframe
    /// record and the baseline age on a delta. That is a per-<em>record</em> read in the client's
    /// hottest decode loop; routing it through the FFI would cost a boundary crossing per record at
    /// 60 Hz. It is pinned byte-for-byte against the core's decoder by
    /// <c>WireProtocolOwnershipTests</c>, over an exhaustive sweep of every varint width.
    /// </description></item>
    /// <item><description>
    /// The three limits, which are compile-time constants here because array sizes and switch arms
    /// need them. They are <em>values</em>, not an implementation, and
    /// <c>WireProtocolOwnershipTests.TheManagedLimitsMatchTheCore</c> fails if one drifts.
    /// </description></item>
    /// </list>
    /// </remarks>
    public static class MessageHeader
    {
        /// <summary>
        /// Bytes the envelope occupies: frame, ack frame, and the authority generation, all
        /// little-endian uints. Checked against <c>netshift_wire_limits</c> by a test.
        /// </summary>
        public const int ENVELOPE_HEADER_SIZE = 12;

        /// <summary>
        /// Worst-case bytes a single-sub-message datagram spends before its payload: 12 envelope,
        /// plus 3 for the widest type varint (a user type may be any ushort) and 3 for the widest
        /// length varint (bounded by <see cref="MAX_PAYLOAD_SIZE"/>).
        /// </summary>
        /// <remarks>
        /// Used only to <em>size</em> a buffer, never to locate anything: the real header width is
        /// whatever the core wrote, which <see cref="Write"/> returns. It was 12 while this class
        /// still wrote the format, which was a byte short of the true worst case — a user message
        /// type above 16,383 carrying a payload above 16,383 needs 14.
        /// </remarks>
        public const int HEADER_SIZE = ENVELOPE_HEADER_SIZE + 3 + 3;

        /// <summary>Ceiling on one sub-message's payload. Checked against <c>netshift_wire_limits</c> by a test.</summary>
        public const int MAX_PAYLOAD_SIZE = ushort.MaxValue;

        /// <summary>
        /// Ceiling on sub-messages parsed out of one datagram, bounding the dispatch work a crafted
        /// packet can force.
        /// </summary>
        /// <remarks>
        /// This used to be 128 here and 64 in the Rust content filter — two independent defensive
        /// caps on the same walk, which meant a datagram of 100 sub-messages was fully inspected by
        /// the filter, flagged by it as excessive, and then only partly dispatched by this side.
        /// There is one cap now and it lives in the core; this constant is checked against it.
        /// </remarks>
        public const int MAX_SUBMESSAGES_PER_DATAGRAM = 128;

        static MessageHeader()
        {
            // The Editor binds the native exports by hand and does it lazily, so anything that
            // frames or routes a message before a NetShiftPeer exists — several tests, the playback
            // transport — would otherwise find null delegates. Cheap: LoadNativeLibrary returns
            // immediately once bound.
            NetShiftCoreNative.LoadNativeLibrary();
        }

        /// <summary>
        /// Writes a complete single-sub-message datagram into <paramref name="buffer"/> starting at
        /// <paramref name="offset"/>, and returns the number of bytes it occupies.
        /// </summary>
        /// <remarks>
        /// The unbuffered ("immediate") send shape, and one FFI call. Buffered sends go through
        /// <see cref="TickOutputBuffer"/>, which appends into a datagram it is accumulating — the
        /// same core call with a non-zero current length.
        /// </remarks>
        /// <exception cref="ArgumentException">The payload exceeds <see cref="MAX_PAYLOAD_SIZE"/>, or
        /// the datagram will not fit in the space left after <paramref name="offset"/>.</exception>
        /// <param name="authorityGeneration">
        /// The host-migration fencing token to stamp into the envelope — see
        /// <c>wire::ENVELOPE_BYTES</c> and <c>docs/NetShift_Migration_And_Transfer_Plan.md</c> §2.2.
        /// Deliberately has no default: a datagram stamped with a generation its sender is no longer
        /// serving at is one every other peer will correctly discard, and a silent 0 here would make
        /// that failure look like packet loss. Callers that are not participating in migration pass
        /// 0 explicitly, which is the "no authority has been established" value.
        /// </param>
        public static unsafe int Write(
            byte[] buffer, int offset, MessageType type, uint frame, uint ackFrame,
            uint authorityGeneration, ArraySegment<byte> payload)
        {
            if (payload.Count > MAX_PAYLOAD_SIZE)
                throw new ArgumentException($"Payload too large: {payload.Count} bytes (max {MAX_PAYLOAD_SIZE})");
            if (!NetShiftCoreNative.IsBound)
                throw new InvalidOperationException(
                    "netshift_core is not bound. The wire format is owned by the core and has no managed fallback.");

            uint room = (uint)(buffer.Length - offset);
            int written;
            fixed (byte* dst = buffer)
            fixed (byte* src = payload.Array)
            {
                byte* payloadPtr = payload.Array == null ? null : src + payload.Offset;
                written = NetShiftCoreNative.netshift_wire_append(
                    dst + offset, room, 0, room,
                    frame, ackFrame, authorityGeneration, (ushort)type, payloadPtr, (uint)payload.Count);
            }

            if (written < 0)
                throw new ArgumentException(
                    $"Could not frame a {type} message with a {payload.Count}-byte payload into {room} bytes (core returned {written}).");
            return written;
        }

        /// <summary>
        /// Reads a datagram's envelope and its whole sub-message table into
        /// <paramref name="into"/>, returning how many entries were filled, or -1 when the bytes are
        /// too short to carry an envelope.
        /// </summary>
        /// <remarks>
        /// <b>One FFI call per datagram — the whole table, not one sub-message at a time.</b> That
        /// batching is the reason this can live in the core at all: framing is a per-sub-message
        /// concern, and a per-sub-message boundary crossing would be an order of magnitude past the
        /// per-peer-per-tick budget the working agreement sets.
        /// <para>
        /// Each entry's <c>PayloadOffset</c> is relative to <paramref name="datagram"/>'s
        /// <see cref="ArraySegment{T}.Offset"/>, so a caller slices its own received buffer and
        /// copies nothing.
        /// </para>
        /// <para>
        /// A short count is normal: the core stops at the first malformed sub-message and at
        /// <see cref="MAX_SUBMESSAGES_PER_DATAGRAM"/>. Everything it does return is well-formed.
        /// </para>
        /// </remarks>
        public static unsafe int Read(
            ArraySegment<byte> datagram, NetShiftCoreNative.WireSubMessage[] into, out uint frame, out uint ackFrame)
            => Read(datagram, into, out frame, out ackFrame, out _);

        /// <summary>
        /// <see cref="Read(ArraySegment{byte}, NetShiftCoreNative.WireSubMessage[], out uint, out uint)"/>,
        /// additionally reporting the sender's authority generation.
        /// </summary>
        /// <remarks>
        /// Overload rather than a changed signature because the generation is only interesting to
        /// the one caller that fences on it — the peer receive path. Discarding it elsewhere is
        /// safe: reading is not where the migration decision is made, and forcing eighteen call
        /// sites to name a value they will not use would obscure the one that does.
        /// </remarks>
        public static unsafe int Read(
            ArraySegment<byte> datagram, NetShiftCoreNative.WireSubMessage[] into,
            out uint frame, out uint ackFrame, out uint authorityGeneration)
        {
            frame = 0;
            ackFrame = 0;
            authorityGeneration = 0;
            if (into == null) return -1;
            fixed (NetShiftCoreNative.WireSubMessage* table = into)
            {
                return Read(datagram, table, into.Length, out frame, out ackFrame, out authorityGeneration);
            }
        }

        /// <summary>
        /// <see cref="Read(ArraySegment{byte}, NetShiftCoreNative.WireSubMessage[], out uint, out uint)"/>
        /// against a caller-supplied buffer, so a router can <c>stackalloc</c> its table instead of
        /// sharing one.
        /// </summary>
        public static unsafe int Read(
            ArraySegment<byte> datagram, NetShiftCoreNative.WireSubMessage* into, int capacity,
            out uint frame, out uint ackFrame)
            => Read(datagram, into, capacity, out frame, out ackFrame, out _);

        /// <summary>
        /// <see cref="Read(ArraySegment{byte}, NetShiftCoreNative.WireSubMessage*, int, out uint, out uint)"/>,
        /// additionally reporting the sender's authority generation.
        /// </summary>
        public static unsafe int Read(
            ArraySegment<byte> datagram, NetShiftCoreNative.WireSubMessage* into, int capacity,
            out uint frame, out uint ackFrame, out uint authorityGeneration)
        {
            frame = 0;
            ackFrame = 0;
            authorityGeneration = 0;
            if (datagram.Array == null || into == null || capacity <= 0 || !NetShiftCoreNative.IsBound) return -1;

            fixed (byte* data = datagram.Array)
            {
                return NetShiftCoreNative.netshift_wire_parse_datagram(
                    data + datagram.Offset, (uint)datagram.Count,
                    out frame, out ackFrame, out authorityGeneration, into, (uint)capacity);
            }
        }

        /// <summary>
        /// Reads the envelope and the FIRST sub-message of a datagram. False when the bytes carry
        /// neither.
        /// </summary>
        /// <remarks>
        /// A convenience over <see cref="Read"/> for callers that know a datagram carries one
        /// sub-message, or that only care about the first. It allocates a one-entry table on the
        /// stack, so it is fine to call per datagram but is not the shape a router should use —
        /// <see cref="MessageRouter.RouteAll"/> reads the whole table once.
        /// </remarks>
        public static unsafe bool TryRead(
            byte[] buffer, int offset, int length,
            out MessageType type, out uint frame, out uint ackFrame, out ArraySegment<byte> payload)
        {
            type = 0;
            frame = 0;
            ackFrame = 0;
            payload = default;
            if (buffer == null || !NetShiftCoreNative.IsBound) return false;

            var one = new NetShiftCoreNative.WireSubMessage();
            int count;
            fixed (byte* data = buffer)
            {
                count = NetShiftCoreNative.netshift_wire_parse_datagram(
                    data + offset, (uint)length, out frame, out ackFrame, out _, &one, 1);
            }
            if (count <= 0)
            {
                frame = 0;
                ackFrame = 0;
                return false;
            }

            type = (MessageType)one.MsgType;
            payload = new ArraySegment<byte>(buffer, offset + (int)one.PayloadOffset, (int)one.PayloadLen);
            return true;
        }

        /// <summary>
        /// Decodes one LEB128 varint out of a snapshot payload, advancing the reader past it.
        /// Returns false on a truncated varint or one running past five bytes.
        /// </summary>
        /// <remarks>
        /// <b>The one piece of the encoding still written in C#, and it is here on purpose.</b>
        /// <see cref="Core.StateReplicator"/> calls this twice per snapshot <em>record</em> — the
        /// prefab manifest index ahead of a keyframe's owner/controller, and the baseline age ahead
        /// of a delta's state payload. At 60 Hz with tens of records per snapshot that is thousands
        /// of calls a second, and an FFI crossing per record would be an order of magnitude past the
        /// per-peer-per-tick budget the working agreement sets. The datagram-level framing has no
        /// such problem and does cross the boundary, once per datagram, in each direction.
        /// <para>
        /// The cost of that decision is one function that must agree with
        /// <c>wire::read_varint</c> and cannot be deleted to make it so. That agreement is a test,
        /// not a comment: <c>WireProtocolOwnershipTests.TheManagedVarintReaderAgreesWithTheCore</c>
        /// drives both over every varint width and every boundary value, and
        /// <c>...MutationProof</c> establishes that it can actually fail.
        /// </para>
        /// <para>
        /// Five bytes is the ceiling because the value is a uint. The abort is expressed here as
        /// <c>shift >= 35</c> and in the core as <c>shift >= 32</c>, both checked after the
        /// increment; both therefore stop after the fifth byte. They used to agree by that
        /// coincidence alone, which is exactly what the sweep test replaces.
        /// </para>
        /// </remarks>
        public static bool TryReadVarInt(ref Unity.Collections.DataStreamReader reader, out uint value)
        {
            value = 0;
            int shift = 0;
            while (reader.Length - reader.GetBytesRead() > 0)
            {
                byte b = reader.ReadByte();
                value |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return true;
                }
                shift += 7;
                if (shift >= 35) return false;
            }
            return false;
        }
    }
}
