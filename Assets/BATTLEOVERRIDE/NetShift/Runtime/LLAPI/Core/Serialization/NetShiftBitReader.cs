// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System.Runtime.CompilerServices;
using Unity.Burst;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    [BurstCompile]
    public unsafe struct NetShiftBitReader
    {
        private byte* _buffer;
        private int _lengthBytes;
        private int _bytePosition;
        private ulong _scratch;
        private int _scratchBits;

        public bool IsFailed { get; private set; }

        public NetShiftBitReader(byte* buffer, int lengthBytes)
        {
            _buffer = buffer;
            _lengthBytes = lengthBytes;
            _bytePosition = 0;
            _scratch = 0;
            _scratchBits = 0;
            IsFailed = false;
        }
        
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint ReadBits(int numBits)
        {
            if (numBits <= 0) return 0;
            while (_scratchBits < numBits)
            {
                if (_bytePosition < _lengthBytes)
                {
                    _scratch |= ((ulong)_buffer[_bytePosition++] << _scratchBits);
                }
                else
                {
                    if (!IsFailed)
                    {
                        IsFailed = true;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                        UnityEngine.Debug.LogError($"[NetShiftBitReader] Buffer underflow! Attempted to read past length of {_lengthBytes} bytes.");
#endif
                    }
                    // Break out to avoid infinite loop when buffer is exhausted, returning 0 for remaining bits
                    break;
                }
                _scratchBits += 8;
            }
            uint value = (uint)(_scratch & ((1ul << numBits) - 1));
            _scratch >>= numBits;
            // Subtract only the bits we could actually read, preventing underflow
            _scratchBits -= numBits;
            if (_scratchBits < 0) _scratchBits = 0;
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ReadBool()
        {
            return ReadBits(1) != 0;
        }

        /// <summary>
        /// Bits still available. Every truncation guard in the generated codecs is expressed
        /// against this; on the byte-aligned path they compared GetBytesRead() + N against Length,
        /// which cannot express a field that occupies part of a byte.
        /// </summary>
        public int BitsRemaining => ((_lengthBytes - _bytePosition) << 3) + _scratchBits;

        public int BitsRead => (_bytePosition << 3) - _scratchBits;

        /// <summary>Mirror of <see cref="NetShiftBitWriter.WriteBits64"/> - low half first.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ulong ReadBits64(int numBits)
        {
            if (numBits <= 0) return 0;
            if (numBits <= 32) return ReadBits(numBits);
            ulong low = ReadBits(32);
            ulong high = ReadBits(numBits - 32);
            return low | (high << 32);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte ReadByte() => (byte)ReadBits(8);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ushort ReadUShort() => (ushort)ReadBits(16);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint ReadUInt() => ReadBits(32);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ulong ReadULong() => ReadBits64(64);

        /// <summary>Mirror of <see cref="NetShiftBitWriter.WriteFloat"/> - raw IEEE-754 bits.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float ReadFloat()
        {
            uint bits = ReadBits(32);
            return *(float*)&bits;
        }

        /// <summary>
        /// Reads raw bytes, taking the aligned fast path only when the scratch is empty. Reads
        /// beyond the window fill the destination with zeroes and set <see cref="IsFailed"/>
        /// rather than reading adjacent memory - the window is a bound, not a hint.
        /// </summary>
        public void ReadBytesUnsafe(byte* dst, int count)
        {
            if (count <= 0) return;

            if (_scratchBits == 0 && _bytePosition + count <= _lengthBytes)
            {
                Unity.Collections.LowLevel.Unsafe.UnsafeUtility.MemCpy(dst, _buffer + _bytePosition, count);
                _bytePosition += count;
                return;
            }

            for (int i = 0; i < count; i++)
            {
                dst[i] = (byte)ReadBits(8);
            }
        }

        /// <summary>
        /// ZigZag varint. Bounded to 5 groups for the same reason the byte-aligned twin is: a
        /// shift count above 31 is masked to its low 5 bits by the CLR, so an over-long encoding
        /// would alias bits back into the low word instead of being rejected.
        /// </summary>
        public void ReadVarInt32(out int value)
        {
            uint val = 0;
            int shift = 0;
            for (int i = 0; i < 5; i++)
            {
                if (BitsRemaining < 8)
                {
                    value = 0;
                    return;
                }
                byte b = (byte)ReadBits(8);
                val |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    value = (int)((val >> 1) ^ -(int)(val & 1));
                    return;
                }
                shift += 7;
            }
            value = 0;
        }

        [BurstCompile]
        public float ReadQuantizedFloat(float min, float max, float precision)
        {
            uint maxVal = NetShiftCompressionMath.GetMaxVal(min, max, precision);
            int bits = NetShiftCompressionMath.GetRequiredBits(maxVal);
            uint quantized = ReadBits(bits);
            return NetShiftCompressionMath.DequantizeFloat(quantized, min, max, maxVal);
        }

        [BurstCompile]
        public void ReadQuantizedVector3(float minX, float maxX, float minY, float maxY, float minZ, float maxZ, float precision, out UnityEngine.Vector3 value)
        {
            float x = ReadQuantizedFloat(minX, maxX, precision);
            float y = ReadQuantizedFloat(minY, maxY, precision);
            float z = ReadQuantizedFloat(minZ, maxZ, precision);
            value = new UnityEngine.Vector3(x, y, z);
        }
        
        [BurstCompile]
        public void ReadQuantizedVector2(float minX, float maxX, float minY, float maxY, float precision, out UnityEngine.Vector2 value)
        {
            float x = ReadQuantizedFloat(minX, maxX, precision);
            float y = ReadQuantizedFloat(minY, maxY, precision);
            value = new UnityEngine.Vector2(x, y);
        }
        
        [BurstCompile]
        public void ReadNormalizedVector3(out UnityEngine.Vector3 v)
        {
            uint bx = ReadBits(8);
            uint by = ReadBits(8);
            NetShiftCompressionMath.DecompressNormalizedVector3(bx, by, out v);
        }

        [BurstCompile]
        public void ReadNormalizedVector2(out UnityEngine.Vector2 v)
        {
            uint b = ReadBits(8);
            NetShiftCompressionMath.DecompressNormalizedVector2(b, out v);
        }
        
        /// <summary>
        /// Shared body for the FixedString readers. Clamps the claimed length to the buffer's real
        /// capacity and then to what the window still holds, and consumes any excess the claim
        /// promised so the stream stays aligned for whatever follows. Capacity is passed in because
        /// FixedStringNBytes.UTF8MaxLengthInBytes differs per width and is not 'N' - 32Bytes holds
        /// 29, which is the off-by-one that shipped once already.
        /// </summary>
        private int ReadFixedStringHeader(int capacity, out int originalLen)
        {
            originalLen = 0;
            if (BitsRemaining < 16) return 0;

            originalLen = (int)ReadBits(16);
            int len = originalLen;
            if (len > capacity)
            {
                len = capacity;
                NetShiftCompressionUtils.LogFixedStringTruncation(originalLen, capacity);
            }

            int available = BitsRemaining >> 3;
            if (len > available) len = available;
            return len < 0 ? 0 : len;
        }

        private void SkipFixedStringRemainder(int originalLen, int len)
        {
            int skip = originalLen - len;
            if (skip <= 0) return;
            int maxSkip = BitsRemaining >> 3;
            if (skip > maxSkip) skip = maxSkip;
            for (int i = 0; i < skip; i++) ReadBits(8);
        }

        public void ReadFixedString32(out Unity.Collections.FixedString32Bytes value)
        {
            value = default;
            int len = ReadFixedStringHeader(29, out int originalLen);
            if (len > 0)
            {
                value.Length = len;
                ReadBytesUnsafe(value.GetUnsafePtr(), len);
            }
            SkipFixedStringRemainder(originalLen, len);
        }

        public void ReadFixedString64(out Unity.Collections.FixedString64Bytes value)
        {
            value = default;
            int len = ReadFixedStringHeader(61, out int originalLen);
            if (len > 0)
            {
                value.Length = len;
                ReadBytesUnsafe(value.GetUnsafePtr(), len);
            }
            SkipFixedStringRemainder(originalLen, len);
        }

        public void ReadFixedString128(out Unity.Collections.FixedString128Bytes value)
        {
            value = default;
            int len = ReadFixedStringHeader(125, out int originalLen);
            if (len > 0)
            {
                value.Length = len;
                ReadBytesUnsafe(value.GetUnsafePtr(), len);
            }
            SkipFixedStringRemainder(originalLen, len);
        }

        public void ReadFixedString512(out Unity.Collections.FixedString512Bytes value)
        {
            value = default;
            int len = ReadFixedStringHeader(509, out int originalLen);
            if (len > 0)
            {
                value.Length = len;
                ReadBytesUnsafe(value.GetUnsafePtr(), len);
            }
            SkipFixedStringRemainder(originalLen, len);
        }

        [BurstCompile]
        public void ReadCompressedRotation(out UnityEngine.Quaternion rot)
        {
            uint largestIndex = ReadBits(2);
            uint iA = ReadBits(10);
            uint iB = ReadBits(10);
            uint iC = ReadBits(10);

            uint packed = largestIndex | (iA << 2) | (iB << 12) | (iC << 22);
            NetShiftCompressionMath.DecompressRotation(packed, out rot);
        }

        // ==================================================================
        // Value-delta decodings. Mirrors of the NetShiftBitWriter *Delta writers; see the block
        // comment there for the invariant that makes any of this safe.
        //
        // Every one of these re-derives the baseline's QUANTIZED integer from the dequantized float
        // it holds. That step is the whole scheme, and it is exact only because
        // quantize(dequantize(q)) == q for every representable q - proved exhaustively in
        // BitPackedCodecTests rather than argued here.
        // ==================================================================

        /// <summary>Mirror of <see cref="NetShiftBitWriter.WriteQuantizedVector3Delta"/>.</summary>
        [BurstCompile]
        public void ReadQuantizedVector3Delta(in UnityEngine.Vector3 baseline,
            float minX, float maxX, float minY, float maxY, float minZ, float maxZ, float precision,
            out UnityEngine.Vector3 value)
        {
            uint maxValX = NetShiftCompressionMath.GetMaxVal(minX, maxX, precision);
            uint maxValY = NetShiftCompressionMath.GetMaxVal(minY, maxY, precision);
            uint maxValZ = NetShiftCompressionMath.GetMaxVal(minZ, maxZ, precision);
            int bitsX = NetShiftCompressionMath.GetRequiredBits(maxValX);
            int bitsY = NetShiftCompressionMath.GetRequiredBits(maxValY);
            int bitsZ = NetShiftCompressionMath.GetRequiredBits(maxValZ);

            int widest = bitsX > bitsY ? bitsX : bitsY;
            if (bitsZ > widest) widest = bitsZ;
            int headerBits = NetShiftCompressionMath.DeltaHeaderBits(widest);
            int absoluteCode = NetShiftCompressionMath.DeltaAbsoluteCode(widest);

            int w = (int)ReadBits(headerBits);
            uint qx, qy, qz;
            // `>=` rather than `==`: the header has spare codes above the absolute one, and a
            // malformed stream landing on one must take a defined branch rather than a width the
            // writer could never have produced.
            if (w >= absoluteCode)
            {
                qx = ReadBits(bitsX);
                qy = ReadBits(bitsY);
                qz = ReadBits(bitsZ);
                if (qx > maxValX) qx = maxValX;
                if (qy > maxValY) qy = maxValY;
                if (qz > maxValZ) qz = maxValZ;
            }
            else
            {
                ulong zx = ReadBits64(w);
                ulong zy = ReadBits64(w);
                ulong zz = ReadBits64(w);
                qx = NetShiftCompressionMath.ApplyQuantizedDelta(
                    NetShiftCompressionMath.QuantizeFloat(baseline.x, minX, maxX, maxValX), zx, maxValX);
                qy = NetShiftCompressionMath.ApplyQuantizedDelta(
                    NetShiftCompressionMath.QuantizeFloat(baseline.y, minY, maxY, maxValY), zy, maxValY);
                qz = NetShiftCompressionMath.ApplyQuantizedDelta(
                    NetShiftCompressionMath.QuantizeFloat(baseline.z, minZ, maxZ, maxValZ), zz, maxValZ);
            }

            value = new UnityEngine.Vector3(
                NetShiftCompressionMath.DequantizeFloat(qx, minX, maxX, maxValX),
                NetShiftCompressionMath.DequantizeFloat(qy, minY, maxY, maxValY),
                NetShiftCompressionMath.DequantizeFloat(qz, minZ, maxZ, maxValZ));
        }

        /// <summary>Mirror of <see cref="NetShiftBitWriter.WriteQuantizedVector2Delta"/>.</summary>
        [BurstCompile]
        public void ReadQuantizedVector2Delta(in UnityEngine.Vector2 baseline,
            float minX, float maxX, float minY, float maxY, float precision,
            out UnityEngine.Vector2 value)
        {
            uint maxValX = NetShiftCompressionMath.GetMaxVal(minX, maxX, precision);
            uint maxValY = NetShiftCompressionMath.GetMaxVal(minY, maxY, precision);
            int bitsX = NetShiftCompressionMath.GetRequiredBits(maxValX);
            int bitsY = NetShiftCompressionMath.GetRequiredBits(maxValY);

            int widest = bitsX > bitsY ? bitsX : bitsY;
            int headerBits = NetShiftCompressionMath.DeltaHeaderBits(widest);
            int absoluteCode = NetShiftCompressionMath.DeltaAbsoluteCode(widest);

            int w = (int)ReadBits(headerBits);
            uint qx, qy;
            if (w >= absoluteCode)
            {
                qx = ReadBits(bitsX);
                qy = ReadBits(bitsY);
                if (qx > maxValX) qx = maxValX;
                if (qy > maxValY) qy = maxValY;
            }
            else
            {
                ulong zx = ReadBits64(w);
                ulong zy = ReadBits64(w);
                qx = NetShiftCompressionMath.ApplyQuantizedDelta(
                    NetShiftCompressionMath.QuantizeFloat(baseline.x, minX, maxX, maxValX), zx, maxValX);
                qy = NetShiftCompressionMath.ApplyQuantizedDelta(
                    NetShiftCompressionMath.QuantizeFloat(baseline.y, minY, maxY, maxValY), zy, maxValY);
            }

            value = new UnityEngine.Vector2(
                NetShiftCompressionMath.DequantizeFloat(qx, minX, maxX, maxValX),
                NetShiftCompressionMath.DequantizeFloat(qy, minY, maxY, maxValY));
        }

        /// <summary>
        /// Mirror of <see cref="NetShiftBitWriter.WriteCompressedRotationDelta"/>.
        ///
        /// The axis is read off the wire and used to project the baseline, never re-derived from it —
        /// see the writer for why recompressing the baseline quaternion is the one step of the
        /// smallest-three scheme that is allowed to disagree with itself.
        /// </summary>
        [BurstCompile]
        public void ReadCompressedRotationDelta(in UnityEngine.Quaternion baseline, out UnityEngine.Quaternion rot)
        {
            bool asDelta = ReadBits(1) != 0u;
            uint axis = ReadBits(2);
            uint iA, iB, iC;

            if (asDelta)
            {
                int w = (int)ReadBits(NetShiftBitWriter.RotationDeltaHeaderBits);
                ulong za = ReadBits64(w);
                ulong zb = ReadBits64(w);
                ulong zc = ReadBits64(w);

                NetShiftCompressionMath.ExtractRotationTripleAtAxis(
                    in baseline, axis, out uint bA, out uint bB, out uint bC);

                uint componentMax = NetShiftCompressionMath.RotationComponentMax;
                iA = NetShiftCompressionMath.ApplyQuantizedDelta(bA, za, componentMax);
                iB = NetShiftCompressionMath.ApplyQuantizedDelta(bB, zb, componentMax);
                iC = NetShiftCompressionMath.ApplyQuantizedDelta(bC, zc, componentMax);
            }
            else
            {
                iA = ReadBits(10);
                iB = ReadBits(10);
                iC = ReadBits(10);
            }

            uint packed = axis | (iA << 2) | (iB << 12) | (iC << 22);
            NetShiftCompressionMath.DecompressRotation(packed, out rot);
        }

        /// <summary>Mirror of <see cref="NetShiftBitWriter.WriteVarInt32Delta"/>.</summary>
        public void ReadVarInt32Delta(int baseline, out int value)
        {
            ReadVarInt32(out int delta);
            value = unchecked(baseline + delta);
        }
    }
}
