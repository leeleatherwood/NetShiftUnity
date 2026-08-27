using NUnit.Framework;
using System.Linq;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// NetShiftCompressionUtils used to implement every codec twice — once against
    /// DataStreamWriter/Reader for replicated STATE and once against NetDataWriter/Reader for
    /// INPUT. Both were driven by the same generator, so the same attribute had to produce the same
    /// wire format on either path. It did not, three separate times: the NetData string clamps were
    /// one byte OVER the FixedString capacity they then assigned, its varint reader was unbounded,
    /// and its normalized-vector writer spent four bytes carrying two. Each was a real
    /// wire-compatibility bug, and each was found by hand rather than by a test.
    ///
    /// State and input now share one codec — NetShiftBitWriter/NetShiftBitReader — so there is no
    /// second implementation left to disagree with, and a byte-for-byte parity assertion has
    /// nothing to compare. What has to survive is the *behaviour* those three bugs violated, which
    /// is what this file now pins. The name is kept so the history stays findable.
    /// </summary>
    [TestFixture]
    public class CompressionCodecParityTests
    {
        /// <summary>
        /// Runs <paramref name="write"/> then <paramref name="read"/> over one buffer, returning
        /// the byte count the encoding actually spent.
        /// </summary>
        private static unsafe int RoundTrip(WriteAction write, ReadAction read, int capacity = 256)
        {
            var buffer = new NativeArray<byte>(capacity, Allocator.Temp);
            try
            {
                byte* ptr = (byte*)buffer.GetUnsafePtr();
                UnsafeUtility.MemClear(ptr, buffer.Length);

                var w = new NetShiftBitWriter(ptr, buffer.Length);
                write(ref w);
                w.Flush();
                Assert.IsFalse(w.IsFailed, "writer overflowed its buffer");

                int bytes = w.BytesWritten;
                var r = new NetShiftBitReader(ptr, bytes);
                read(ref r);
                return bytes;
            }
            finally
            {
                buffer.Dispose();
            }
        }

        private delegate void WriteAction(ref NetShiftBitWriter w);
        private delegate void ReadAction(ref NetShiftBitReader r);

        [Test]
        public void VarInt32_RoundTrips_AcrossTheFullIntRange()
        {
            int[] samples = { 0, 1, -1, 63, -64, 12345, -12345, int.MaxValue, int.MinValue };

            foreach (int sample in samples)
            {
                int decoded = 0;
                RoundTrip(
                    (ref NetShiftBitWriter w) => w.WriteVarInt32(sample),
                    (ref NetShiftBitReader r) => r.ReadVarInt32(out decoded));

                Assert.AreEqual(sample, decoded, $"varint round-trip failed for {sample}");
            }
        }

        /// <summary>
        /// A 32-bit varint is at most 5 groups. C# masks a uint shift count to 31, so without an
        /// explicit bound a longer run aliases bits back into the low word rather than being
        /// rejected — on the path that decodes untrusted client input. This was one of the three
        /// divergences: the NetData reader had no such bound while the DataStream one did.
        /// </summary>
        [Test]
        public unsafe void VarInt32_RejectsOverlongEncoding()
        {
            byte[] overlong = { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F };

            fixed (byte* ptr = overlong)
            {
                var reader = new NetShiftBitReader(ptr, overlong.Length);
                reader.ReadVarInt32(out int value);
                Assert.AreEqual(0, value,
                    "A varint with the continuation bit still set after 5 groups is malformed and must decode to 0, not alias into a valid-looking value.");
            }
        }

        /// <summary>
        /// CompressNormalizedVector3 yields two values in 0-255, so the encoding must spend
        /// 16 bits. The NetData writer spent four bytes carrying two — double the wire cost, and
        /// a silent desync against the other path, which is the second of the three divergences.
        /// </summary>
        [Test]
        public void NormalizedVector3_SpendsExactlySixteenBits()
        {
            var v = new Vector3(0.3f, -0.5f, 0.81f).normalized;
            Vector3 decoded = default;

            int bytes = RoundTrip(
                (ref NetShiftBitWriter w) => w.WriteNormalizedVector3(in v),
                (ref NetShiftBitReader r) => r.ReadNormalizedVector3(out decoded));

            Assert.AreEqual(2, bytes,
                "An octahedral normal is two bytes. Four means the writer regressed to spending a full uint per component pair.");

            // Octahedral encoding at 8 bits per component is lossy; this only asserts it survives
            // as roughly the same direction, which is what the encoding promises.
            Assert.Greater(Vector3.Dot(v, decoded), 0.99f,
                $"Decoded direction {decoded} diverged too far from {v} for an 8-bit-per-component encoding.");
        }

        [Test]
        public void NormalizedVector2_SpendsExactlyEightBits()
        {
            var v = new Vector2(0.6f, -0.8f).normalized;
            Vector2 decoded = default;

            int bytes = RoundTrip(
                (ref NetShiftBitWriter w) => w.WriteNormalizedVector2(in v),
                (ref NetShiftBitReader r) => r.ReadNormalizedVector2(out decoded));

            Assert.AreEqual(1, bytes, "A normalized Vector2 is one byte.");
            Assert.Greater(Vector2.Dot(v, decoded), 0.98f,
                $"Decoded direction {decoded} diverged too far from {v}.");
        }

        // FixedString32Bytes holds 29 UTF-8 bytes, not 30 or 32. Clamping to 30 and then assigning
        // value.Length = len set a length beyond the buffer's capacity — the third divergence, and
        // the one that could corrupt memory rather than just the wire.
        [Test]
        public unsafe void FixedString32_ClampsToCapacity_NotOneByteOver()
        {
            AssertFixedStringClamps(29, (ref NetShiftBitReader r) =>
            {
                r.ReadFixedString32(out FixedString32Bytes value);
                Assert.LessOrEqual(value.Length, 29,
                    "Decoded length must never exceed FixedString32Bytes.UTF8MaxLengthInBytes (29).");
            });
        }

        [Test]
        public unsafe void FixedString64_ClampsToCapacity_NotOneByteOver()
        {
            AssertFixedStringClamps(61, (ref NetShiftBitReader r) =>
            {
                r.ReadFixedString64(out FixedString64Bytes value);
                Assert.LessOrEqual(value.Length, 61,
                    "Decoded length must never exceed FixedString64Bytes.UTF8MaxLengthInBytes (61).");
            });
        }

        [Test]
        public unsafe void FixedString128_ClampsToCapacity_NotOneByteOver()
        {
            AssertFixedStringClamps(125, (ref NetShiftBitReader r) =>
            {
                r.ReadFixedString128(out FixedString128Bytes value);
                Assert.LessOrEqual(value.Length, 125,
                    "Decoded length must never exceed FixedString128Bytes.UTF8MaxLengthInBytes (125).");
            });
        }

        /// <summary>
        /// Feeds a length prefix that claims far more than the target FixedString can hold,
        /// followed by that many bytes, and requires the read to clamp rather than overflow.
        /// </summary>
        private static unsafe void AssertFixedStringClamps(int capacity, ReadAction read)
        {
            int claimed = capacity * 4;
            var buffer = new NativeArray<byte>(2 + claimed, Allocator.Temp);
            try
            {
                byte* ptr = (byte*)buffer.GetUnsafePtr();
                var w = new NetShiftBitWriter(ptr, buffer.Length);
                w.WriteBits((uint)claimed, 16);
                for (int i = 0; i < claimed; i++) w.WriteBits((byte)'a', 8);
                w.Flush();

                var r = new NetShiftBitReader(ptr, w.BytesWritten);
                Assert.DoesNotThrow(() => read(ref r),
                    "An over-long length prefix from an untrusted stream must clamp, not overflow the fixed buffer.");
            }
            finally
            {
                buffer.Dispose();
            }
        }

        /// <summary>
        /// The structural fact that makes the three historical divergences impossible to
        /// reintroduce: there is only one codec.
        ///
        /// Asserting this rather than comparing two encodings byte-for-byte, because with a single
        /// implementation any such comparison is tautological — it would encode the same thing
        /// twice and pass no matter what. What can still regress is someone adding a second
        /// byte-aligned codec family back onto NetShiftCompressionUtils, which is exactly where the
        /// previous two lived. That fails here.
        /// </summary>
        [Test]
        public void CompressionUtils_HoldsNoCodecOfItsOwn()
        {
            var codecMethods = typeof(NetShiftCompressionUtils)
                .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .Where(m => m.Name.StartsWith("Write") || m.Name.StartsWith("Read"))
                .Select(m => m.Name)
                .ToArray();

            Assert.IsEmpty(codecMethods,
                "NetShiftCompressionUtils held two full codec implementations - one per stream type - and they " +
                "diverged three times in ways that each shipped as a wire-compatibility bug. Encoding now lives " +
                "only on NetShiftBitWriter/NetShiftBitReader. These reappeared: " + string.Join(", ", codecMethods));
        }
    }
}
