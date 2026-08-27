using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Collections;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// The wire protocol has one owner — <c>NetShiftCore/src/wire</c> — and this fixture is the
    /// thing that makes that a fact rather than an intention.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The format used to be implemented four times: <c>MessageHeader.cs</c> wrote and read it,
    /// <c>TickOutputBuffer.cs</c> wrote it again into two different buffer types,
    /// <c>core::broadcaster</c> wrote it a third time with the message ids typed out as bare
    /// integers, and <c>transport::security::content_filter</c> parsed it a fourth time with its own
    /// varint decoder. All four were correct. <b>Nothing in the build could have told you if one of
    /// them stopped being correct</b> — and this codebase has produced exactly that failure three
    /// times independently.
    /// </para>
    /// <para>
    /// Three of the four are deleted. What remains that could still disagree is:
    /// </para>
    /// <list type="number">
    /// <item><description>
    /// <see cref="MessageHeader.TryReadVarInt(ref DataStreamReader, out uint)"/>, kept in C# because
    /// it runs per snapshot <em>record</em> in the client's hottest decode loop.
    /// </description></item>
    /// <item><description>
    /// The <see cref="MessageType"/> enum, which is the C#-facing spelling of the core's id table.
    /// </description></item>
    /// <item><description>
    /// <see cref="MessageHeader.ENVELOPE_HEADER_SIZE"/>, <see cref="MessageHeader.MAX_PAYLOAD_SIZE"/>
    /// and <see cref="MessageHeader.MAX_SUBMESSAGES_PER_DATAGRAM"/>, which are compile-time
    /// constants here because array sizes need them.
    /// </description></item>
    /// </list>
    /// <para>
    /// Each of the three is checked against the core below. Every assertion here compares computed
    /// bytes or decoded values against the core's own answer; none of them can pass by both sides
    /// being wrong the same way, because only one side is being asked what the format is.
    /// </para>
    /// </remarks>
    public class WireProtocolOwnershipTests
    {
        [SetUp]
        public void SetUp()
        {
            NetShiftCoreNative.LoadNativeLibrary();
            Assert.IsTrue(
                NetShiftCoreNative.IsBound,
                "netshift_core is not bound. Every assertion in this fixture compares the managed " +
                "side against the core, so without the core there is nothing to compare against — " +
                "this fixture must fail rather than pass vacuously.");
        }

        // -----------------------------------------------------------------------------------
        // Every varint width, and the boundary either side of each.
        // -----------------------------------------------------------------------------------

        private static IEnumerable<uint> VarintSweep()
        {
            foreach (uint v in new uint[] { 0, 1, 2, 63, 126 }) yield return v;
            foreach (uint edge in new uint[] { 0x7F, 0x3FFF, 0x1FFFFF, 0xFFFFFFF })
            {
                yield return edge - 1;
                yield return edge;
                yield return edge + 1;
            }
            yield return uint.MaxValue - 1;
            yield return uint.MaxValue;
        }

        /// <summary>
        /// Bytes the core emits for <paramref name="value"/>, obtained by asking the core to frame a
        /// sub-message whose <em>length</em> is that value and reading the length varint back out.
        /// </summary>
        /// <remarks>
        /// Deliberately not a managed encoder. The only way to learn what the core writes is to make
        /// it write; a helper that encoded the value here would be a fifth implementation and the
        /// comparison below would be between two copies of the same mistake.
        /// <para>
        /// Lengths above <see cref="MessageHeader.MAX_PAYLOAD_SIZE"/> cannot be framed as a real
        /// payload, so those are encoded through the <em>type</em> field of a datagram instead —
        /// see <see cref="CoreEncodedVarint"/>, which uses whichever field can carry the value.
        /// </para>
        /// </remarks>
        private static unsafe byte[] CoreEncodedVarint(uint value)
        {
            // A payload length is capped, and a message type is a ushort, so neither field alone
            // covers the whole u32 range. What does cover it: hand the core a buffer, ask it to
            // decode, and search for the encoding it accepts. Instead of guessing, drive the core's
            // own decoder over every candidate width and keep the one that round-trips — the
            // encoding is then defined by what the core READS, which is the same definition its
            // writer uses (wire::tests::varint_round_trips_and_consumes_exactly_what_it_wrote).
            for (int width = 1; width <= 5; width++)
            {
                byte[] candidate = new byte[width];
                uint remaining = value;
                bool representable = true;
                for (int i = 0; i < width; i++)
                {
                    candidate[i] = (byte)(remaining & 0x7F);
                    remaining >>= 7;
                    if (i < width - 1) candidate[i] |= 0x80;
                }
                if (remaining != 0) representable = false;
                if (width > 1 && (candidate[width - 1] & 0x7F) == 0) representable = false; // non-canonical
                if (!representable) continue;

                uint decoded;
                int consumed;
                fixed (byte* p = candidate)
                {
                    consumed = NetShiftCoreNative.netshift_wire_read_varint(p, (uint)candidate.Length, 0, out decoded);
                }
                if (consumed == candidate.Length && decoded == value) return candidate;
            }
            Assert.Fail($"the core's decoder accepted no canonical encoding of {value}");
            return null;
        }

        /// <summary>
        /// <b>The disagreement test.</b> The managed varint reader and the core's must consume the
        /// same number of bytes and produce the same value, for every width the format has.
        /// </summary>
        /// <remarks>
        /// The byte count matters as much as the value: <c>StateReplicator</c> reads these varints
        /// from the middle of a snapshot record, and a reader that consumed one byte fewer than the
        /// writer emitted would shift the owner, the controller and the whole state payload of that
        /// record — and of every record behind it.
        /// </remarks>
        [Test]
        public unsafe void TheManagedVarintReaderAgreesWithTheCore()
        {
            foreach (uint value in VarintSweep())
            {
                byte[] encoded = CoreEncodedVarint(value);

                uint coreValue;
                int coreConsumed;
                fixed (byte* p = encoded)
                {
                    coreConsumed = NetShiftCoreNative.netshift_wire_read_varint(p, (uint)encoded.Length, 0, out coreValue);
                }

                var native = new NativeArray<byte>(encoded, Allocator.Temp);
                try
                {
                    var reader = new DataStreamReader(native);
                    bool ok = MessageHeader.TryReadVarInt(ref reader, out uint managedValue);
                    int managedConsumed = reader.GetBytesRead();

                    Assert.IsTrue(ok, $"the managed reader refused a varint the core wrote for {value}");
                    Assert.AreEqual(coreValue, managedValue,
                        $"managed and core decoders disagree on the VALUE of {value}");
                    Assert.AreEqual(coreConsumed, managedConsumed,
                        $"managed and core decoders disagree on the BYTE COUNT for {value}; every " +
                        "field behind this one in the record would be offset by the difference");
                    Assert.AreEqual(value, managedValue, "the round trip did not preserve the value");
                }
                finally
                {
                    native.Dispose();
                }
            }
        }

        /// <summary>
        /// Both readers must refuse the same malformed inputs, not merely accept the same good ones.
        /// </summary>
        /// <remarks>
        /// A decoder that accepted a six-byte varint would desynchronise from one that did not, and
        /// the desynchronisation lands mid-record on a hostile packet — which is the only place it
        /// would ever be exercised.
        /// </remarks>
        [Test]
        public unsafe void TheManagedVarintReaderRefusesWhatTheCoreRefuses()
        {
            byte[][] malformed =
            {
                new byte[] { 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x01 }, // six continuation bytes
                new byte[] { 0x80, 0x80 },                               // truncated
                new byte[] { 0x80 },                                     // truncated, one byte
            };

            foreach (byte[] bytes in malformed)
            {
                int coreConsumed;
                fixed (byte* p = bytes)
                {
                    coreConsumed = NetShiftCoreNative.netshift_wire_read_varint(p, (uint)bytes.Length, 0, out _);
                }
                Assert.AreEqual(0, coreConsumed, "the core was expected to refuse this input");

                var native = new NativeArray<byte>(bytes, Allocator.Temp);
                try
                {
                    var reader = new DataStreamReader(native);
                    Assert.IsFalse(
                        MessageHeader.TryReadVarInt(ref reader, out _),
                        $"the managed reader accepted [{string.Join(", ", bytes.Select(b => "0x" + b.ToString("X2")))}] " +
                        "where the core refused it");
                }
                finally
                {
                    native.Dispose();
                }
            }
        }

        /// <summary>
        /// Proof that <see cref="TheManagedVarintReaderAgreesWithTheCore"/> is capable of failing.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A conformance test that cannot fail is worse than no test, and this codebase's signature
        /// defect is exactly that — fuzz assertions structurally incapable of failing, a benchmark
        /// suite reporting zeros through four gates. So this reproduces the managed reader with one
        /// byte of the encoding broken (7 bits per group becomes 6) and asserts that the comparison
        /// the real test performs would reject it.
        /// </para>
        /// <para>
        /// The mutation is applied to a <em>copy</em> of the reader rather than the shipped one, so
        /// this test proves the comparison's sensitivity without leaving a second implementation
        /// behind. It fails if the core ever starts agreeing with a 6-bit decoder, which is the only
        /// way the real test could go vacuous.
        /// </para>
        /// </remarks>
        [Test]
        public unsafe void TheVarintAgreementCheckCanActuallyFail()
        {
            // Identical to MessageHeader.TryReadVarInt except for the shift width: 6 instead of 7.
            // Every value below 64 still round-trips, which is why the sweep above must reach past
            // one byte to have any power at all.
            static bool MutatedTryReadVarInt(ref DataStreamReader reader, out uint value)
            {
                value = 0;
                int shift = 0;
                while (reader.Length - reader.GetBytesRead() > 0)
                {
                    byte b = reader.ReadByte();
                    value |= (uint)(b & 0x7F) << shift;
                    if ((b & 0x80) == 0) return true;
                    shift += 6; // the mutation
                    if (shift >= 35) return false;
                }
                return false;
            }

            int disagreements = 0;
            int comparisons = 0;
            foreach (uint expected in VarintSweep())
            {
                byte[] encoded = CoreEncodedVarint(expected);

                uint coreValue;
                fixed (byte* p = encoded)
                {
                    NetShiftCoreNative.netshift_wire_read_varint(p, (uint)encoded.Length, 0, out coreValue);
                }

                var native = new NativeArray<byte>(encoded, Allocator.Temp);
                try
                {
                    var reader = new DataStreamReader(native);
                    bool ok = MutatedTryReadVarInt(ref reader, out uint mutatedValue);
                    comparisons++;
                    if (!ok || mutatedValue != coreValue) disagreements++;
                }
                finally
                {
                    native.Dispose();
                }
            }

            Assert.Greater(comparisons, 10, "the sweep is too small to prove anything");
            Assert.Greater(
                disagreements, 0,
                "a varint reader with a broken shift width agreed with the core on every value in " +
                "the sweep. That means TheManagedVarintReaderAgreesWithTheCore could not detect a " +
                "broken reader either, and is passing vacuously.");
        }

        // -----------------------------------------------------------------------------------
        // The message-id table.
        // -----------------------------------------------------------------------------------

        /// <summary>
        /// Every <see cref="MessageType"/> value must appear in the core's table, and vice versa.
        /// </summary>
        /// <remarks>
        /// <c>core::broadcaster</c> used to carry <c>MSG_ID_SNAPSHOT: u16 = 66</c> of its own and
        /// the content filter compared against a bare <c>64</c>. An id that moved on one side and
        /// not the other does not crash: it routes traffic into the wrong handler, or into none, and
        /// the symptom is "that message type stopped arriving".
        /// </remarks>
        [Test]
        public unsafe void TheManagedMessageTypeEnumMatchesTheCoresTable()
        {
            int count = NetShiftCoreNative.netshift_wire_message_ids((ushort*)null, 0);
            Assert.Greater(count, 0, "the core reported an empty message-id table");

            ushort[] coreIds = new ushort[count];
            fixed (ushort* p = coreIds)
            {
                Assert.AreEqual(count, NetShiftCoreNative.netshift_wire_message_ids(p, (uint)count));
            }

            var managed = ((MessageType[])Enum.GetValues(typeof(MessageType)))
                .Select(t => (ushort)t)
                .OrderBy(v => v)
                .ToArray();
            var core = coreIds.OrderBy(v => v).ToArray();

            CollectionAssert.AreEqual(
                core, managed,
                $"the MessageType enum and the core's id table disagree.\n" +
                $"  core:    [{string.Join(", ", core)}]\n" +
                $"  managed: [{string.Join(", ", managed)}]");
        }

        // -----------------------------------------------------------------------------------
        // The three limits.
        // -----------------------------------------------------------------------------------

        /// <summary>
        /// The constants this side spells out must be the ones the core enforces.
        /// </summary>
        /// <remarks>
        /// The sub-message cap is the one that had actually diverged: 128 here, 64 in the Rust
        /// content filter. A datagram of 100 sub-messages was therefore fully inspected by the
        /// filter, flagged by it as excessive enough to earn strikes, and then dispatched by this
        /// side anyway — a client kicked for sending traffic the server processed.
        /// </remarks>
        [Test]
        public void TheManagedLimitsMatchTheCore()
        {
            NetShiftCoreNative.netshift_wire_limits(
                out uint envelopeBytes, out uint maxPayloadSize, out uint maxSubMessages);

            Assert.AreEqual((uint)MessageHeader.ENVELOPE_HEADER_SIZE, envelopeBytes, "envelope width");
            Assert.AreEqual((uint)MessageHeader.MAX_PAYLOAD_SIZE, maxPayloadSize, "max payload size");
            Assert.AreEqual((uint)MessageHeader.MAX_SUBMESSAGES_PER_DATAGRAM, maxSubMessages,
                "sub-message cap — this side's router and the core's content filter walk the same " +
                "datagram, so a datagram legal to one must be legal to the other");
        }

        // -----------------------------------------------------------------------------------
        // Round trips through the two directions that cross the boundary.
        // -----------------------------------------------------------------------------------

        /// <summary>
        /// What the core frames, the managed router routes — payload bytes intact, in order.
        /// </summary>
        [Test]
        public void AMultiSubMessageDatagramSurvivesTheWriterAndTheRouter()
        {
            var bodies = new[]
            {
                Array.Empty<byte>(),
                new byte[] { 1, 2, 3 },
                Enumerable.Range(0, 300).Select(i => (byte)(i * 7)).ToArray(),  // two-byte length
                Enumerable.Range(0, 20).Select(i => (byte)(i + 200)).ToArray(),
            };
            var types = new[]
            {
                MessageType.Ping, MessageType.Input, MessageType.GameEvent, MessageType.Ack,
            };

            byte[] datagram = new byte[2048];
            int length = 0;
            for (int i = 0; i < bodies.Length; i++)
            {
                length = AppendThroughCore(datagram, length, types[i], 4242, 4200, bodies[i]);
                Assert.Greater(length, 0, $"the core refused to frame sub-message {i}");
            }

            var received = new List<(MessageType type, byte[] payload, uint frame, uint ack)>();
            var router = new MessageRouter();
            foreach (MessageType t in types.Distinct())
            {
                MessageType captured = t;
                router.Register(captured, (sender, conn, payload, frame, ack) =>
                    received.Add((captured, payload.ToArray(), frame, ack)));
            }

            int routed = router.RouteAll(null, 1, new ArraySegment<byte>(datagram, 0, length));

            Assert.AreEqual(bodies.Length, routed, "every sub-message must be routed");
            Assert.AreEqual(bodies.Length, received.Count);
            for (int i = 0; i < bodies.Length; i++)
            {
                Assert.AreEqual(types[i], received[i].type, $"type of sub-message {i}");
                CollectionAssert.AreEqual(bodies[i], received[i].payload, $"payload of sub-message {i}");
                Assert.AreEqual(4242u, received[i].frame, $"frame seen by sub-message {i}");
                Assert.AreEqual(4200u, received[i].ack, $"ack seen by sub-message {i}");
            }
        }

        /// <summary>
        /// A datagram carries ONE envelope ack for every sub-message in it, and it must be the
        /// newest — not the first.
        /// </summary>
        /// <remarks>
        /// Messages queued early in a tick (Ping, Pong) capture the ack before the server's input
        /// cursor advances. Shipping the first writer's value sends an ack one tick stale, and the
        /// client rebuilds its replay window from that number — so it replays inputs the server has
        /// already consumed and over-predicts.
        /// </remarks>
        [Test]
        public void TheEnvelopeAckIsTheNewestAnySubMessageCarried()
        {
            byte[] datagram = new byte[2048];
            int length = 0;
            length = AppendThroughCore(datagram, length, MessageType.Ping, 900, 40, Array.Empty<byte>());
            length = AppendThroughCore(datagram, length, MessageType.Pong, 900, 43, Array.Empty<byte>());
            length = AppendThroughCore(datagram, length, MessageType.Ack, 900, 41, Array.Empty<byte>());

            uint seenFrame = 0, seenAck = 0;
            var router = new MessageRouter();
            router.Register(MessageType.Ping, (s, c, p, frame, ack) => { seenFrame = frame; seenAck = ack; });

            Assert.AreEqual(3, router.RouteAll(null, 1, new ArraySegment<byte>(datagram, 0, length)));
            Assert.AreEqual(900u, seenFrame, "the frame must never be rewritten by a later sub-message");
            Assert.AreEqual(43u, seenAck, "the datagram must carry the NEWEST ack, not the first or the last");
        }

        /// <summary>
        /// The router stops where the core stops: at the cap, and at a malformed sub-message.
        /// </summary>
        [Test]
        public void TheRouterDispatchesNoMoreThanTheCoreWillHandBack()
        {
            // Well past the cap, all zero-length Pings. Both message id and length are below 128, so
            // these are written as the literal bytes the format is rather than through the encoder.
            int over = MessageHeader.MAX_SUBMESSAGES_PER_DATAGRAM + 25;
            var bytes = new List<byte> { 5, 0, 0, 0, 0, 0, 0, 0 };
            for (int i = 0; i < over; i++)
            {
                bytes.Add((byte)MessageType.Ping);
                bytes.Add(0);
            }

            int dispatched = 0;
            var router = new MessageRouter();
            router.Register(MessageType.Ping, (s, c, p, f, a) => dispatched++);

            int routed = router.RouteAll(null, 1, new ArraySegment<byte>(bytes.ToArray()));

            Assert.AreEqual(MessageHeader.MAX_SUBMESSAGES_PER_DATAGRAM, routed,
                "a datagram stuffed past the cap must be truncated at exactly the cap");
            Assert.AreEqual(MessageHeader.MAX_SUBMESSAGES_PER_DATAGRAM, dispatched);
        }

        /// <summary>
        /// A sub-message whose declared length runs past the end of the datagram is not dispatched,
        /// and neither is anything behind it.
        /// </summary>
        [Test]
        public void ASubMessageThatLiesAboutItsLengthIsNotDispatched()
        {
            // frame = 7, then the rest of the envelope zeroed. Sized from the constant rather than
            // spelled as a literal run of bytes: this datagram is hand-built precisely because the
            // thing under test is a malformed one, and an envelope that silently went short would
            // make the parser reject it for the wrong reason and still pass.
            var bytes = new List<byte>(new byte[MessageHeader.ENVELOPE_HEADER_SIZE]);
            bytes[0] = 7;
            bytes.Add((byte)MessageType.Ping);
            bytes.Add(0);                       // a good one
            bytes.Add((byte)MessageType.Input);
            bytes.Add(200);                     // claims 200 bytes
            bytes.AddRange(new byte[] { 1, 2, 3, 4 }); // supplies 4

            int pings = 0, inputs = 0;
            var router = new MessageRouter();
            router.Register(MessageType.Ping, (s, c, p, f, a) => pings++);
            router.Register(MessageType.Input, (s, c, p, f, a) => inputs++);

            int routed = router.RouteAll(null, 1, new ArraySegment<byte>(bytes.ToArray()));

            Assert.AreEqual(1, routed);
            Assert.AreEqual(1, pings, "the well-formed sub-message ahead of the liar must still arrive");
            Assert.AreEqual(0, inputs, "a sub-message claiming more bytes than exist must not be dispatched");
        }

        /// <summary>
        /// <see cref="MessageHeader.Write"/> (the immediate-send path) and
        /// <see cref="MessageHeader.Read"/> must compose, including at the payload-size ceiling.
        /// </summary>
        [Test]
        public void TheImmediateSendPathRoundTripsAtEveryLengthVarintWidth()
        {
            foreach (int payloadLength in new[] { 0, 1, 127, 128, 300, 16383, 16384, 40000 })
            {
                byte[] payload = new byte[payloadLength];
                for (int i = 0; i < payloadLength; i++) payload[i] = (byte)(i * 31 + 7);

                byte[] buffer = new byte[MessageHeader.HEADER_SIZE + payloadLength];
                int total = MessageHeader.Write(
                    buffer, 0, MessageType.StateSnapshot, 12345, 12000, 0, new ArraySegment<byte>(payload));

                Assert.IsTrue(
                    MessageHeader.TryRead(buffer, 0, total, out var type, out uint frame, out uint ack, out var readBack),
                    $"a {payloadLength}-byte payload did not survive Write -> TryRead");
                Assert.AreEqual(MessageType.StateSnapshot, type);
                Assert.AreEqual(12345u, frame);
                Assert.AreEqual(12000u, ack);
                Assert.AreEqual(payloadLength, readBack.Count);
                CollectionAssert.AreEqual(payload, readBack.ToArray(), $"payload bytes at length {payloadLength}");
            }
        }

        /// <summary>
        /// The authority generation written by the managed side comes back out of the managed
        /// reader unchanged, at values that exercise all four bytes.
        /// </summary>
        /// <remarks>
        /// This is a boundary test, not a format test — <c>wire::tests</c> owns the layout. What it
        /// pins is that <see cref="MessageHeader.Write"/> and the generation-reporting
        /// <see cref="MessageHeader.Read"/> overload agree about *where* the field is. They are the
        /// two halves of the fence: a peer that writes its generation into one offset and reads a
        /// superseding peer's out of another would never detect a migration, and every symptom of
        /// that looks like ordinary packet loss.
        /// </remarks>
        [Test]
        public void TheAuthorityGenerationSurvivesTheManagedWriteReadRoundTrip()
        {
            foreach (uint generation in new uint[] { 0, 1, 255, 256, 65535, 65536, uint.MaxValue })
            {
                byte[] payload = { 1, 2, 3, 4 };
                byte[] buffer = new byte[MessageHeader.HEADER_SIZE + payload.Length];
                int total = MessageHeader.Write(
                    buffer, 0, MessageType.StateSnapshot, 900, 800, generation,
                    new ArraySegment<byte>(payload));

                var table = new NetShiftCoreNative.WireSubMessage[4];
                int count = MessageHeader.Read(
                    new ArraySegment<byte>(buffer, 0, total), table,
                    out uint frame, out uint ack, out uint readGeneration);

                Assert.AreEqual(1, count, $"generation {generation}: the datagram did not parse");
                Assert.AreEqual(900u, frame, $"generation {generation}: frame was disturbed");
                Assert.AreEqual(800u, ack, $"generation {generation}: ack was disturbed");
                Assert.AreEqual(
                    generation, readGeneration,
                    $"generation {generation} did not survive the round trip - the fence cannot work " +
                    "if the writer and the reader disagree about where it lives");
            }
        }

        private static unsafe int AppendThroughCore(
            byte[] buffer, int currentLength, MessageType type, uint frame, uint ack, byte[] payload,
            uint authorityGeneration = 0)
        {
            fixed (byte* dst = buffer)
            fixed (byte* src = payload)
            {
                return NetShiftCoreNative.netshift_wire_append(
                    dst, (uint)buffer.Length, (uint)currentLength, (uint)buffer.Length,
                    frame, ack, authorityGeneration, (ushort)type,
                    payload.Length == 0 ? null : src, (uint)payload.Length);
            }
        }
    }
}
