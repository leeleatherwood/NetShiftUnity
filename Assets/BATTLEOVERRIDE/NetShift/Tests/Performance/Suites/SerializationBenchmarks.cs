using NUnit.Framework;
using Unity.Collections;
using Unity.PerformanceTesting;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using Unity.Collections.LowLevel.Unsafe;

namespace BATTLEOVERRIDE.NetShift.PerformanceTests
{
    /// <summary>
    /// Micro-benchmarks for NetShift serialization and compression utilities.
    /// These test pure functions — no harness, no server, no transport.
    /// Each iteration writes and reads 1000 values to measure round-trip throughput.
    ///
    /// Driven through NetShiftBitWriter/NetShiftBitReader, which is now the only codec: the
    /// byte-aligned DataStream and NetData halves these used to measure were two more
    /// implementations of the same encodings, and they are gone.
    /// </summary>
    [TestFixture]
    public class SerializationBenchmarks
    {
        private const int ValuesPerIteration = 1000;

        // Quantization parameters
        private const float QuantMin = -500f;
        private const float QuantMax = 500f;
        private const float QuantPrecision = 0.01f;

        // Pre-generated test data (deterministic)
        private float[] _testFloats;
        private Quaternion[] _testQuaternions;
        private int[] _testVarInts;

        /// <summary>
        /// Round-trips one value of every encoding these benchmarks time, and asserts it comes
        /// back.
        ///
        /// A micro-benchmark round-tripping into a fixed buffer has exactly one silent failure
        /// mode: the buffer is too small, <c>NetShiftBitWriter</c> sets <c>IsFailed</c> and starts
        /// discarding writes, the reader walks an empty buffer, and the loop gets FASTER — so the
        /// benchmark reports an improvement for a codec that stopped encoding. Nothing else in this
        /// file would notice, because none of it looks at the values.
        ///
        /// Run before the measurements rather than inside them, so the assertions cost nothing in
        /// the timed region.
        /// </summary>
        [Test]
        public unsafe void Codecs_RoundTripBeforeAnythingIsTimed()
        {
            var buffer = new NativeArray<byte>(64, Allocator.Temp);
            byte* ptr = (byte*)buffer.GetUnsafePtr();

            const float sampleFloat = 123.456f;
            var sampleRotation = Quaternion.Euler(23f, 145f, 261f);
            const int sampleVarInt = -98765;

            var writer = new NetShiftBitWriter(ptr, buffer.Length);
            writer.WriteQuantizedFloat(sampleFloat, QuantMin, QuantMax, QuantPrecision);
            writer.WriteCompressedRotation(in sampleRotation);
            writer.WriteVarInt32(sampleVarInt);
            writer.Flush();

            Assert.IsFalse(writer.IsFailed,
                "The writer overflowed its buffer. Every benchmark below would be timing a writer " +
                "that discards its input and a reader with nothing to read.");
            Assert.Greater(writer.BytesWritten, 0, "Three encoded values produced zero bytes.");

            var reader = new NetShiftBitReader(ptr, writer.BytesWritten);
            float readFloat = reader.ReadQuantizedFloat(QuantMin, QuantMax, QuantPrecision);
            reader.ReadCompressedRotation(out var readRotation);
            reader.ReadVarInt32(out int readVarInt);

            Assert.IsFalse(reader.IsFailed, "The reader ran off the end of what the writer produced.");

            Assert.AreEqual(sampleFloat, readFloat, QuantPrecision,
                "Quantized float did not survive the round trip within its declared precision.");
            Assert.AreEqual(sampleVarInt, readVarInt, "VarInt32 did not survive the round trip.");

            // Smallest-three stores 3 components at 10 bits each over +/-1/sqrt(2), so the worst
            // case per component is about 0.0014; q and -q are the same rotation, so compare the
            // angle rather than the components.
            float angle = Quaternion.Angle(sampleRotation, readRotation);
            Assert.Less(angle, 0.5f,
                $"Compressed rotation came back {angle} degrees away from the original.");

            buffer.Dispose();
        }

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            // Use deterministic RNG for reproducible benchmarks
            var rng = new System.Random(42);

            _testFloats = new float[ValuesPerIteration];
            _testQuaternions = new Quaternion[ValuesPerIteration];
            _testVarInts = new int[ValuesPerIteration];

            for (int i = 0; i < ValuesPerIteration; i++)
            {
                _testFloats[i] = (float)(rng.NextDouble() * (QuantMax - QuantMin) + QuantMin);

                _testQuaternions[i] = Quaternion.Euler(
                    (float)(rng.NextDouble() * 360.0),
                    (float)(rng.NextDouble() * 360.0),
                    (float)(rng.NextDouble() * 360.0)
                );

                // Mix of small, medium, and large values to exercise VarInt encoding
                _testVarInts[i] = rng.Next(-100000, 100000);
            }
        }

        [Test, Performance]
        public unsafe void QuantizedFloat_WriteRead()
        {
            bool anyFailed = false;
            Measure.Method(() =>
            {
                // ~17 bits per value at this range/precision. 1000 values fits well inside
                // 4 bytes each.
                var buffer = new NativeArray<byte>(ValuesPerIteration * 4, Allocator.Temp);
                byte* ptr = (byte*)buffer.GetUnsafePtr();

                var writer = new NetShiftBitWriter(ptr, buffer.Length);
                for (int i = 0; i < ValuesPerIteration; i++)
                {
                    writer.WriteQuantizedFloat(_testFloats[i], QuantMin, QuantMax, QuantPrecision);
                }
                writer.Flush();

                var reader = new NetShiftBitReader(ptr, writer.BytesWritten);
                for (int i = 0; i < ValuesPerIteration; i++)
                {
                    reader.ReadQuantizedFloat(QuantMin, QuantMax, QuantPrecision);
                }

                anyFailed |= writer.IsFailed | reader.IsFailed;
                buffer.Dispose();
            })
            .WarmupCount(10)
            .MeasurementCount(100)
            .Run();

            Assert.IsFalse(anyFailed,
                "The codec ran out of buffer during a measured iteration, so part of the run timed " +
                "a writer discarding its input rather than encoding it.");
        }

        [Test, Performance]
        public unsafe void SmallestThreeQuaternion_WriteRead()
        {
            bool anyFailed = false;
            Measure.Method(() =>
            {
                // Smallest-three: 2 bits of index plus 3 x 10 bits = 32 bits per quaternion.
                var buffer = new NativeArray<byte>(ValuesPerIteration * 4, Allocator.Temp);
                byte* ptr = (byte*)buffer.GetUnsafePtr();

                var writer = new NetShiftBitWriter(ptr, buffer.Length);
                for (int i = 0; i < ValuesPerIteration; i++)
                {
                    writer.WriteCompressedRotation(in _testQuaternions[i]);
                }
                writer.Flush();

                var reader = new NetShiftBitReader(ptr, writer.BytesWritten);
                for (int i = 0; i < ValuesPerIteration; i++)
                {
                    reader.ReadCompressedRotation(out _);
                }

                anyFailed |= writer.IsFailed | reader.IsFailed;
                buffer.Dispose();
            })
            .WarmupCount(10)
            .MeasurementCount(100)
            .Run();

            Assert.IsFalse(anyFailed,
                "The codec ran out of buffer during a measured iteration, so part of the run timed " +
                "a writer discarding its input rather than encoding it.");
        }

        /// <summary>
        /// Benchmarks VarInt32 (ZigZag) encoding round-trip as a proxy for
        /// delta bitmask serialization. The actual delta bitmask logic is internal
        /// to the snapshot broadcaster and not directly accessible as a standalone
        /// function. VarInt32 is the underlying primitive used for delta-encoded
        /// field indices, so this measures the core serialization cost.
        /// </summary>
        [Test, Performance]
        public unsafe void VarInt32_WriteRead()
        {
            bool anyFailed = false;
            Measure.Method(() =>
            {
                // VarInt uses 1-5 groups of 8 bits per value. Worst case 5 * 1000 bytes.
                var buffer = new NativeArray<byte>(ValuesPerIteration * 5, Allocator.Temp);
                byte* ptr = (byte*)buffer.GetUnsafePtr();

                var writer = new NetShiftBitWriter(ptr, buffer.Length);
                for (int i = 0; i < ValuesPerIteration; i++)
                {
                    writer.WriteVarInt32(_testVarInts[i]);
                }
                writer.Flush();

                var reader = new NetShiftBitReader(ptr, writer.BytesWritten);
                for (int i = 0; i < ValuesPerIteration; i++)
                {
                    reader.ReadVarInt32(out _);
                }

                anyFailed |= writer.IsFailed | reader.IsFailed;
                buffer.Dispose();
            })
            .WarmupCount(10)
            .MeasurementCount(100)
            .Run();

            Assert.IsFalse(anyFailed,
                "The codec ran out of buffer during a measured iteration, so part of the run timed " +
                "a writer discarding its input rather than encoding it.");
        }
    }
}
