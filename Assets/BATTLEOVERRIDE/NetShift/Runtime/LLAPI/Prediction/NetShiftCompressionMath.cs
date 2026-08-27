// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

using Unity.Burst;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    [BurstCompile]
    public static class NetShiftCompressionMath
    {
        [BurstCompile]
        public static int GetRequiredBits(uint maxVal)
        {
            if (maxVal == 0) return 1;
            return 32 - Unity.Mathematics.math.lzcnt(maxVal);
        }

        [BurstCompile]
        public static uint GetMaxVal(float min, float max, float precision)
        {
            float range = max - min;
            float steps = range / precision;
            return (uint)UnityEngine.Mathf.CeilToInt(steps);
        }

        [BurstCompile]
        public static uint QuantizeFloat(float value, float min, float max, uint maxVal)
        {
            float range = max - min;
            float clamped = UnityEngine.Mathf.Clamp(value, min, max);
            float normalized = (clamped - min) / range;
            return (uint)UnityEngine.Mathf.RoundToInt(normalized * maxVal);
        }

        // ------------------------------------------------------------------
        // Value-delta support
        //
        // A delta record's dirty mask says WHETHER a field changed, never by how much, so a moving
        // entity paid its field's full quantized width every tick. These are the primitives the
        // generated delta codecs use to spend the DIFFERENCE instead, in the quantized integer
        // domain, behind a magnitude header (Unreal's SerializePackedVector shape).
        //
        // The integer domain is the whole safety argument. The server encodes
        // `quantize(current) - quantize(baseline)`; the client holds the baseline as the
        // DEQUANTIZED float, so it has to recover the same integer with
        // `quantize(dequantize(q))`. If that is not the identity the two sides' baselines part
        // company by the rounding error and every subsequent delta compounds it - a desync that
        // never heals rather than one bad frame. BitPackedCodecTests proves the identity
        // exhaustively over every representable q for every quantized configuration the codec emits.
        // ------------------------------------------------------------------

        /// <summary>
        /// Significant bits in <paramref name="value"/>, and 0 for zero.
        ///
        /// Deliberately NOT <see cref="GetRequiredBits"/>, which returns 1 for zero because a field
        /// still has to occupy a width. Here a zero delta must cost zero payload bits - that is the
        /// case a settled field lands in, and it is the largest single saving in the scheme.
        /// </summary>
        [BurstCompile]
        public static int MagnitudeBits(uint value)
        {
            return value == 0u ? 0 : 32 - Unity.Mathematics.math.lzcnt(value);
        }

        /// <summary>64-bit <see cref="MagnitudeBits"/>. A zigzagged delta can need one bit more than
        /// its field's absolute width, so a 32-bit field's delta does not fit in 32 bits.</summary>
        [BurstCompile]
        public static int MagnitudeBits64(ulong value)
        {
            return value == 0ul ? 0 : 64 - Unity.Mathematics.math.lzcnt(value);
        }

        /// <summary>
        /// ZigZag of <c>current - baseline</c> for two quantized values in <c>[0, maxVal]</c>.
        ///
        /// Widened to <c>long</c> before subtracting: both operands are <c>uint</c>, so the
        /// difference of two values a whole range apart overflows a signed 32-bit subtraction and
        /// wraps to a plausible small delta.
        /// </summary>
        [BurstCompile]
        public static ulong ZigZagDelta(uint current, uint baseline)
        {
            long d = (long)current - (long)baseline;
            return (ulong)((d << 1) ^ (d >> 63));
        }

        /// <summary>Inverse of <see cref="ZigZagDelta"/>.</summary>
        [BurstCompile]
        public static long UnZigZagDelta(ulong zigzag)
        {
            return (long)(zigzag >> 1) ^ -(long)(zigzag & 1ul);
        }

        /// <summary>
        /// Reconstructs a quantized value from a baseline and a zigzagged delta, clamped to the
        /// field's representable range.
        ///
        /// The clamp is a no-op on every record this codec produces - the writer's operands are both
        /// in range, so their difference cannot leave it - and exists for the malformed case. Letting
        /// a corrupt delta produce <c>q &gt; maxVal</c> would dequantize past the declared maximum,
        /// and that value re-quantizes to <c>maxVal</c> rather than to itself: the one way a client
        /// could hold a baseline the server cannot name, from inside a record that framed correctly.
        /// </summary>
        [BurstCompile]
        public static uint ApplyQuantizedDelta(uint baselineQuantized, ulong zigzag, uint maxVal)
        {
            long q = (long)baselineQuantized + UnZigZagDelta(zigzag);
            if (q < 0L) q = 0L;
            else if (q > (long)maxVal) q = maxVal;
            return (uint)q;
        }

        /// <summary>
        /// Width of the magnitude header for a group whose widest component occupies
        /// <paramref name="widestAbsoluteBits"/> bits.
        ///
        /// The header carries one of <c>widestAbsoluteBits + 3</c> codes: <c>0 ..
        /// widestAbsoluteBits + 1</c> are delta widths (the +1 is zigzag's sign bit), and
        /// <c>widestAbsoluteBits + 2</c> — see <see cref="DeltaAbsoluteCode"/> — says the payload is
        /// the absolute value instead. That escape is what bounds the worst case: without it a
        /// teleport across the whole world would spend the header AND a full-width delta on every
        /// component.
        /// </summary>
        [BurstCompile]
        public static int DeltaHeaderBits(int widestAbsoluteBits)
        {
            return MagnitudeBits((uint)(widestAbsoluteBits + 2));
        }

        /// <summary>Header code meaning "absolute value follows, not a delta".</summary>
        [BurstCompile]
        public static int DeltaAbsoluteCode(int widestAbsoluteBits)
        {
            return widestAbsoluteBits + 2;
        }

        [BurstCompile]
        public static float DequantizeFloat(uint quantized, float min, float max, uint maxVal)
        {
            float range = max - min;
            float normalized = (float)quantized / maxVal;
            return min + normalized * range;
        }

        [BurstCompile]
        public static void CompressNormalizedVector3(in UnityEngine.Vector3 v, out uint bx, out uint by)
        {
            float absSum = UnityEngine.Mathf.Abs(v.x) + UnityEngine.Mathf.Abs(v.y) + UnityEngine.Mathf.Abs(v.z);
            float x = 0f, y = 0f;
            if (absSum > 0f) { x = v.x / absSum; y = v.y / absSum; }
            if (v.z < 0f)
            {
                float rx = x; float ry = y;
                x = (1f - UnityEngine.Mathf.Abs(ry)) * (rx >= 0f ? 1f : -1f);
                y = (1f - UnityEngine.Mathf.Abs(rx)) * (ry >= 0f ? 1f : -1f);
            }
            bx = (uint)UnityEngine.Mathf.RoundToInt(((x + 1f) * 0.5f) * 255f);
            by = (uint)UnityEngine.Mathf.RoundToInt(((y + 1f) * 0.5f) * 255f);
        }

        [BurstCompile]
        public static void DecompressNormalizedVector3(uint bx, uint by, out UnityEngine.Vector3 result)
        {
            float x = ((float)bx / 255f) * 2f - 1f;
            float y = ((float)by / 255f) * 2f - 1f;
            float z = 1f - (UnityEngine.Mathf.Abs(x) + UnityEngine.Mathf.Abs(y));
            if (z < 0f)
            {
                float rx = x, ry = y;
                x = (1f - UnityEngine.Mathf.Abs(ry)) * (rx >= 0f ? 1f : -1f);
                y = (1f - UnityEngine.Mathf.Abs(rx)) * (ry >= 0f ? 1f : -1f);
            }
            result = new UnityEngine.Vector3(x, y, z).normalized;
        }

        [BurstCompile]
        public static uint CompressNormalizedVector2(in UnityEngine.Vector2 v)
        {
            float angle = UnityEngine.Mathf.Atan2(v.y, v.x);
            float normalized = (angle + UnityEngine.Mathf.PI) / (UnityEngine.Mathf.PI * 2f);
            return (uint)UnityEngine.Mathf.RoundToInt(normalized * 255f);
        }

        [BurstCompile]
        public static void DecompressNormalizedVector2(uint b, out UnityEngine.Vector2 result)
        {
            float normalized = (float)b / 255f;
            float angle = normalized * (UnityEngine.Mathf.PI * 2f) - UnityEngine.Mathf.PI;
            result = new UnityEngine.Vector2(UnityEngine.Mathf.Cos(angle), UnityEngine.Mathf.Sin(angle));
        }

        [BurstCompile]
        public static uint CompressRotation(in UnityEngine.Quaternion rot)
        {
            float x = rot.x, y = rot.y, z = rot.z, w = rot.w;
            float absX = UnityEngine.Mathf.Abs(x), absY = UnityEngine.Mathf.Abs(y), absZ = UnityEngine.Mathf.Abs(z), absW = UnityEngine.Mathf.Abs(w);
            int largestIndex = 0;
            float largestValue = absX;
            if (absY > largestValue) { largestIndex = 1; largestValue = absY; }
            if (absZ > largestValue) { largestIndex = 2; largestValue = absZ; }
            if (absW > largestValue) { largestIndex = 3; largestValue = absW; }

            SplitRotationAtAxis(x, y, z, w, largestIndex, out float a, out float b, out float c);

            uint iA = QuantizeRotationComponent(a);
            uint iB = QuantizeRotationComponent(b);
            uint iC = QuantizeRotationComponent(c);

            return ((uint)largestIndex) | (iA << 2) | (iB << 12) | (iC << 22);
        }

        /// <summary>Bits one smallest-three component occupies. Three of these plus a 2-bit axis
        /// index are the 32 bits <see cref="CompressRotation"/> packs.</summary>
        public const int RotationComponentBits = 10;

        /// <summary>Largest value <see cref="RotationComponentBits"/> can hold.</summary>
        public const uint RotationComponentMax = (1u << RotationComponentBits) - 1u;

        private const float RotationHalfSqrt2 = 0.70710678f;

        /// <summary>
        /// The three components other than <paramref name="largestIndex"/>, in ascending component
        /// order, sign-normalised so the omitted one is non-negative.
        ///
        /// Split out of <see cref="CompressRotation"/> because the value-delta reader needs exactly
        /// this projection at an axis it is TOLD rather than at one it picks. Re-deriving the axis
        /// from a decompressed quaternion is the one step of the smallest-three scheme that is not
        /// stable: the omitted component and the largest transmitted one can tie, and
        /// <see cref="CompressRotation"/> breaks ties toward the lower index — so a decompress /
        /// recompress round trip may legitimately choose a different axis and emit a completely
        /// different triple. Carrying the axis on the wire is what removes that from the problem.
        /// </summary>
        [BurstCompile]
        public static void SplitRotationAtAxis(float x, float y, float z, float w, int largestIndex,
            out float a, out float b, out float c)
        {
            float largestComp = x;
            if (largestIndex == 1) largestComp = y;
            else if (largestIndex == 2) largestComp = z;
            else if (largestIndex == 3) largestComp = w;
            float sign = largestComp < 0f ? -1f : 1f;

            a = 0f; b = 0f; c = 0f;
            if (largestIndex == 0) { a = y * sign; b = z * sign; c = w * sign; }
            else if (largestIndex == 1) { a = x * sign; b = z * sign; c = w * sign; }
            else if (largestIndex == 2) { a = x * sign; b = y * sign; c = w * sign; }
            else if (largestIndex == 3) { a = x * sign; b = y * sign; c = z * sign; }
        }

        /// <summary>
        /// Quantizes one smallest-three component from <c>[-1/sqrt(2), +1/sqrt(2)]</c> to
        /// <c>[0, 1023]</c>.
        ///
        /// The clamp is two-sided. It used to guard only the top, and the bottom was not merely
        /// unguarded: <c>(uint)Mathf.RoundToInt(negative)</c> wraps to a value near
        /// <c>uint.MaxValue</c>, which the top clamp then pinned at 1023 — so a component just BELOW
        /// the lower bound encoded as the MAXIMUM rather than the minimum. Only reachable from an
        /// unnormalised quaternion, which is why it has never been seen, but it is a sign flip on
        /// the wire and it costs nothing to close.
        /// </summary>
        [BurstCompile]
        public static uint QuantizeRotationComponent(float component)
        {
            int q = UnityEngine.Mathf.RoundToInt(
                ((component + RotationHalfSqrt2) / (RotationHalfSqrt2 * 2f)) * (float)RotationComponentMax);
            if (q < 0) q = 0;
            else if (q > (int)RotationComponentMax) q = (int)RotationComponentMax;
            return (uint)q;
        }

        /// <summary>Inverse of <see cref="QuantizeRotationComponent"/>.</summary>
        [BurstCompile]
        public static float DequantizeRotationComponent(uint quantized)
        {
            return ((float)quantized / (float)RotationComponentMax) * (RotationHalfSqrt2 * 2f) - RotationHalfSqrt2;
        }

        /// <summary>
        /// Recovers the quantized smallest-three triple a quaternion carries AT A GIVEN AXIS.
        ///
        /// This is the client's half of a rotation value-delta: its baseline is the quaternion
        /// <see cref="DecompressRotation"/> produced, and the record names the axis, so the triple
        /// comes back exactly. <see cref="DecompressRotation"/> places a non-negative
        /// <c>omitted</c> at that axis, so the sign normalisation inside
        /// <see cref="SplitRotationAtAxis"/> is the identity here and each component re-quantizes to
        /// the integer it was decoded from — the property BitPackedCodecTests proves over all 1,024
        /// of them.
        /// </summary>
        [BurstCompile]
        public static void ExtractRotationTripleAtAxis(in UnityEngine.Quaternion rot, uint axis,
            out uint iA, out uint iB, out uint iC)
        {
            SplitRotationAtAxis(rot.x, rot.y, rot.z, rot.w, (int)(axis & 3u),
                out float a, out float b, out float c);
            iA = QuantizeRotationComponent(a);
            iB = QuantizeRotationComponent(b);
            iC = QuantizeRotationComponent(c);
        }

        [BurstCompile]
        public static void DecompressRotation(uint packed, out UnityEngine.Quaternion result)
        {
            int largestIndex = (int)(packed & 3u);
            uint iA = (packed >> 2) & RotationComponentMax;
            uint iB = (packed >> 12) & RotationComponentMax;
            uint iC = (packed >> 22) & RotationComponentMax;

            float a = DequantizeRotationComponent(iA);
            float b = DequantizeRotationComponent(iB);
            float c = DequantizeRotationComponent(iC);

            float sumSq = a * a + b * b + c * c;
            float omitted = UnityEngine.Mathf.Sqrt(UnityEngine.Mathf.Max(0f, 1f - sumSq));

            float x = 0f, y = 0f, z = 0f, w = 0f;
            if (largestIndex == 0) { x = omitted; y = a; z = b; w = c; }
            else if (largestIndex == 1) { x = a; y = omitted; z = b; w = c; }
            else if (largestIndex == 2) { x = a; y = b; z = omitted; w = c; }
            else if (largestIndex == 3) { x = a; y = b; z = c; w = omitted; }

            result = new UnityEngine.Quaternion(x, y, z, w);
        }
    }
}
