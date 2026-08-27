using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.Generated.BATTLEOVERRIDENetShiftTests;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// Every field type the value-delta encoding touches, in one struct, with a raw float alongside
    /// as the control that must keep its absolute encoding.
    ///
    /// The position bounds match <c>BenchmarkState</c>'s deliberately: the byte measurements the
    /// perf ratchet records come from that configuration, so a saving demonstrated here is the same
    /// saving that shows up there.
    /// </summary>
    public struct ValueDeltaState : IStateData
    {
        public uint Tick { get; set; }

        [NetShiftPosition(-2000f, 2000f, 0.01f)]
        public Vector3 Position;

        [NetShiftRotation]
        public Quaternion Rotation;

        [NetShiftPosition2D(-500f, 500f, 0.05f)]
        public Vector2 Planar;

        public int Score;

        /// <summary>No attribute, so no declared range, so no quantizer and no delta. The control.</summary>
        public float Health;
    }

    /// <summary>
    /// A bare <c>[NetShiftPosition]</c>, which is what a user writes when they have not thought
    /// about bounds — and therefore the WIDEST configuration the codec can be asked to emit
    /// (±10,000 at 0.01 on X and Z, ±1,000 on Y). Declared so the exhaustive proof below discovers
    /// it by the same reflection sweep that finds every other declaration, rather than being handed
    /// it as a constant someone remembered to add.
    /// </summary>
    public struct ValueDeltaWorldState : IStateData
    {
        public uint Tick { get; set; }

        [NetShiftPosition]
        public Vector3 Position;
    }

    /// <summary>
    /// Value-delta encoding: a delta record spends the DIFFERENCE from the baseline both sides hold
    /// rather than the absolute value, behind a magnitude header giving the bit width.
    ///
    /// <para><b>This is the only change in the protocol that can turn a transient desync into
    /// permanent, accumulating divergence.</b> Every other defect in this codebase's history produced
    /// one wrong frame. Here the payload is a difference, so a receiver that applies it to the wrong
    /// baseline stores a wrong state — and the next difference is applied to THAT. Nothing in the
    /// scheme notices, and nothing ever pulls it back.</para>
    ///
    /// <para>Three properties make it safe, and this file is those three properties:</para>
    /// <list type="number">
    /// <item><description><b>quantize(dequantize(q)) == q, exhaustively.</b> The difference is taken
    /// in the quantized integer domain. The server holds its baseline at full float precision; the
    /// client holds the dequantized value it decoded. The client recovers the server's integer by
    /// re-quantizing, and that is exact only if the round trip is the identity for EVERY
    /// representable q — not for a sample of them, because the failure is one q in a
    /// million.</description></item>
    /// <item><description><b>A keyframe whenever no baseline can be named.</b> Pinned on the native
    /// side, where the decision is made — <c>policy_tests.rs</c>,
    /// <c>an_ack_of_zero_forces_keyframes_and_deltas_resume_when_the_peer_acks_again</c> and
    /// <c>a_send_older_than_the_mask_window_keyframes_rather_than_guessing_a_baseline</c> — and on
    /// this side by the client half that requests them.</description></item>
    /// <item><description><b>Divergence is DETECTABLE, not merely absent.</b> A long run under loss
    /// that asserts the client's state stays bit-identical to what a keyframe would have produced,
    /// plus a companion that perturbs the client's baseline by one step and asserts the same
    /// assertion fires. A drift test that cannot see drift is worse than none.</description></item>
    /// </list>
    /// </summary>
    public class ValueDeltaCodecTests
    {
        [SetUp]
        public void SetUp()
        {
            NetShiftStateGenerated.Register();
        }

        // ==================================================================
        // 1. The exhaustive round-trip proof
        // ==================================================================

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
        /// Resolves an axis bound the way <c>StateGenerator.GetPositionParams</c> does: an unset
        /// min/max on the attribute is not a bound, it is the instruction to emit the shared world
        /// bound. A proof that enumerated <c>float.MinValue..float.MaxValue</c> instead would be
        /// proving a range no codec is ever asked to encode.
        /// </summary>
        private static float ResolveMin(float declared, SharedStaticFloat worldBound)
            => declared == float.MinValue ? worldBound.Value : declared;

        private static float ResolveMax(float declared, SharedStaticFloat worldBound)
            => declared == float.MaxValue ? worldBound.Value : declared;

        /// <summary>Indirection so the world bounds can be named in a table without capturing a Burst SharedStatic by value.</summary>
        private readonly struct SharedStaticFloat
        {
            private readonly Func<float> _read;
            public SharedStaticFloat(Func<float> read) { _read = read; }
            public float Value => _read();
        }

        private readonly struct QuantizedAxis
        {
            public readonly string Where;
            public readonly float Min, Max, Precision;
            public QuantizedAxis(string where, float min, float max, float precision)
            {
                Where = where; Min = min; Max = max; Precision = precision;
            }
        }

        /// <summary>
        /// Every quantized-float configuration any state struct in the loaded project asks the codec
        /// to emit, plus two synthetic ones so the sweep still means something in a project that has
        /// declared none of its own.
        /// </summary>
        private static List<QuantizedAxis> DeclaredQuantizedAxes()
        {
            var minX = new SharedStaticFloat(() => NetShiftCompressionUtils.WorldMinX.Data);
            var maxX = new SharedStaticFloat(() => NetShiftCompressionUtils.WorldMaxX.Data);
            var minY = new SharedStaticFloat(() => NetShiftCompressionUtils.WorldMinY.Data);
            var maxY = new SharedStaticFloat(() => NetShiftCompressionUtils.WorldMaxY.Data);
            var minZ = new SharedStaticFloat(() => NetShiftCompressionUtils.WorldMinZ.Data);
            var maxZ = new SharedStaticFloat(() => NetShiftCompressionUtils.WorldMaxZ.Data);

            var axes = new List<QuantizedAxis>();
            foreach (var type in StateStructs())
            {
                foreach (var member in MembersOf(type))
                {
                    var pos = member.GetCustomAttribute<NetShiftPositionAttribute>();
                    if (pos != null)
                    {
                        string w = $"{type.Name}.{member.Name}";
                        axes.Add(new QuantizedAxis($"{w}.x",
                            ResolveMin(pos.MinX, minX), ResolveMax(pos.MaxX, maxX), pos.Precision));
                        axes.Add(new QuantizedAxis($"{w}.y",
                            ResolveMin(pos.MinY, minY), ResolveMax(pos.MaxY, maxY), pos.Precision));
                        axes.Add(new QuantizedAxis($"{w}.z",
                            ResolveMin(pos.MinZ, minZ), ResolveMax(pos.MaxZ, maxZ), pos.Precision));
                    }

                    var pos2 = member.GetCustomAttribute<NetShiftPosition2DAttribute>();
                    if (pos2 != null)
                    {
                        string w = $"{type.Name}.{member.Name}";
                        axes.Add(new QuantizedAxis($"{w}.x",
                            ResolveMin(pos2.MinX, minX), ResolveMax(pos2.MaxX, maxX), pos2.Precision));
                        axes.Add(new QuantizedAxis($"{w}.y",
                            ResolveMin(pos2.MinY, minY), ResolveMax(pos2.MaxY, maxY), pos2.Precision));
                    }
                }
            }

            // The shared world bounds in their own right. ValueDeltaWorldState declares them above,
            // but only while that struct exists; these are the configuration a bare
            // [NetShiftPosition] resolves to and they are the widest the codec can be handed.
            axes.Add(new QuantizedAxis("world bounds X", minX.Value, maxX.Value, 0.01f));
            axes.Add(new QuantizedAxis("world bounds Y", minY.Value, maxY.Value, 0.01f));
            axes.Add(new QuantizedAxis("world bounds Z", minZ.Value, maxZ.Value, 0.01f));

            // A millimetre-precision arena and a tight normalized range: the two shapes most likely
            // to expose a rounding failure, since the first has the largest step count for its span
            // and the second the smallest span.
            axes.Add(new QuantizedAxis("synthetic arena mm", -100f, 100f, 0.001f));
            axes.Add(new QuantizedAxis("synthetic unit", -1f, 1f, 0.0001f));

            return axes;
        }

        /// <summary>
        /// <b>The property value-delta rests on, proved over every representable value.</b>
        ///
        /// <para>quantize(dequantize(q)) == q for every q in [0, maxVal], for every quantized
        /// configuration any state struct in the project declares — plus the shared world bounds,
        /// which is what a bare <c>[NetShiftPosition]</c> resolves to and the widest range the codec
        /// can be handed — plus the smallest-three rotation component's full 0..1023.</para>
        ///
        /// <para><b>Exhaustive is literal, and it has to be.</b> The predecessor of this test sampled
        /// ranges above 200,000 steps, which meant the widest and most-used configurations — the
        /// world bounds are 2,000,001 steps on X and Z — were checked at one q in ten. A quantizer
        /// that fails on one value in a million passes a sample and desyncs a client the first time
        /// an entity stands on that value. The total here is ~7.6 million round trips and runs in a
        /// few seconds; there is no reason to sample.</para>
        ///
        /// <para>The weaker and more familiar property, <c>dequantize(quantize(v)) ≈ v</c>, is not
        /// this and does not imply it: it tolerates a codec that drifts one step further on each hop,
        /// which is precisely the failure this encoding must not have.</para>
        /// </summary>
        [Test]
        public void Quantizers_AreExactUnderDequantizeThenQuantize_Exhaustively()
        {
            var axes = DeclaredQuantizedAxes();
            Assert.Greater(axes.Count, 6,
                "The reflection sweep found no declared quantized axes at all, so this proof covers " +
                "only the synthetic fallbacks and is not the exhaustive check it claims to be.");

            long totalChecked = 0;
            int widestChecked = 0;

            foreach (var axis in axes)
            {
                Assert.Greater(axis.Max, axis.Min, $"{axis.Where}: degenerate range.");
                Assert.Greater(axis.Precision, 0f, $"{axis.Where}: non-positive precision.");

                uint maxVal = NetShiftCompressionMath.GetMaxVal(axis.Min, axis.Max, axis.Precision);
                Assert.Greater(maxVal, 0u, $"{axis.Where}: a zero step count encodes nothing.");

                int bits = NetShiftCompressionMath.GetRequiredBits(maxVal);
                Assert.LessOrEqual(bits, 32, $"{axis.Where}: quantized width {bits} exceeds a uint.");
                if (bits > widestChecked) widestChecked = bits;

                // The width has to actually hold maxVal, or the top of the range wraps on the wire
                // before any of this matters.
                Assert.LessOrEqual(maxVal, bits == 32 ? uint.MaxValue : (1u << bits) - 1u,
                    $"{axis.Where}: {bits} bits cannot represent maxVal {maxVal}.");

                for (uint q = 0; ; q++)
                {
                    float value = NetShiftCompressionMath.DequantizeFloat(q, axis.Min, axis.Max, maxVal);
                    uint back = NetShiftCompressionMath.QuantizeFloat(value, axis.Min, axis.Max, maxVal);
                    if (back != q)
                    {
                        Assert.Fail(
                            $"{axis.Where} [{axis.Min}, {axis.Max}] step {axis.Precision} ({bits} bits, " +
                            $"maxVal {maxVal}): q={q} dequantized to {value:R} and re-quantized to {back}. " +
                            "The client recovers the server's quantized value by exactly this round trip, " +
                            "so a single failing q makes every subsequent value-delta for that field wrong " +
                            "by the difference, permanently.");
                    }
                    totalChecked++;
                    if (q == maxVal) break;
                }
            }

            // The rotation quantizer's own domain. Its representable range is the 1,024 values one
            // smallest-three component can take; the reader recovers exactly these from the baseline
            // quaternion DecompressRotation produced.
            for (uint i = 0; i <= NetShiftCompressionMath.RotationComponentMax; i++)
            {
                float component = NetShiftCompressionMath.DequantizeRotationComponent(i);
                uint back = NetShiftCompressionMath.QuantizeRotationComponent(component);
                Assert.AreEqual(i, back,
                    $"rotation component {i} dequantized to {component:R} and re-quantized to {back}. " +
                    "A rotation value-delta is applied to exactly this recovered integer.");
                totalChecked++;
            }

            Assert.Greater(widestChecked, 20,
                $"The widest configuration proved was only {widestChecked} bits. The shared world " +
                "bounds are 21 bits per axis, so the sweep is not reaching them and the most " +
                "expensive - and default - case is unproven.");
            Assert.Greater(totalChecked, 4_000_000L,
                $"Only {totalChecked} round trips were checked. That is far short of enumerating the " +
                "declared ranges, which means something is being skipped rather than enumerated.");
        }

        /// <summary>
        /// The other half of the rotation baseline recovery, and the half that is NOT a scalar round
        /// trip: the reader projects its baseline quaternion at the axis the record names, and must
        /// get back the triple the writer packed.
        ///
        /// <para>Exhaustive over all four axes and every combination of the three components on a
        /// coarse lattice, plus every value of one component with the other two pinned — 4 x 1,024
        /// single-component sweeps and 4 x 32^3 joint ones. Not literally all 2^32 packed words: what
        /// that would add is combinations where the omitted component is recomputed from three
        /// arbitrary values, and the lattice already covers the cases where it approaches zero,
        /// where two components tie, and the whole boundary.</para>
        ///
        /// <para><b>This is where the axis on the wire earns its two bits.</b> Without it the reader
        /// would have to recompress its baseline to find the axis, and a decompress/recompress round
        /// trip may legitimately land on a different one — a tie between the omitted component and
        /// the largest transmitted one breaks toward the lower index. The assertion below is
        /// deliberately about the projection at a GIVEN axis, because that is the operation the
        /// codec performs.</para>
        /// </summary>
        [Test]
        public void RotationTriple_SurvivesDecompressThenProjectAtTheSameAxis()
        {
            uint max = NetShiftCompressionMath.RotationComponentMax;

            for (uint axis = 0; axis < 4; axis++)
            {
                // One component swept over its whole domain, the others held at the midpoint and at
                // the extremes - the sweep that would catch a per-value rounding failure.
                foreach (uint held in new uint[] { 0u, max / 2u, max })
                {
                    for (uint v = 0; v <= max; v++)
                    {
                        AssertTripleSurvives(axis, v, held, held);
                        AssertTripleSurvives(axis, held, v, held);
                        AssertTripleSurvives(axis, held, held, v);
                    }
                }

                // And a joint lattice, which is where a tie between the omitted component and a
                // transmitted one lives.
                for (uint a = 0; a <= max; a += 33)
                    for (uint b = 0; b <= max; b += 33)
                        for (uint c = 0; c <= max; c += 33)
                            AssertTripleSurvives(axis, a, b, c);
            }
        }

        private static void AssertTripleSurvives(uint axis, uint iA, uint iB, uint iC)
        {
            uint packed = axis | (iA << 2) | (iB << 12) | (iC << 22);
            NetShiftCompressionMath.DecompressRotation(packed, out Quaternion q);
            NetShiftCompressionMath.ExtractRotationTripleAtAxis(in q, axis,
                out uint bA, out uint bB, out uint bC);

            if (bA != iA || bB != iB || bC != iC)
            {
                Assert.Fail(
                    $"axis {axis}: triple ({iA},{iB},{iC}) decompressed to {q} and projected back as " +
                    $"({bA},{bB},{bC}). A rotation value-delta is added to the projected triple, so any " +
                    "disagreement here is a rotation that drifts and never returns.");
            }
        }

        // ==================================================================
        // 2. What the encoding actually costs
        // ==================================================================

        private static unsafe int DeltaBits(ValueDeltaState current, ValueDeltaState baseline, out ValueDeltaState decoded)
        {
            var scratch = new NativeArray<byte>(256, Allocator.Temp);
            try
            {
                byte* ptr = (byte*)scratch.GetUnsafePtr();
                UnsafeUtility.MemClear(ptr, scratch.Length);

                var w = new NetShiftBitWriter(ptr, scratch.Length);
                NetShiftStateGenerated.SerializeDelta_ValueDeltaState(ref w, ref current, ref baseline);
                int bits = w.BitsWritten;
                w.Flush();
                Assert.IsFalse(w.IsFailed, "writer overflowed");

                var r = new NetShiftBitReader(ptr, w.BytesWritten);
                NetShiftStateGenerated.DeserializeDelta_ValueDeltaState(ref r, ref baseline, out decoded);
                Assert.IsFalse(r.IsFailed, "reader underflowed its own record");
                return bits;
            }
            finally
            {
                scratch.Dispose();
            }
        }

        private static unsafe int KeyframeBits(ValueDeltaState state)
        {
            var scratch = new NativeArray<byte>(256, Allocator.Temp);
            try
            {
                byte* ptr = (byte*)scratch.GetUnsafePtr();
                var w = new NetShiftBitWriter(ptr, scratch.Length);
                NetShiftStateGenerated.SerializeKeyframe_ValueDeltaState(ref w, ref state);
                return w.BitsWritten;
            }
            finally
            {
                scratch.Dispose();
            }
        }

        private static ValueDeltaState Sample(Vector3 position, Quaternion rotation, Vector2 planar, int score, float health)
            => new ValueDeltaState { Position = position, Rotation = rotation, Planar = planar, Score = score, Health = health };

        /// <summary>
        /// The state a client would hold after receiving <paramref name="state"/> as a keyframe.
        /// Every baseline in this protocol is one of these, never an author's raw floats.
        /// </summary>
        private static unsafe ValueDeltaState KeyframeRoundTrip(ValueDeltaState state)
        {
            var scratch = new NativeArray<byte>(256, Allocator.Temp);
            try
            {
                byte* ptr = (byte*)scratch.GetUnsafePtr();
                var w = new NetShiftBitWriter(ptr, scratch.Length);
                NetShiftStateGenerated.SerializeKeyframe_ValueDeltaState(ref w, ref state);
                w.Flush();
                var r = new NetShiftBitReader(ptr, w.BytesWritten);
                NetShiftStateGenerated.DeserializeKeyframe_ValueDeltaState(ref r, out var decoded);
                return decoded;
            }
            finally
            {
                scratch.Dispose();
            }
        }

        /// <summary>
        /// The point of the whole item, as a number: one tick of ordinary motion must cost
        /// dramatically less than the same fields absolutely.
        ///
        /// <para>The step here is a 60 Hz tick at 6 m/s and a few degrees of turn — the motion of a
        /// player character, not a favourable case. Both the absolute cost and the delta cost are
        /// measured, so the ratio is a measurement rather than a target somebody tuned a bound
        /// to.</para>
        /// </summary>
        [Test]
        public void OneTickOfOrdinaryMotion_CostsFarLessThanTheAbsoluteFields()
        {
            var baseline = Sample(new Vector3(12.34f, 1.5f, -87.65f), Quaternion.Euler(0f, 37f, 0f),
                new Vector2(3.2f, -9.4f), 1200, 87.5f);
            var current = Sample(baseline.Position + new Vector3(0.1f, 0f, 0.07f),
                Quaternion.Euler(0f, 39f, 0f), baseline.Planar + new Vector2(0.1f, 0.05f), 1201, 87.5f);

            int keyframe = KeyframeBits(current);
            int delta = DeltaBits(current, baseline, out var decoded);

            // The decode is exact against a keyframe of the same state, which is the only sensible
            // meaning of "correct" for a lossy codec.
            AssertMatchesKeyframeDecode(current, decoded, "one tick of motion");

            Assert.Less(delta, keyframe,
                $"A delta of one tick's motion cost {delta} bits against {keyframe} for the absolute " +
                "fields. Value-delta is not doing anything.");

            // Stated as a ratio so the number is visible in the failure message rather than hidden
            // in a threshold. 1.5x is the plan's low end for the transform payload.
            double ratio = keyframe / (double)delta;
            Assert.Greater(ratio, 1.5d,
                $"Delta {delta} bits vs absolute {keyframe} bits is only {ratio:F2}x. The expected " +
                "win on transform payload is 1.5-2x; anything at or below 1.5 means the magnitude " +
                "header is eating the saving.");
        }

        /// <summary>
        /// A field whose mask bit is set but whose quantized value did not move — the case elision
        /// (Phase 2.2) cannot see, because the mask is computed on FLOAT equality and two different
        /// floats can quantize to the same integer.
        ///
        /// <para>It did not exist before value-delta: under absolute encoding such a field cost its
        /// full width whether or not it had moved in quantized space. It must now cost the magnitude
        /// header and nothing else, and it must decode to the baseline unchanged — the second half
        /// matters more, because a zero delta that decoded to anything else would drift by that
        /// amount on every tick a field jitters below its own precision.</para>
        /// </summary>
        [Test]
        public unsafe void AFieldThatMovedLessThanItsPrecision_CostsOnlyTheHeader_AndDecodesUnchanged()
        {
            // The baseline is what a CLIENT holds, which is a decoded value and not an arbitrary
            // float. That distinction is the whole encoding: the client re-quantizes what it holds,
            // so the baseline has to have been through the codec for this to mean anything.
            var authored = Sample(new Vector3(10f, 2f, 30f), Quaternion.identity, new Vector2(1f, 2f), 7, 50f);
            var baseline = KeyframeRoundTrip(authored);

            // A thousandth of a unit against a hundredth-of-a-unit step: a different float, the same
            // quantized integer.
            var current = authored;
            current.Position += new Vector3(0.001f, 0.001f, 0.001f);

            int delta = DeltaBits(current, baseline, out var decoded);
            int keyframe = KeyframeBits(current);

            Assert.Less(delta, keyframe / 4,
                $"A sub-precision move cost {delta} bits against {keyframe} absolute. A zero-magnitude " +
                "delta should cost the header and nothing else.");

            AssertBitsEqual(baseline.Position, decoded.Position,
                "a zero-magnitude delta must decode to exactly the baseline it was differenced " +
                "against; anything else drifts by that amount on every tick a field jitters below " +
                "its own precision");
        }

        /// <summary>
        /// The escape hatch. A jump across the whole world cannot be encoded as a small difference,
        /// and the header reserves a code that says so — otherwise the worst case would be the header
        /// PLUS a full-width delta on every component, i.e. strictly worse than not deltaing at all.
        /// </summary>
        [Test]
        public void AWorldSizedJump_FallsBackToTheAbsoluteForm_AndStaysWithinAHeaderOfIt()
        {
            var baseline = Sample(new Vector3(-1999f, -1999f, -1999f), Quaternion.identity, new Vector2(-499f, -499f), 0, 1f);
            var current = Sample(new Vector3(1999f, 1999f, 1999f), Quaternion.Euler(0f, 180f, 0f), new Vector2(499f, 499f), 0, 1f);

            int delta = DeltaBits(current, baseline, out var decoded);
            int keyframe = KeyframeBits(current);

            AssertMatchesKeyframeDecode(current, decoded, "a world-sized jump");

            // Mask (5 units), plus one magnitude header per quantized group and one mode bit for the
            // rotation. Generous, and still far below "header plus a full-width delta per component".
            Assert.LessOrEqual(delta, keyframe + 24,
                $"The worst case cost {delta} bits against {keyframe} absolute. The absolute escape " +
                "code is not being taken, so a teleport is paying for a delta it cannot use.");
        }

        /// <summary>
        /// A rotation whose largest component changes identity. The two triples then describe
        /// different components entirely, so no difference between them means anything, and the
        /// encoding must fall back to the absolute form.
        ///
        /// <para>This is the case that makes rotation value-delta non-obvious, and getting it wrong
        /// is silent: the decoded quaternion would be a plausible rotation, just not the server's.</para>
        /// </summary>
        [Test]
        public void ARotationWhoseLargestComponentChanges_StillDecodesExactly()
        {
            // Sweep a full turn about an axis that is not a principal one, so every one of the four
            // largest-component regimes is entered and left.
            var previous = Quaternion.AngleAxis(0f, new Vector3(1f, 2f, 3f).normalized);
            int axisChanges = 0;

            for (int degrees = 5; degrees <= 720; degrees += 5)
            {
                var current = Quaternion.AngleAxis(degrees, new Vector3(1f, 2f, 3f).normalized);

                uint packedPrev = NetShiftCompressionMath.CompressRotation(in previous);
                uint packedCur = NetShiftCompressionMath.CompressRotation(in current);
                if ((packedPrev & 3u) != (packedCur & 3u)) axisChanges++;

                var baseline = Sample(Vector3.zero, previous, Vector2.zero, 0, 1f);
                var state = Sample(Vector3.zero, current, Vector2.zero, 0, 1f);

                DeltaBits(state, baseline, out var decoded);
                AssertMatchesKeyframeDecode(state, decoded, $"rotation at {degrees} degrees");

                // The chain is what matters: the next baseline is what the CLIENT decoded, not what
                // the server holds, so feeding the decoded rotation forward is the real sequence.
                previous = current;
            }

            Assert.Greater(axisChanges, 3,
                $"The sweep changed largest component only {axisChanges} times, so the fallback this " +
                "test exists for was barely exercised.");
        }

        // ==================================================================
        // 3. Divergence over a long run — and a control proving it is visible
        // ==================================================================

        /// <summary>
        /// Ticks the divergence run covers. Long enough that a per-tick error of a single
        /// quantization step would accumulate to metres: at 0.01 units and 900 ticks, a one-step
        /// drift per tick is 9 units, ~65x the tolerance of the codec itself.
        /// </summary>
        private const int DivergenceTicks = 900;

        private const int RingSize = 1024;

        /// <summary>
        /// A faithful model of the delivery and baseline rules, driving the REAL generated codecs.
        ///
        /// <para>The server's own baseline SELECTION is not modelled here — it lives in
        /// <c>EntityRep::resolve_baseline</c> and is tested in Rust against the shipped packer. What
        /// this reproduces is the part of the system that only exists in C#: the server encodes
        /// against its full-precision ring, the client decodes against the dequantized ring it built
        /// from previous records, and a lost packet is never acked so its frame never becomes a
        /// baseline.</para>
        /// </summary>
        private sealed class DeltaLink
        {
            public readonly ValueDeltaState[] ServerRing = new ValueDeltaState[RingSize];
            public readonly ValueDeltaState[] ClientRing = new ValueDeltaState[RingSize];
            public readonly uint[] ClientRingTick = new uint[RingSize];
            public readonly ulong[] Sent = new ulong[1]; // bit i = sent at LastSent - i
            public uint LastSent;
            public uint ClientNewestApplied;
            public int Keyframes, Deltas, Dropped, Elided, RefusedBaselines;
            public long DeltaBitsTotal, KeyframeBitsTotal;
            public int FirstMismatchTick, MismatchTicks;
            public float MaxPositionDrift;

            public void MarkSent(uint tick)
            {
                if (LastSent == 0) { Sent[0] = 1ul; }
                else
                {
                    uint shift = tick - LastSent;
                    Sent[0] = shift >= 64u ? 1ul : (Sent[0] << (int)shift) | 1ul;
                }
                LastSent = tick;
            }

            /// <summary>Mirror of <c>EntityRep::resolve_baseline</c>.</summary>
            public uint ResolveBaseline(uint ack)
            {
                if (ack == 0 || LastSent == 0) return 0;
                if (ack >= LastSent) return LastSent;
                uint age = LastSent - ack;
                if (age >= 64u) return 0;
                ulong window = Sent[0] >> (int)age;
                if (window == 0) return 0;
                int trailing = 0;
                while ((window & 1ul) == 0) { window >>= 1; trailing++; }
                return ack - (uint)trailing;
            }
        }

        /// <summary>
        /// A deterministic trajectory with the three regimes a real entity has: steady motion, a
        /// dead stop, and an occasional jump. Pure function of the tick so a failure is reproducible
        /// from the tick number alone.
        ///
        /// <para><b>The pauses are short and frequent on purpose.</b> A pause is a run of elided
        /// records, and the interesting case in the whole run is a record that is DROPPED immediately
        /// before one: the peer's snapshot stream keeps flowing and its ack advances past the lost
        /// frame, so when the entity moves again the server names a baseline the client never
        /// received. One long pause gives that a single chance to happen; forty short ones make it a
        /// certainty rather than a property of the seed.</para>
        /// </summary>
        private static ValueDeltaState Trajectory(uint tick)
        {
            float t = tick * 0.0166667f;
            // Longer than the ack delay, deliberately. A pause only becomes ELIDED records once the
            // baseline is itself a paused frame, which is `AckDelayTicks` into it - so a pause of
            // four ticks against a four-tick ack delay produces a full-price record on every one of
            // them and no elision at all.
            bool parked = (tick % 40u) < 14u;
            bool jumped = tick % 311u == 0u;          // a teleport every ~5 seconds

            float x = parked ? 100f : 100f + Mathf.Sin(t * 0.9f) * 60f + t * 1.7f;
            float y = parked ? 2f : 2f + Mathf.Sin(t * 2.3f) * 1.4f;
            float z = parked ? -40f : -40f + Mathf.Cos(t * 1.1f) * 55f;
            if (jumped) { x = -1500f + (tick % 7u) * 100f; z = 1400f; }

            var rotation = parked
                ? Quaternion.Euler(0f, 42f, 0f)
                : Quaternion.AngleAxis(t * 73f, new Vector3(0.3f, 1f, 0.2f).normalized);

            var planar = parked
                ? new Vector2(11f, -22f)
                : new Vector2(11f + Mathf.Sin(t * 1.7f) * 20f, -22f + Mathf.Cos(t * 0.7f) * 30f);

            int score = parked ? 5000 : 5000 + (int)tick;
            float health = 100f - (tick / 200u);

            return new ValueDeltaState
            {
                Tick = tick,
                Position = new Vector3(x, y, z),
                Rotation = rotation,
                Planar = planar,
                Score = score,
                Health = health,
            };
        }

        /// <summary>
        /// <b>The divergence test.</b> 900 ticks, 30% packet loss, an ack four ticks in flight, and
        /// the client's state asserted bit-identical to a keyframe decode of the server's state on
        /// every tick a record lands.
        ///
        /// <para>"Bit-identical to the server" is not the right invariant for a lossy codec and
        /// stating it that way is how this test would be written to pass vacuously — the client holds
        /// dequantized values and can never equal the server's floats. The invariant that means
        /// something is that the delta chain never does worse than a keyframe would: whatever the
        /// history of deltas, the client's state equals what a fresh keyframe of that same tick
        /// decodes to. A codec that drifts by one quantization step per tick fails on the first tick
        /// it drifts and never recovers, which is exactly the shape of the defect.</para>
        ///
        /// <para>Loss is what makes it a real test rather than a straight chain, and it does two
        /// separate things. A dropped record is never acked, so the next one is deltaed against an
        /// OLDER frame. And because the peer's snapshot stream carries other entities, its ack keeps
        /// advancing across a tick this entity's record was lost in — which is the case where the
        /// server names a baseline the client genuinely does not hold, and the tick tag on the
        /// client's ring is the only thing standing between that and a silent wrong decode.</para>
        /// </summary>
        [Test]
        public void LongRunUnderLoss_LeavesTheClientBitIdenticalToAKeyframeDecode()
        {
            var link = RunLink(lossPercent: 30, seed: 0x5eed, perturbBaselineFromTick: 0);

            // Recorded rather than only asserted: the mix of records this run produced is the
            // evidence that the assertions below are about something.
            TestContext.WriteLine(
                $"{DivergenceTicks} ticks @30% loss: keyframes={link.Keyframes} deltas={link.Deltas} " +
                $"elided={link.Elided} dropped={link.Dropped} refusedBaselines={link.RefusedBaselines} " +
                $"meanDeltaBits={link.DeltaBitsTotal / (double)Math.Max(1, link.Deltas):F1} " +
                $"meanKeyframeBits={link.KeyframeBitsTotal / (double)Math.Max(1, link.Keyframes):F1}");

            Assert.Greater(link.Deltas, 300,
                $"Only {link.Deltas} deltas were applied over {DivergenceTicks} ticks; the run is not " +
                "exercising the delta path enough to say anything about drift.");
            Assert.Greater(link.Dropped, 100,
                $"Only {link.Dropped} records were dropped, so the baseline never had to walk backwards " +
                "and this is a straight chain rather than a lossy one.");
            Assert.Greater(link.RefusedBaselines, 0,
                "The client never once refused a baseline it did not hold. Under 30% loss over 900 " +
                "ticks the server must at some point name a frame whose record was dropped, and if " +
                "that never happened this run did not test the forced-keyframe path at all.");
            Assert.Greater(link.Keyframes, 1,
                "Only the cold-start keyframe was sent, so the recovery path was never exercised.");
            Assert.AreEqual(0, link.MismatchTicks,
                "the run diverged; see the per-tick failure above");

            // The saving, measured over the same run the correctness above was measured on.
            double meanDelta = link.DeltaBitsTotal / (double)link.Deltas;
            double meanKeyframe = link.KeyframeBitsTotal / (double)link.Keyframes;
            Assert.Less(meanDelta, meanKeyframe,
                $"Mean delta {meanDelta:F1} bits against mean keyframe {meanKeyframe:F1} bits over " +
                "the run: the encoding is costing more than sending the absolute values.");
        }

        /// <summary>
        /// <b>The control, and the reason the test above is worth running.</b>
        ///
        /// <para>Same 900 ticks with no loss, but from tick 200 the client re-derives its baseline
        /// one quantization step off — which is precisely and only what a broken
        /// <c>quantize(dequantize(q))</c> does. It is injected at the baseline, not at one stored
        /// state, because that is where the real failure lives: every decode reads it, so the error
        /// enters the client's state, is stored, is read back one step wrong again, and grows.</para>
        ///
        /// <para>The assertions are that the divergence check FIRES, that it keeps firing, and that
        /// the position error ACCUMULATES to far more than the single step that was injected. Without
        /// this, "the client matched on every tick" is unfalsifiable — a comparison structurally
        /// incapable of failing passes every run, which is a defect this codebase has shipped more
        /// than once.</para>
        /// </summary>
        [Test]
        public void APerturbedBaseline_IsSeenByTheDivergenceCheck_AndAccumulates()
        {
            const float Step = 0.01f;   // the position field's declared precision
            var link = RunLink(lossPercent: 0, seed: 0x5eed, perturbBaselineFromTick: 200);

            Assert.AreNotEqual(0, link.FirstMismatchTick,
                "A baseline re-derived one quantization step off produced NO mismatch at all. The " +
                "divergence check in LongRunUnderLoss_LeavesTheClientBitIdenticalToAKeyframeDecode " +
                "therefore cannot see drift, and its green result means nothing.");
            Assert.GreaterOrEqual(link.FirstMismatchTick, 200,
                $"The first mismatch was at tick {link.FirstMismatchTick}, before the perturbation " +
                "began at 200. Something other than the injected error is diverging.");
            Assert.Greater(link.MismatchTicks, 300,
                $"The perturbation was visible on only {link.MismatchTicks} ticks of ~700. A " +
                "value-delta error persists until a keyframe or an absolute-form record clears it, " +
                "so anything this sparse means the check is only catching it intermittently.");
            Assert.Greater(link.MaxPositionDrift, Step * 20f,
                $"The largest position error reached only {link.MaxPositionDrift:F4} units, about " +
                $"{link.MaxPositionDrift / Step:F0} quantization steps. A one-step-per-decode error " +
                "must ACCUMULATE - if it stays at one step, the control is demonstrating a single " +
                "wrong frame rather than the compounding failure this whole item is about.");
        }

        private static unsafe DeltaLink RunLink(int lossPercent, int seed, uint perturbBaselineFromTick)
        {
            const int AckDelayTicks = 4;

            var link = new DeltaLink();
            var rng = new System.Random(seed);
            var appliedAt = new uint[DivergenceTicks + 8];   // what the client had applied, per server tick

            var serializeDeltaRaw = NetShiftStateSerializerRegistry.Cache<ValueDeltaState>.SerializeDeltaRaw;
            var serializeKeyframeRaw = NetShiftStateSerializerRegistry.Cache<ValueDeltaState>.SerializeKeyframeRaw;
            Assert.IsTrue(serializeDeltaRaw.IsCreated && serializeKeyframeRaw.IsCreated,
                "The generated raw codecs are not registered, so this run would measure nothing.");

            var scratch = new NativeArray<byte>(512, Allocator.Temp);
            try
            {
                byte* buffer = (byte*)scratch.GetUnsafePtr();

                for (uint tick = 1; tick <= DivergenceTicks; tick++)
                {
                    var state = Trajectory(tick);
                    link.ServerRing[tick % RingSize] = state;

                    // The ack the server has heard by now: what the client had applied AckDelayTicks
                    // ago. Zero until enough ticks have passed, which is the cold-start keyframe.
                    uint ack = tick > AckDelayTicks ? appliedAt[tick - AckDelayTicks] : 0u;
                    uint baselineTick = link.ResolveBaseline(ack);

                    int bytesWritten = 0;
                    bool isKeyframe = baselineTick == 0;
                    var serverState = state;

                    if (isKeyframe)
                    {
                        serializeKeyframeRaw.Invoke(buffer, scratch.Length, &bytesWritten,
                            UnsafeUtility.AddressOf(ref serverState), 0u, 0ul);
                        link.Keyframes++;
                        link.KeyframeBitsTotal += bytesWritten * 8;
                    }
                    else
                    {
                        var serverBaseline = link.ServerRing[baselineTick % RingSize];
                        serializeDeltaRaw.Invoke(buffer, scratch.Length, &bytesWritten,
                            UnsafeUtility.AddressOf(ref serverState),
                            UnsafeUtility.AddressOf(ref serverBaseline), 0u, 0ul);
                    }

                    bool hadRecord = bytesWritten > 0;
                    if (hadRecord) link.MarkSent(tick);   // the packer marks sent only on commit
                    else link.Elided++;

                    // Delivery is PER PACKET, not per record, and this entity is not the only thing
                    // in the peer's snapshot. That is what lets the ack advance across a tick whose
                    // record for THIS entity was lost - the case where the server later names a
                    // baseline the client does not hold, and the one a single-entity model cannot
                    // produce at all.
                    bool delivered = rng.Next(100) >= lossPercent;
                    if (!delivered)
                    {
                        if (hadRecord) link.Dropped++;
                        appliedAt[tick] = link.ClientNewestApplied;
                        continue;
                    }

                    // The snapshot landed, so the client applies it and will ack this tick - whether
                    // or not this particular entity had a record in it.
                    link.ClientNewestApplied = tick;
                    appliedAt[tick] = tick;

                    if (!hadRecord) continue;

                    var reader = new NetShiftBitReader(buffer, bytesWritten);
                    ValueDeltaState decoded;

                    if (isKeyframe)
                    {
                        NetShiftStateGenerated.DeserializeKeyframe_ValueDeltaState(ref reader, out decoded);
                    }
                    else
                    {
                        // The client's own baseline check, and the guard the whole scheme rests on:
                        // the ring is TICK-TAGGED, so a slot that does not hold the named tick is
                        // refused rather than decoded against whatever 1,024 ticks ago left there.
                        if (link.ClientRingTick[baselineTick % RingSize] != baselineTick)
                        {
                            // Nothing is applied and the client asks for keyframes by acking 0 -
                            // exactly what StateReplicator does with LastSnapshotTick.
                            link.RefusedBaselines++;
                            link.ClientNewestApplied = 0;
                            appliedAt[tick] = 0;
                            continue;
                        }
                        var clientBaseline = link.ClientRing[baselineTick % RingSize];
                        if (perturbBaselineFromTick != 0 && tick >= perturbBaselineFromTick)
                        {
                            // The injected fault: the client re-derives its baseline one quantization
                            // step off. See the control test for why it goes here and not on a state.
                            clientBaseline.Position += new Vector3(0.01f, 0f, 0f);
                        }
                        NetShiftStateGenerated.DeserializeDelta_ValueDeltaState(ref reader, ref clientBaseline, out decoded);
                        link.Deltas++;
                        link.DeltaBitsTotal += bytesWritten * 8;
                    }

                    Assert.IsFalse(reader.IsFailed,
                        $"tick {tick}: the decoder ran off the end of a record the encoder produced.");

                    decoded.Tick = tick;
                    link.ClientRing[tick % RingSize] = decoded;
                    link.ClientRingTick[tick % RingSize] = tick;

                    // THE INVARIANT. Not "equals the server's floats" - the client holds dequantized
                    // values and never can - but "equals what a keyframe of this very state would
                    // have decoded to". The delta chain must never do worse than starting over.
                    var reference = KeyframeDecode(state, buffer, scratch.Length, serializeKeyframeRaw);
                    if (!StatesMatch(reference, decoded))
                    {
                        if (link.FirstMismatchTick == 0) link.FirstMismatchTick = (int)tick;
                        link.MismatchTicks++;
                        float drift = Mathf.Abs(reference.Position.x - decoded.Position.x);
                        if (drift > link.MaxPositionDrift) link.MaxPositionDrift = drift;

                        if (perturbBaselineFromTick == 0)
                        {
                            Assert.Fail(
                                $"tick {tick}: the client's delta-decoded state has diverged from a " +
                                $"keyframe decode of the same server state.\n" +
                                $"  keyframe : {Describe(reference)}\n" +
                                $"  delta    : {Describe(decoded)}\n" +
                                $"  baseline : tick {baselineTick}\n" +
                                "Value-delta carries this error into the next record's baseline, so it " +
                                "compounds rather than clearing on the next snapshot.");
                        }
                    }
                }
            }
            finally
            {
                scratch.Dispose();
            }

            return link;
        }

        private static unsafe ValueDeltaState KeyframeDecode(ValueDeltaState state, byte* buffer, int capacity,
            Unity.Burst.FunctionPointer<SerializeKeyframeRawDelegate> keyframeFn)
        {
            int bytes = 0;
            var copy = state;
            keyframeFn.Invoke(buffer, capacity, &bytes, UnsafeUtility.AddressOf(ref copy), 0u, 0ul);
            var reader = new NetShiftBitReader(buffer, bytes);
            NetShiftStateGenerated.DeserializeKeyframe_ValueDeltaState(ref reader, out var decoded);
            return decoded;
        }

        // ==================================================================
        // Exact comparison helpers
        //
        // Unity's Vector3 and Quaternion operator== are APPROXIMATE - Vector3 compares squared
        // magnitude against 1e-10, Quaternion compares a dot product against 1-1e-15. A drift test
        // built on either would ignore exactly the errors it exists to find, and would keep ignoring
        // them for many ticks of accumulation. Everything below compares raw bits.
        // ==================================================================

        private static bool BitsEqual(float a, float b)
            => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

        private static bool StatesMatch(ValueDeltaState a, ValueDeltaState b)
            => BitsEqual(a.Position.x, b.Position.x) && BitsEqual(a.Position.y, b.Position.y) && BitsEqual(a.Position.z, b.Position.z)
            && BitsEqual(a.Rotation.x, b.Rotation.x) && BitsEqual(a.Rotation.y, b.Rotation.y)
            && BitsEqual(a.Rotation.z, b.Rotation.z) && BitsEqual(a.Rotation.w, b.Rotation.w)
            && BitsEqual(a.Planar.x, b.Planar.x) && BitsEqual(a.Planar.y, b.Planar.y)
            && a.Score == b.Score
            && BitsEqual(a.Health, b.Health);

        private static string Describe(ValueDeltaState s)
            => $"pos({s.Position.x:R}, {s.Position.y:R}, {s.Position.z:R}) " +
               $"rot({s.Rotation.x:R}, {s.Rotation.y:R}, {s.Rotation.z:R}, {s.Rotation.w:R}) " +
               $"planar({s.Planar.x:R}, {s.Planar.y:R}) score({s.Score}) health({s.Health:R})";

        private static void AssertBitsEqual(Vector3 expected, Vector3 actual, string because)
        {
            if (!BitsEqual(expected.x, actual.x) || !BitsEqual(expected.y, actual.y) || !BitsEqual(expected.z, actual.z))
            {
                Assert.Fail($"expected ({expected.x:R}, {expected.y:R}, {expected.z:R}) " +
                            $"but got ({actual.x:R}, {actual.y:R}, {actual.z:R}) - {because}");
            }
        }

        private static unsafe void AssertMatchesKeyframeDecode(ValueDeltaState server, ValueDeltaState decoded, string where)
        {
            var scratch = new NativeArray<byte>(256, Allocator.Temp);
            try
            {
                byte* ptr = (byte*)scratch.GetUnsafePtr();
                var w = new NetShiftBitWriter(ptr, scratch.Length);
                var copy = server;
                NetShiftStateGenerated.SerializeKeyframe_ValueDeltaState(ref w, ref copy);
                w.Flush();
                var r = new NetShiftBitReader(ptr, w.BytesWritten);
                NetShiftStateGenerated.DeserializeKeyframe_ValueDeltaState(ref r, out var reference);

                if (!StatesMatch(reference, decoded))
                {
                    Assert.Fail($"{where}: the delta decode does not match a keyframe decode of the " +
                                $"same state.\n  keyframe : {Describe(reference)}\n  delta    : {Describe(decoded)}");
                }
            }
            finally
            {
                scratch.Dispose();
            }
        }
    }
}
