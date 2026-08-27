// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;
using System.Runtime.CompilerServices;
using Unity.Burst;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    [BurstCompile]
    public unsafe struct NetShiftBitWriter : IDisposable
    {
        private byte* _buffer;
        private int _capacityBytes;
        private int _bytePosition;
        private ulong _scratch;
        private int _scratchBits;

        public bool IsFailed { get; private set; }

        public NetShiftBitWriter(byte* buffer, int capacityBytes)
        {
            _buffer = buffer;
            _capacityBytes = capacityBytes;
            _bytePosition = 0;
            _scratch = 0;
            _scratchBits = 0;
            IsFailed = false;
        }

        public int BytesWritten => _bytePosition + ((_scratchBits + 7) >> 3);
        public int BitsWritten => (_bytePosition << 3) + _scratchBits;

        /// <summary>
        /// Bits still writable before the buffer overflows. The generated codecs use this to decide
        /// whether a field fits, in place of the byte-granular `writer.Length` checks they used
        /// when the state path was byte-aligned.
        /// </summary>
        public int BitsRemaining => ((_capacityBytes - _bytePosition) << 3) - _scratchBits;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteBits(uint value, int numBits)
        {
            if (numBits <= 0) return;
            ulong v = value & ((1ul << numBits) - 1);
            _scratch |= (v << _scratchBits);
            _scratchBits += numBits;
            
            while (_scratchBits >= 8)
            {
                if (_bytePosition < _capacityBytes)
                {
                    _buffer[_bytePosition++] = (byte)_scratch;
                }
                else
                {
                    if (!IsFailed)
                    {
                        IsFailed = true;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                        UnityEngine.Debug.LogError($"[NetShiftBitWriter] Buffer overflow! Exceeded capacity of {_capacityBytes} bytes.");
#endif
                    }
                }
                _scratch >>= 8;
                _scratchBits -= 8;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteBool(bool value)
        {
            WriteBits(value ? 1u : 0u, 1);
        }

        /// <summary>
        /// WriteBits takes a uint, so a width above 32 has to be split. The low half goes first,
        /// matching the little-endian order WriteBits already uses within a word.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteBits64(ulong value, int numBits)
        {
            if (numBits <= 0) return;
            if (numBits <= 32)
            {
                WriteBits((uint)value, numBits);
                return;
            }
            WriteBits((uint)value, 32);
            WriteBits((uint)(value >> 32), numBits - 32);
        }

        // Width-named primitives so the generated codecs read the same on the bit path as they did
        // on the byte-aligned one. These are the only difference between the two: the same logical
        // field now costs exactly its declared width instead of being rounded up to a byte.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteByte(byte value) => WriteBits(value, 8);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteUShort(ushort value) => WriteBits(value, 16);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteUInt(uint value) => WriteBits(value, 32);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteULong(ulong value) => WriteBits64(value, 64);

        /// <summary>
        /// Full-precision float, as its raw IEEE-754 bits. Use WriteQuantizedFloat wherever the
        /// value has a declared range - this spends all 32 bits unconditionally.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteFloat(float value)
        {
            WriteBits(*(uint*)&value, 32);
        }

        /// <summary>
        /// Copies raw bytes. Takes the aligned fast path only when the scratch is empty; otherwise
        /// every byte has to be shifted across the current bit offset one at a time.
        /// </summary>
        public void WriteBytesUnsafe(byte* src, int count)
        {
            if (count <= 0) return;

            if (_scratchBits == 0)
            {
                if (_bytePosition + count <= _capacityBytes)
                {
                    Unity.Collections.LowLevel.Unsafe.UnsafeUtility.MemCpy(_buffer + _bytePosition, src, count);
                    _bytePosition += count;
                    return;
                }

                if (!IsFailed)
                {
                    IsFailed = true;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                    UnityEngine.Debug.LogError($"[NetShiftBitWriter] Buffer overflow writing {count} bytes! Exceeded capacity of {_capacityBytes} bytes.");
#endif
                }
                return;
            }

            for (int i = 0; i < count; i++)
            {
                WriteBits(src[i], 8);
            }
        }

        /// <summary>
        /// ZigZag varint, bit-for-bit identical to the NetShiftCompressionUtils encoding the state
        /// path used before - the groups are just no longer forced onto byte boundaries.
        /// </summary>
        public void WriteVarInt32(int value)
        {
            uint uval = (uint)((value << 1) ^ (value >> 31));
            while (uval >= 0x80)
            {
                WriteBits((uval & 0x7F) | 0x80, 8);
                uval >>= 7;
            }
            WriteBits(uval, 8);
        }

        public void Flush()
        {
            if (_scratchBits > 0)
            {
                if (_bytePosition < _capacityBytes)
                {
                    _buffer[_bytePosition++] = (byte)_scratch;
                }
                else
                {
                    if (!IsFailed)
                    {
                        IsFailed = true;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                        UnityEngine.Debug.LogError($"[NetShiftBitWriter] Buffer overflow during Flush! Exceeded capacity of {_capacityBytes} bytes.");
#endif
                    }
                }
                _scratch = 0;
                _scratchBits = 0;
            }
        }
        
        public void Dispose()
        {
            Flush();
        }

        [BurstCompile]
        public void WriteQuantizedFloat(float value, float min, float max, float precision)
        {
            // QuantizeFloat clamps, so an out-of-range value arrives in range and plausible rather
            // than failing. This is the only thing that says so. It rode on the byte-aligned
            // WriteQuantizedFloat before that codec was retired.
            NetShiftCompressionUtils.WarnIfOutOfQuantizationBounds(value, min, max);

            uint maxVal = NetShiftCompressionMath.GetMaxVal(min, max, precision);
            uint quantized = NetShiftCompressionMath.QuantizeFloat(value, min, max, maxVal);
            int bits = NetShiftCompressionMath.GetRequiredBits(maxVal);
            WriteBits(quantized, bits);
        }

        [BurstCompile]
        public void WriteQuantizedVector3(in UnityEngine.Vector3 value, float minX, float maxX, float minY, float maxY, float minZ, float maxZ, float precision)
        {
            WriteQuantizedFloat(value.x, minX, maxX, precision);
            WriteQuantizedFloat(value.y, minY, maxY, precision);
            WriteQuantizedFloat(value.z, minZ, maxZ, precision);
        }
        
        [BurstCompile]
        public void WriteQuantizedVector2(in UnityEngine.Vector2 value, float minX, float maxX, float minY, float maxY, float precision)
        {
            WriteQuantizedFloat(value.x, minX, maxX, precision);
            WriteQuantizedFloat(value.y, minY, maxY, precision);
        }
        
        [BurstCompile]
        public void WriteNormalizedVector3(in UnityEngine.Vector3 v)
        {
            NetShiftCompressionMath.CompressNormalizedVector3(in v, out uint bx, out uint by);
            WriteBits(bx, 8);
            WriteBits(by, 8);
        }

        [BurstCompile]
        public void WriteNormalizedVector2(in UnityEngine.Vector2 v)
        {
            uint b = NetShiftCompressionMath.CompressNormalizedVector2(in v);
            WriteBits(b, 8);
        }
        
        // Length prefix then UTF-8 payload, matching the byte-aligned twin in
        // NetShiftCompressionUtils. Length stays a full ushort rather than being narrowed to the
        // capacity's bit width, so the reader's clamp still sees an over-long claim as over-long
        // instead of having it silently wrap into a plausible one.
        public void WriteFixedString32(in Unity.Collections.FixedString32Bytes value)
        {
            int len = value.Length;
            WriteBits((ushort)len, 16);
            if (len > 0) WriteBytesUnsafe(value.GetUnsafePtr(), len);
        }

        public void WriteFixedString64(in Unity.Collections.FixedString64Bytes value)
        {
            int len = value.Length;
            WriteBits((ushort)len, 16);
            if (len > 0) WriteBytesUnsafe(value.GetUnsafePtr(), len);
        }

        public void WriteFixedString128(in Unity.Collections.FixedString128Bytes value)
        {
            int len = value.Length;
            WriteBits((ushort)len, 16);
            if (len > 0) WriteBytesUnsafe(value.GetUnsafePtr(), len);
        }

        public void WriteFixedString512(in Unity.Collections.FixedString512Bytes value)
        {
            int len = value.Length;
            WriteBits((ushort)len, 16);
            if (len > 0) WriteBytesUnsafe(value.GetUnsafePtr(), len);
        }

        [BurstCompile]
        public void WriteCompressedRotation(in UnityEngine.Quaternion rot)
        {
            uint packed = NetShiftCompressionMath.CompressRotation(in rot);
            WriteBits(packed & 3u, 2); // largestIndex
            WriteBits((packed >> 2) & 1023u, 10); // iA
            WriteBits((packed >> 12) & 1023u, 10); // iB
            WriteBits((packed >> 22) & 1023u, 10); // iC
        }

        // ==================================================================
        // Value-delta encodings
        //
        // A dirty-mask bit says a field changed; it never says by how much, so a moving entity paid
        // its field's full quantized width on every snapshot. These spend the DIFFERENCE against the
        // baseline both sides already hold, behind a magnitude header giving the bit width — the
        // shape of Unreal's SerializePackedVector: one header for the whole vector, then only that
        // many bits per component.
        //
        // THE INVARIANT, because nothing else in the protocol has this failure mode. The difference
        // is taken in the QUANTIZED INTEGER domain, never in floats. The server holds its baseline
        // at full precision and the client holds the dequantized value it decoded, so the client
        // recovers the server's integer with quantize(dequantize(q)) — and the two sides' baselines
        // agree if and only if that is the identity. Where it is not, they part company by the
        // rounding error and every later delta compounds it, forever. It is proved exhaustively,
        // over every representable q of every configuration these emit, by
        // BitPackedCodecTests.Quantizers_AreExactUnderDequantizeThenQuantize_Exhaustively.
        //
        // Each encoding is a strict superset of its absolute twin: the header reserves one code
        // meaning "the absolute value follows", so a teleport costs the header rather than an
        // unbounded delta, and the decoder can always be told to ignore its baseline.
        // ==================================================================

        /// <summary>
        /// Writes <paramref name="value"/> as a magnitude-headed difference from
        /// <paramref name="baseline"/>. Mirrored by
        /// <see cref="NetShiftBitReader.ReadQuantizedVector3Delta"/>.
        /// </summary>
        [BurstCompile]
        public void WriteQuantizedVector3Delta(in UnityEngine.Vector3 value, in UnityEngine.Vector3 baseline,
            float minX, float maxX, float minY, float maxY, float minZ, float maxZ, float precision)
        {
            NetShiftCompressionUtils.WarnIfOutOfQuantizationBounds(value.x, minX, maxX);
            NetShiftCompressionUtils.WarnIfOutOfQuantizationBounds(value.y, minY, maxY);
            NetShiftCompressionUtils.WarnIfOutOfQuantizationBounds(value.z, minZ, maxZ);

            uint maxValX = NetShiftCompressionMath.GetMaxVal(minX, maxX, precision);
            uint maxValY = NetShiftCompressionMath.GetMaxVal(minY, maxY, precision);
            uint maxValZ = NetShiftCompressionMath.GetMaxVal(minZ, maxZ, precision);
            int bitsX = NetShiftCompressionMath.GetRequiredBits(maxValX);
            int bitsY = NetShiftCompressionMath.GetRequiredBits(maxValY);
            int bitsZ = NetShiftCompressionMath.GetRequiredBits(maxValZ);

            uint qx = NetShiftCompressionMath.QuantizeFloat(value.x, minX, maxX, maxValX);
            uint qy = NetShiftCompressionMath.QuantizeFloat(value.y, minY, maxY, maxValY);
            uint qz = NetShiftCompressionMath.QuantizeFloat(value.z, minZ, maxZ, maxValZ);

            ulong zx = NetShiftCompressionMath.ZigZagDelta(
                qx, NetShiftCompressionMath.QuantizeFloat(baseline.x, minX, maxX, maxValX));
            ulong zy = NetShiftCompressionMath.ZigZagDelta(
                qy, NetShiftCompressionMath.QuantizeFloat(baseline.y, minY, maxY, maxValY));
            ulong zz = NetShiftCompressionMath.ZigZagDelta(
                qz, NetShiftCompressionMath.QuantizeFloat(baseline.z, minZ, maxZ, maxValZ));

            int widest = bitsX > bitsY ? bitsX : bitsY;
            if (bitsZ > widest) widest = bitsZ;
            int headerBits = NetShiftCompressionMath.DeltaHeaderBits(widest);

            int w = NetShiftCompressionMath.MagnitudeBits64(zx);
            int wy = NetShiftCompressionMath.MagnitudeBits64(zy);
            if (wy > w) w = wy;
            int wz = NetShiftCompressionMath.MagnitudeBits64(zz);
            if (wz > w) w = wz;

            // Both branches pay the header, so the choice is purely payload against payload.
            if (3 * w <= bitsX + bitsY + bitsZ)
            {
                WriteBits((uint)w, headerBits);
                WriteBits64(zx, w);
                WriteBits64(zy, w);
                WriteBits64(zz, w);
            }
            else
            {
                WriteBits((uint)NetShiftCompressionMath.DeltaAbsoluteCode(widest), headerBits);
                WriteBits(qx, bitsX);
                WriteBits(qy, bitsY);
                WriteBits(qz, bitsZ);
            }
        }

        /// <summary>2D twin of <see cref="WriteQuantizedVector3Delta"/>.</summary>
        [BurstCompile]
        public void WriteQuantizedVector2Delta(in UnityEngine.Vector2 value, in UnityEngine.Vector2 baseline,
            float minX, float maxX, float minY, float maxY, float precision)
        {
            NetShiftCompressionUtils.WarnIfOutOfQuantizationBounds(value.x, minX, maxX);
            NetShiftCompressionUtils.WarnIfOutOfQuantizationBounds(value.y, minY, maxY);

            uint maxValX = NetShiftCompressionMath.GetMaxVal(minX, maxX, precision);
            uint maxValY = NetShiftCompressionMath.GetMaxVal(minY, maxY, precision);
            int bitsX = NetShiftCompressionMath.GetRequiredBits(maxValX);
            int bitsY = NetShiftCompressionMath.GetRequiredBits(maxValY);

            uint qx = NetShiftCompressionMath.QuantizeFloat(value.x, minX, maxX, maxValX);
            uint qy = NetShiftCompressionMath.QuantizeFloat(value.y, minY, maxY, maxValY);

            ulong zx = NetShiftCompressionMath.ZigZagDelta(
                qx, NetShiftCompressionMath.QuantizeFloat(baseline.x, minX, maxX, maxValX));
            ulong zy = NetShiftCompressionMath.ZigZagDelta(
                qy, NetShiftCompressionMath.QuantizeFloat(baseline.y, minY, maxY, maxValY));

            int widest = bitsX > bitsY ? bitsX : bitsY;
            int headerBits = NetShiftCompressionMath.DeltaHeaderBits(widest);

            int w = NetShiftCompressionMath.MagnitudeBits64(zx);
            int wy = NetShiftCompressionMath.MagnitudeBits64(zy);
            if (wy > w) w = wy;

            if (2 * w <= bitsX + bitsY)
            {
                WriteBits((uint)w, headerBits);
                WriteBits64(zx, w);
                WriteBits64(zy, w);
            }
            else
            {
                WriteBits((uint)NetShiftCompressionMath.DeltaAbsoluteCode(widest), headerBits);
                WriteBits(qx, bitsX);
                WriteBits(qy, bitsY);
            }
        }

        /// <summary>
        /// Bits the rotation delta's magnitude header occupies. The three smallest-three components
        /// are 10 bits each, so a zigzagged difference needs at most 11 and the header has to carry
        /// 0..11. There is no absolute ESCAPE CODE here - the mode bit ahead of it is the escape.
        /// </summary>
        internal const int RotationDeltaHeaderBits = 4;

        /// <summary>
        /// Widest delta the rotation header will take before the absolute form is cheaper. Delta
        /// costs <c>1 + 2 + 4 + 3w</c> against the absolute form's <c>1 + 32</c>.
        /// </summary>
        internal const int RotationDeltaMaxWidth = 8;

        /// <summary>
        /// Writes <paramref name="rot"/> as a difference from <paramref name="baseline"/> in
        /// smallest-three space.
        ///
        /// <para><b>The axis goes on the wire, and that is what makes this safe.</b> The natural
        /// encoding would omit it — the reader could recompress its baseline quaternion and read the
        /// axis off that — and it would be wrong. The omitted component and the largest transmitted
        /// one can tie, ties break toward the lower index, and a decompress/recompress round trip is
        /// therefore free to pick a different axis and produce a completely different triple. Two
        /// bits removes the ambiguity: the reader projects its baseline at the axis it is told, where
        /// <c>DecompressRotation</c> left a non-negative component, so the sign normalisation is the
        /// identity and each component re-quantizes to the integer it was decoded from.</para>
        ///
        /// <para>A record whose baseline sat on a different axis takes the absolute form. That is one
        /// bit worse than <see cref="WriteCompressedRotation"/> and it is the correct trade: the
        /// alternative is a delta between two triples that do not describe the same three
        /// components.</para>
        /// </summary>
        [BurstCompile]
        public void WriteCompressedRotationDelta(in UnityEngine.Quaternion rot, in UnityEngine.Quaternion baseline)
        {
            uint packed = NetShiftCompressionMath.CompressRotation(in rot);
            uint packedBase = NetShiftCompressionMath.CompressRotation(in baseline);
            uint axis = packed & 3u;

            ulong za = 0ul, zb = 0ul, zc = 0ul;
            int w = 0;
            bool asDelta = (packedBase & 3u) == axis;
            if (asDelta)
            {
                za = NetShiftCompressionMath.ZigZagDelta((packed >> 2) & 1023u, (packedBase >> 2) & 1023u);
                zb = NetShiftCompressionMath.ZigZagDelta((packed >> 12) & 1023u, (packedBase >> 12) & 1023u);
                zc = NetShiftCompressionMath.ZigZagDelta((packed >> 22) & 1023u, (packedBase >> 22) & 1023u);

                w = NetShiftCompressionMath.MagnitudeBits64(za);
                int wb = NetShiftCompressionMath.MagnitudeBits64(zb);
                if (wb > w) w = wb;
                int wc = NetShiftCompressionMath.MagnitudeBits64(zc);
                if (wc > w) w = wc;

                asDelta = w <= RotationDeltaMaxWidth;
            }

            if (asDelta)
            {
                WriteBits(1u, 1);
                WriteBits(axis, 2);
                WriteBits((uint)w, RotationDeltaHeaderBits);
                WriteBits64(za, w);
                WriteBits64(zb, w);
                WriteBits64(zc, w);
            }
            else
            {
                WriteBits(0u, 1);
                WriteBits(axis, 2);
                WriteBits((packed >> 2) & 1023u, 10);
                WriteBits((packed >> 12) & 1023u, 10);
                WriteBits((packed >> 22) & 1023u, 10);
            }
        }

        /// <summary>
        /// ZigZag varint of <c>value - baseline</c>. Exact by construction — this is integer
        /// arithmetic with no quantizer in it — and wrapping is deliberate, since the reader adds
        /// the same wrapped difference back.
        /// </summary>
        public void WriteVarInt32Delta(int value, int baseline)
        {
            WriteVarInt32(unchecked(value - baseline));
        }
    }
}
