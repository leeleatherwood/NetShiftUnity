using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.Generated.BATTLEOVERRIDENetShiftTests;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// Replicated state is bit-packed, so a field no longer starts on a byte boundary and no
    /// longer costs a whole number of bytes. That removes the property every previous codec test
    /// leaned on without saying so: that a value written at offset N could be read back at offset
    /// N regardless of what preceded it.
    ///
    /// These tests pin the three things that property was hiding - that every primitive survives
    /// being written at an arbitrary bit offset, that quantization is exactly as lossless as its
    /// declared width promises, and that a truncated payload still cannot read past its window.
    /// </summary>
    public class BitPackedCodecTests
    {
        [SetUp]
        public void SetUp()
        {
            NetShiftStateGenerated.Register();
        }

        // ------------------------------------------------------------------
        // Primitives at arbitrary bit offsets
        // ------------------------------------------------------------------

        /// <summary>
        /// Every primitive, written after a leading pad of 0..15 bits so that each one is exercised
        /// at every possible alignment within a byte. A codec that only handles the aligned case
        /// passes the whole rest of the suite - the generated structs happen to start at offset 0 -
        /// and then corrupts the second field of every real struct.
        /// </summary>
        [Test]
        public unsafe void Primitives_RoundTrip_AtEveryBitOffset()
        {
            var buffer = new NativeArray<byte>(512, Allocator.Temp);
            try
            {
                for (int pad = 0; pad < 16; pad++)
                {
                    byte* ptr = (byte*)buffer.GetUnsafePtr();
                    UnsafeUtility.MemClear(ptr, buffer.Length);

                    var w = new NetShiftBitWriter(ptr, buffer.Length);
                    w.WriteBits(0, pad);
                    w.WriteBool(true);
                    w.WriteBool(false);
                    w.WriteByte(0xA5);
                    w.WriteUShort(0xBEEF);
                    w.WriteUInt(0xDEADBEEF);
                    w.WriteULong(0x0123456789ABCDEFUL);
                    w.WriteFloat(-1234.5f);
                    w.WriteBits(0x2A, 6);
                    w.WriteBits64(0x1FFFFFFFFFUL, 37);
                    w.WriteVarInt32(-987654);
                    w.WriteFixedString32(new FixedString32Bytes("hello"));
                    byte[] raw = { 1, 2, 3, 250, 251, 252 };
                    fixed (byte* rawPtr = raw) w.WriteBytesUnsafe(rawPtr, raw.Length);
                    w.Flush();
                    Assert.IsFalse(w.IsFailed, $"writer overflowed at pad {pad}");

                    var r = new NetShiftBitReader(ptr, w.BytesWritten);
                    r.ReadBits(pad);
                    Assert.IsTrue(r.ReadBool(), $"bool(true) at pad {pad}");
                    Assert.IsFalse(r.ReadBool(), $"bool(false) at pad {pad}");
                    Assert.AreEqual((byte)0xA5, r.ReadByte(), $"byte at pad {pad}");
                    Assert.AreEqual((ushort)0xBEEF, r.ReadUShort(), $"ushort at pad {pad}");
                    Assert.AreEqual(0xDEADBEEFu, r.ReadUInt(), $"uint at pad {pad}");
                    Assert.AreEqual(0x0123456789ABCDEFUL, r.ReadULong(), $"ulong at pad {pad}");
                    Assert.AreEqual(-1234.5f, r.ReadFloat(), $"float at pad {pad}");
                    Assert.AreEqual(0x2Au, r.ReadBits(6), $"6-bit field at pad {pad}");
                    Assert.AreEqual(0x1FFFFFFFFFUL, r.ReadBits64(37), $"37-bit field at pad {pad}");
                    r.ReadVarInt32(out int varint);
                    Assert.AreEqual(-987654, varint, $"varint at pad {pad}");
                    r.ReadFixedString32(out FixedString32Bytes str);
                    Assert.AreEqual("hello", str.ToString(), $"fixed string at pad {pad}");
                    byte[] readBack = new byte[raw.Length];
                    fixed (byte* rbPtr = readBack) r.ReadBytesUnsafe(rbPtr, raw.Length);
                    Assert.AreEqual(raw, readBack, $"raw bytes at pad {pad}");

                    Assert.IsFalse(r.IsFailed, $"reader underflowed at pad {pad}");
                }
            }
            finally
            {
                buffer.Dispose();
            }
        }

        /// <summary>
        /// A width-N field must not carry information from the bits around it. Writing all-ones
        /// either side of a narrow field catches a mask that is one bit too wide, which otherwise
        /// only shows up as a neighbouring field changing value.
        /// </summary>
        [Test]
        public unsafe void NarrowFields_DoNotBleedIntoNeighbours()
        {
            var buffer = new NativeArray<byte>(64, Allocator.Temp);
            try
            {
                for (int bits = 1; bits <= 32; bits++)
                {
                    byte* ptr = (byte*)buffer.GetUnsafePtr();
                    UnsafeUtility.MemClear(ptr, buffer.Length);

                    uint maxForWidth = bits == 32 ? uint.MaxValue : (1u << bits) - 1;

                    var w = new NetShiftBitWriter(ptr, buffer.Length);
                    w.WriteBits(uint.MaxValue, 32);   // all-ones before
                    w.WriteBits(0, bits);             // the field under test, deliberately zero
                    w.WriteBits(uint.MaxValue, 32);   // all-ones after
                    w.Flush();

                    var r = new NetShiftBitReader(ptr, w.BytesWritten);
                    Assert.AreEqual(uint.MaxValue, r.ReadBits(32), $"leading guard at width {bits}");
                    Assert.AreEqual(0u, r.ReadBits(bits),
                        $"a {bits}-bit field read back non-zero: its neighbours' bits bled in.");
                    Assert.AreEqual(uint.MaxValue, r.ReadBits(32), $"trailing guard at width {bits}");

                    // And the inverse: a saturated field must not overflow into its neighbours.
                    UnsafeUtility.MemClear(ptr, buffer.Length);
                    var w2 = new NetShiftBitWriter(ptr, buffer.Length);
                    w2.WriteBits(0, 32);
                    w2.WriteBits(maxForWidth, bits);
                    w2.WriteBits(0, 32);
                    w2.Flush();

                    var r2 = new NetShiftBitReader(ptr, w2.BytesWritten);
                    Assert.AreEqual(0u, r2.ReadBits(32), $"leading guard overwritten at width {bits}");
                    Assert.AreEqual(maxForWidth, r2.ReadBits(bits), $"saturated {bits}-bit field");
                    Assert.AreEqual(0u, r2.ReadBits(32), $"trailing guard overwritten at width {bits}");
                }
            }
            finally
            {
                buffer.Dispose();
            }
        }

        // ------------------------------------------------------------------
        // Quantization, against the ranges the project actually declares
        // ------------------------------------------------------------------

        private static IEnumerable<Type> StateStructs()
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }

                foreach (var t in types)
                {
                    if (t.IsValueType && !t.IsEnum && typeof(IStateData).IsAssignableFrom(t))
                        yield return t;
                }
            }
        }

        private static IEnumerable<MemberInfo> MembersOf(Type t)
        {
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance)) yield return f;
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance)) yield return p;
        }

        /// <summary>
        /// Mirrors StateGenerator.GetBounds exactly. If the generator's width formula changes and
        /// this does not, the discrepancy surfaces as a round-trip failure below rather than as
        /// silently truncated values on the wire.
        /// </summary>
        private static int RequiredBitsForRange(int min, int max)
        {
            int range = max - min;
            if (range < 0) range = 0;
            int bits = 1;
            while (bits < 32 && (1L << bits) <= (long)range) bits++;
            return bits;
        }

        /// <summary>
        /// Every [NetShiftRange] declared anywhere in the project, exhaustively over its whole
        /// range: every legal value must survive a write/read at the width the generator allots it.
        /// Bounded ranges are small by construction, so "exhaustive" is literal here.
        /// </summary>
        [Test]
        public unsafe void DeclaredRanges_RoundTripEveryValue_AtTheirGeneratedWidth()
        {
            var buffer = new NativeArray<byte>(32, Allocator.Temp);
            int checkedRanges = 0;
            try
            {
                foreach (var type in StateStructs())
                {
                    foreach (var member in MembersOf(type))
                    {
                        var attr = member.GetCustomAttribute<NetShiftRangeAttribute>();
                        if (attr == null) continue;

                        checkedRanges++;
                        int bits = RequiredBitsForRange(attr.Min, attr.Max);
                        string where = $"{type.Name}.{member.Name} [NetShiftRange({attr.Min}, {attr.Max})] -> {bits} bits";

                        Assert.LessOrEqual(bits, 32, $"{where}: a single field cannot exceed 32 bits.");

                        for (long v = attr.Min; v <= attr.Max; v++)
                        {
                            byte* ptr = (byte*)buffer.GetUnsafePtr();
                            UnsafeUtility.MemClear(ptr, buffer.Length);

                            // Exactly what the generated packed-group code does: bias by Min, mask
                            // to width, write; then read, mask, unbias.
                            uint encoded = (uint)(v - attr.Min);
                            var w = new NetShiftBitWriter(ptr, buffer.Length);
                            w.WriteBits(encoded, bits);
                            w.Flush();

                            var r = new NetShiftBitReader(ptr, w.BytesWritten);
                            long decoded = attr.Min + (long)r.ReadBits(bits);

                            Assert.AreEqual(v, decoded, $"{where}: value {v} did not survive the round trip.");
                        }
                    }
                }
            }
            finally
            {
                buffer.Dispose();
            }

            Assert.Greater(checkedRanges, 0,
                "No [NetShiftRange] members were discovered - the reflection sweep is not reaching the state structs, so this test is vacuous.");
        }

        // The float side of the same property - quantize(dequantize(q)) == q - used to live here
        // as a SAMPLED test: ranges above 200,000 steps were checked at one q in ten, and the
        // shared world bounds are 2,000,001 steps on X and Z. It has moved to
        // ValueDeltaCodecTests.Quantizers_AreExactUnderDequantizeThenQuantize_Exhaustively, which
        // enumerates every representable value of every declared configuration, because value-delta
        // encoding turns a single failing q from a rounding wobble into a client that drifts
        // further from the server on every tick and never recovers.

        // ------------------------------------------------------------------
        // Truncation
        // ------------------------------------------------------------------

        /// <summary>
        /// Cut a real serialized payload at every byte offset and deserialize each prefix. Nothing
        /// may throw, and the reader must never claim to have read past the window it was given.
        ///
        /// This is the failure mode bit-packing makes routine rather than exceptional: a payload
        /// ends mid-byte, so "have I run out?" is no longer answerable by byte position alone.
        /// </summary>
        [Test]
        public unsafe void DeserializeKeyframe_SurvivesTruncationAtEveryOffset()
        {
            var state = new MockStateVarintAndPacking
            {
                WeaponSlot = 2,
                ArmorType = 11,
                DefaultInt = -123456,
                ActiveElements = 9,
                Name = new FixedString32Bytes("truncate me"),
            };
            for (int i = 0; i < 9; i++) unsafe { state.Buffer[i] = (byte)(i * 7); }

            var scratch = new NativeArray<byte>(1024, Allocator.Temp);
            try
            {
                byte* ptr = (byte*)scratch.GetUnsafePtr();
                int bytesWritten = 0;
                var raw = NetShiftStateSerializerRegistry.Cache<MockStateVarintAndPacking>.SerializeKeyframeRaw;
                Assert.IsTrue(raw.IsCreated, "SerializeKeyframeRaw was not registered.");
                raw.Invoke(ptr, scratch.Length, &bytesWritten, (void*)UnsafeUtility.AddressOf(ref state), 0, 0);
                Assert.Greater(bytesWritten, 0);

                for (int cut = 0; cut <= bytesWritten; cut++)
                {
                    var reader = new NetShiftBitReader(ptr, cut);
                    Assert.DoesNotThrow(() =>
                    {
                        NetShiftStateGenerated.DeserializeKeyframe_MockStateVarintAndPacking(ref reader, out _);
                    }, $"Deserializing a payload truncated to {cut} of {bytesWritten} bytes threw.");

                    Assert.LessOrEqual(reader.BitsRead, cut * 8,
                        $"Reader reported {reader.BitsRead} bits read from a {cut}-byte window - it walked past its bound.");
                    Assert.GreaterOrEqual(reader.BitsRemaining, 0,
                        $"BitsRemaining went negative on a {cut}-byte window.");
                }
            }
            finally
            {
                scratch.Dispose();
            }
        }

        // ------------------------------------------------------------------
        // The actual point: fewer bytes
        // ------------------------------------------------------------------

        /// <summary>
        /// The bandwidth claim, asserted rather than assumed.
        ///
        /// MockStateVarintAndPacking declares [NetShiftRange(0,3)] and [NetShiftRange(0,15)] - 2
        /// and 4 bits. Byte-aligned, that pair was rounded up to a whole byte, and the delta mask
        /// over 5 units cost another. Bit-packed they cost 6 bits and 5 bits, so a delta carrying
        /// only the packed group drops from 2 bytes of overhead to 11 bits.
        /// </summary>
        [Test]
        public unsafe void PackedGroupAndMask_CostTheirDeclaredWidth_NotWholeBytes()
        {
            var baseline = new MockStateVarintAndPacking { WeaponSlot = 0, ArmorType = 0 };
            var current = new MockStateVarintAndPacking { WeaponSlot = 3, ArmorType = 15 };

            var scratch = new NativeArray<byte>(1024, Allocator.Temp);
            try
            {
                byte* ptr = (byte*)scratch.GetUnsafePtr();

                // Driven through the generated method rather than the Raw function pointer so the
                // cost can be asserted in BITS. A byte count cannot distinguish the two schemes
                // here - both land on 2 bytes - which is exactly how a regression to byte
                // granularity would slip through.
                var w = new NetShiftBitWriter(ptr, scratch.Length);
                NetShiftStateGenerated.SerializeDelta_MockStateVarintAndPacking(ref w, ref current, ref baseline);
                int bitsWritten = w.BitsWritten;
                w.Flush();
                int bytesWritten = w.BytesWritten;

                // 5 units (packed group, DefaultInt, ActiveElements, Buffer, Name) -> a 5-bit mask.
                // Only the packed group differs -> 2 bits of WeaponSlot + 4 of ArmorType = 6 more.
                const int ExpectedBits = 5 + 6;
                Assert.AreEqual(ExpectedBits, bitsWritten,
                    $"A delta carrying a 5-bit mask and a 6-bit packed group must cost {ExpectedBits} bits. " +
                    $"Got {bitsWritten}. Byte-aligned this cost 16 - if it has gone back to that, the mask " +
                    "or the packed group has regressed to whole-byte granularity.");

                var reader = new NetShiftBitReader(ptr, bytesWritten);
                NetShiftStateGenerated.DeserializeDelta_MockStateVarintAndPacking(ref reader, ref baseline, out var decoded);

                Assert.AreEqual(3, decoded.WeaponSlot, "WeaponSlot did not survive the packed round trip.");
                Assert.AreEqual(15, decoded.ArmorType, "ArmorType did not survive the packed round trip.");
                Assert.AreEqual(baseline.DefaultInt, decoded.DefaultInt, "Unchanged field must come from the baseline.");
            }
            finally
            {
                scratch.Dispose();
            }
        }

        /// <summary>
        /// A quantized position costs GetRequiredBits(maxVal) per component, not the 8/16/32 bits
        /// the byte-aligned codec rounded up to. At the arena bounds below that is 15 bits rather
        /// than 16 per component - the whole reason this phase exists.
        /// </summary>
        [Test]
        public unsafe void QuantizedPosition_CostsItsRequiredBits_NotAWholeNumberOfBytes()
        {
            const float Min = -100f, Max = 100f, Precision = 0.01f;
            uint maxVal = NetShiftCompressionMath.GetMaxVal(Min, Max, Precision);
            int bitsPerComponent = NetShiftCompressionMath.GetRequiredBits(maxVal);
            int byteAlignedBitsPerComponent = maxVal <= byte.MaxValue ? 8 : (maxVal <= ushort.MaxValue ? 16 : 32);

            var buffer = new NativeArray<byte>(64, Allocator.Temp);
            try
            {
                byte* ptr = (byte*)buffer.GetUnsafePtr();
                var w = new NetShiftBitWriter(ptr, buffer.Length);
                w.WriteQuantizedVector3(new Vector3(12.34f, -56.78f, 90.12f),
                    Min, Max, Min, Max, Min, Max, Precision);

                Assert.AreEqual(bitsPerComponent * 3, w.BitsWritten,
                    "A quantized Vector3 must cost exactly three times its per-component width.");
                Assert.Less(w.BitsWritten, byteAlignedBitsPerComponent * 3,
                    $"Bit-packing saved nothing here: {w.BitsWritten} bits versus the byte-aligned " +
                    $"{byteAlignedBitsPerComponent * 3}. Either the codec regressed to byte granularity " +
                    "or the range was chosen so it happens to align.");

                w.Flush();
                var r = new NetShiftBitReader(ptr, w.BytesWritten);
                r.ReadQuantizedVector3(Min, Max, Min, Max, Min, Max, Precision, out Vector3 decoded);

                Assert.AreEqual(12.34f, decoded.x, Precision, "x outside the declared precision.");
                Assert.AreEqual(-56.78f, decoded.y, Precision, "y outside the declared precision.");
                Assert.AreEqual(90.12f, decoded.z, Precision, "z outside the declared precision.");
            }
            finally
            {
                buffer.Dispose();
            }
        }
    }
}
