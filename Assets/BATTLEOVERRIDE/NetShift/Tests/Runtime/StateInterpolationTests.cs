using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using NUnit.Framework;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.Generated.BATTLEOVERRIDENetShiftTests;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public enum ProbeStance : byte
    {
        Standing = 0,
        Crouched = 1,
        Prone = 2,
    }

    /// <summary>
    /// Exercises every branch of the per-field interpolation rule in one struct: a vector and a
    /// scalar that blend, a quaternion that slerps, and an int / bool / enum / fixed buffer that
    /// step. A field of each kind, so a rule that regresses fails here rather than in whatever game
    /// happens to use that type.
    /// </summary>
    public struct InterpolationProbeState : IStateData
    {
        public uint Tick { get; set; }

        [NetShiftInterpolate]
        public Vector3 Position;

        [NetShiftInterpolate]
        public Quaternion Rotation;

        [NetShiftInterpolate]
        public float Charge;

        // Nothing below carries [NetShiftInterpolate]. There is no value of "29.5 rounds" or of an
        // enum halfway between Standing and Prone, so these step.
        public int Ammo;

        [MarshalAs(UnmanagedType.U1)]
        public bool Firing;

        public ProbeStance Stance;

        public byte PayloadLength;

        [NetShiftFixedBuffer(nameof(PayloadLength))]
        public unsafe fixed byte Payload[8];
    }

    /// <summary>
    /// Coverage for the generated per-field interpolators — the client half of the degradation
    /// ladder written down on <c>HitboxTimeline::get_interpolated_state</c> in
    /// <c>NetShiftCore/src/state/lag_comp.rs</c>.
    ///
    /// These are deliberately pure: no peer, no transport, no frames. The ladder's RUNG SELECTION is
    /// covered end to end in ReplicatedScenarioTests, where it can only be observed against real
    /// snapshot arrival; what is covered here is that each rung, once chosen, computes the curve the
    /// server will rewind along. Splitting them that way is what makes a failure legible: this file
    /// failing means the arithmetic is wrong, that file failing means the choice is.
    /// </summary>
    public class StateInterpolationTests
    {
        private const float Eps = 1e-4f;

        private static InterpolationProbeState Probe(
            Vector3 position, Quaternion rotation, float charge,
            int ammo, bool firing, ProbeStance stance, byte payloadFill)
        {
            var s = new InterpolationProbeState
            {
                Position = position,
                Rotation = rotation,
                Charge = charge,
                Ammo = ammo,
                Firing = firing,
                Stance = stance,
                PayloadLength = 8,
            };
            unsafe
            {
                for (int i = 0; i < 8; i++) s.Payload[i] = payloadFill;
            }
            return s;
        }

        private static unsafe byte PayloadByte(in InterpolationProbeState s, int index)
        {
            fixed (InterpolationProbeState* p = &s)
            {
                return p->Payload[index];
            }
        }

        // ------------------------------------------------------------------
        // Shape
        // ------------------------------------------------------------------

        /// <summary>
        /// Pins the two emitted signatures exactly.
        ///
        /// Worth a test of its own because the generator is the only producer and the runtime is the
        /// only consumer, so a drift between them is caught by the compiler in this repo and by
        /// nothing at all in a game that has its own state structs — those are compiled by the
        /// generator shipped in the package, against a runtime that is also shipped in the package,
        /// and a mismatch surfaces as a CS-error inside the user's assembly with a generated file in
        /// the stack.
        /// </summary>
        [Test]
        public void Generator_EmitsBothLadderRungs_WithTheContractedSignatures()
        {
            var generated = typeof(NetShiftStateGenerated);

            var lerp = generated.GetMethod("Interpolate_InterpolationProbeState", BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(lerp, "The generator emitted no Interpolate_ method for a struct with [NetShiftInterpolate] fields.");

            var lerpParams = lerp.GetParameters();
            Assert.AreEqual(4, lerpParams.Length, "Interpolate_X must be (in a, in b, float t, out result).");
            Assert.IsTrue(lerpParams[0].IsIn && lerpParams[0].ParameterType.IsByRef, "Parameter 'a' must be `in`.");
            Assert.IsTrue(lerpParams[1].IsIn && lerpParams[1].ParameterType.IsByRef, "Parameter 'b' must be `in`.");
            Assert.AreEqual(typeof(float), lerpParams[2].ParameterType);
            Assert.IsTrue(lerpParams[3].IsOut, "The result parameter must be `out`.");

            var catmull = generated.GetMethod("InterpolateCatmull_InterpolationProbeState", BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(catmull, "The generator emitted no InterpolateCatmull_ method - the top rung of the ladder is missing.");

            var catmullParams = catmull.GetParameters();
            Assert.AreEqual(6, catmullParams.Length, "InterpolateCatmull_X must be (in p0, in p1, in p2, in p3, float t, out result).");
            for (int i = 0; i < 4; i++)
            {
                Assert.IsTrue(catmullParams[i].IsIn && catmullParams[i].ParameterType.IsByRef,
                    $"Control point p{i} must be `in`.");
            }
            Assert.AreEqual(typeof(float), catmullParams[4].ParameterType);
            Assert.IsTrue(catmullParams[5].IsOut, "The result parameter must be `out`.");
        }

        /// <summary>
        /// A struct that opts nothing in gets NO interpolator, and the runtime reads that as "apply
        /// the newest snapshot directly". That is the property that makes this whole feature
        /// additive: every state struct written before it behaves exactly as it did.
        /// </summary>
        [Test]
        public void Generator_EmitsNothing_ForAStructThatOptsNoFieldIn()
        {
            var generated = typeof(NetShiftStateGenerated);
            Assert.IsNull(generated.GetMethod("Interpolate_MockStateData", BindingFlags.Public | BindingFlags.Static),
                "MockStateData carries no [NetShiftInterpolate], so it must get no interpolator at all.");
            Assert.IsNull(generated.GetMethod("InterpolateCatmull_MockStateData", BindingFlags.Public | BindingFlags.Static));
        }

        [Test]
        public void Registry_IsWiredForBothRungs()
        {
            NetShiftStateGenerated.Register();

            Assert.IsNotNull(NetShiftStateSerializerRegistry.Cache<InterpolationProbeState>.Interpolate,
                "The lerp rung was never registered, so the runtime would treat the struct as opted out.");
            Assert.IsNotNull(NetShiftStateSerializerRegistry.Cache<InterpolationProbeState>.InterpolateCatmull,
                "The Catmull rung was never registered, so the ladder can never reach its top rung.");
        }

        // ------------------------------------------------------------------
        // Rung 2 - lerp
        // ------------------------------------------------------------------

        [Test]
        public void Lerp_BlendsMarkedFields_AndStepsEverythingElse()
        {
            var a = Probe(Vector3.zero, Quaternion.identity, 0f, 30, false, ProbeStance.Standing, 0xAA);
            var b = Probe(new Vector3(10f, -4f, 2f), Quaternion.Euler(0f, 90f, 0f), 1f, 29, true, ProbeStance.Prone, 0xBB);

            NetShiftStateGenerated.Interpolate_InterpolationProbeState(in a, in b, 0.5f, out var mid);

            Assert.AreEqual(5f, mid.Position.x, Eps);
            Assert.AreEqual(-2f, mid.Position.y, Eps);
            Assert.AreEqual(1f, mid.Position.z, Eps);
            Assert.AreEqual(0.5f, mid.Charge, Eps);
            Assert.AreEqual(45f, Quaternion.Angle(Quaternion.identity, mid.Rotation), 0.01f,
                "Rotation must slerp, not lerp component-wise.");

            // Step: the server held these from tick A until tick B, so at any point strictly inside
            // that interval they were still A's values.
            Assert.AreEqual(30, mid.Ammo);
            Assert.IsFalse(mid.Firing);
            Assert.AreEqual(ProbeStance.Standing, mid.Stance);
            Assert.AreEqual(0xAA, PayloadByte(in mid, 3), "A fixed buffer has no in-between value; it steps with the rest.");
        }

        [Test]
        public void Lerp_SteppedFieldsHoldUntilTheFarEndOfTheInterval()
        {
            var a = Probe(Vector3.zero, Quaternion.identity, 0f, 30, false, ProbeStance.Standing, 0xAA);
            var b = Probe(Vector3.right, Quaternion.identity, 1f, 29, true, ProbeStance.Prone, 0xBB);

            NetShiftStateGenerated.Interpolate_InterpolationProbeState(in a, in b, 0.999f, out var almost);
            Assert.AreEqual(30, almost.Ammo, "A stepped field took the newer value before the interval ended.");
            Assert.AreEqual(0xAA, PayloadByte(in almost, 0));

            NetShiftStateGenerated.Interpolate_InterpolationProbeState(in a, in b, 1f, out var end);
            Assert.AreEqual(29, end.Ammo);
            Assert.IsTrue(end.Firing);
            Assert.AreEqual(ProbeStance.Prone, end.Stance);
            Assert.AreEqual(0xBB, PayloadByte(in end, 0));
            Assert.AreEqual(1f, end.Position.x, Eps);
        }

        [Test]
        public void Lerp_ClampsOutOfRangeT_RatherThanExtrapolating()
        {
            var a = Probe(Vector3.zero, Quaternion.identity, 0f, 30, false, ProbeStance.Standing, 0xAA);
            var b = Probe(new Vector3(10f, 0f, 0f), Quaternion.identity, 1f, 29, true, ProbeStance.Prone, 0xBB);

            NetShiftStateGenerated.Interpolate_InterpolationProbeState(in a, in b, 2.5f, out var over);
            Assert.AreEqual(10f, over.Position.x, Eps, "t > 1 extrapolated past the newest snapshot.");

            NetShiftStateGenerated.Interpolate_InterpolationProbeState(in a, in b, -1.5f, out var under);
            Assert.AreEqual(0f, under.Position.x, Eps, "t < 0 extrapolated behind the oldest snapshot.");
            Assert.AreEqual(30, under.Ammo);
        }

        // ------------------------------------------------------------------
        // Rung 3 - Catmull-Rom
        // ------------------------------------------------------------------

        /// <summary>
        /// The basis, against a hand-evaluated value.
        ///
        /// p0..p3 = 0, 1, 3, 6 at t = 0.5 evaluates to 1.875 through
        /// 0.5 * (2p1 + (-p0+p2)t + (2p0-5p1+4p2-p3)t² + (-p0+3p1-3p2+p3)t³) — the exact expression
        /// in lag_comp.rs. Pinning a computed number rather than a property is the point: a
        /// "simplified" but differently-associated rewrite still satisfies every property below and
        /// would put the client on a curve the server does not rewind along.
        /// </summary>
        [Test]
        public void Catmull_MatchesTheNativeBasis()
        {
            Assert.AreEqual(1.875f, NetShiftInterpolationMath.CatmullRom(0f, 1f, 3f, 6f, 0.5f), 1e-5f);

            var p0 = Probe(new Vector3(0f, 0f, 0f), Quaternion.identity, 0f, 1, false, ProbeStance.Standing, 0x00);
            var p1 = Probe(new Vector3(1f, 0f, 0f), Quaternion.identity, 1f, 2, false, ProbeStance.Standing, 0x11);
            var p2 = Probe(new Vector3(3f, 0f, 0f), Quaternion.identity, 3f, 3, false, ProbeStance.Standing, 0x22);
            var p3 = Probe(new Vector3(6f, 0f, 0f), Quaternion.identity, 6f, 4, false, ProbeStance.Standing, 0x33);

            NetShiftStateGenerated.InterpolateCatmull_InterpolationProbeState(in p0, in p1, in p2, in p3, 0.5f, out var r);
            Assert.AreEqual(1.875f, r.Position.x, 1e-5f);
            Assert.AreEqual(1.875f, r.Charge, 1e-5f, "A marked scalar splines exactly like a marked vector component.");
        }

        /// <summary>
        /// Constant velocity — which is what a walking player is, most of the time — must produce
        /// exactly the lerp rung's answer. If the two rungs disagreed on a straight line, every
        /// dropped packet would be visible as a kink at the moment the ladder degraded.
        /// </summary>
        [Test]
        public void Catmull_AgreesWithLerp_OnUniformCollinearPoints()
        {
            var p0 = Probe(new Vector3(0f, 0f, 0f), Quaternion.identity, 0f, 1, false, ProbeStance.Standing, 0x00);
            var p1 = Probe(new Vector3(1f, 2f, 3f), Quaternion.identity, 1f, 2, false, ProbeStance.Standing, 0x11);
            var p2 = Probe(new Vector3(2f, 4f, 6f), Quaternion.identity, 2f, 3, false, ProbeStance.Standing, 0x22);
            var p3 = Probe(new Vector3(3f, 6f, 9f), Quaternion.identity, 3f, 4, false, ProbeStance.Standing, 0x33);

            foreach (float t in new[] { 0f, 0.25f, 0.5f, 0.75f, 1f })
            {
                NetShiftStateGenerated.InterpolateCatmull_InterpolationProbeState(in p0, in p1, in p2, in p3, t, out var spline);
                NetShiftStateGenerated.Interpolate_InterpolationProbeState(in p1, in p2, t, out var linear);

                Assert.AreEqual(linear.Position.x, spline.Position.x, 1e-4f, $"x diverged at t={t}.");
                Assert.AreEqual(linear.Position.y, spline.Position.y, 1e-4f, $"y diverged at t={t}.");
                Assert.AreEqual(linear.Position.z, spline.Position.z, 1e-4f, $"z diverged at t={t}.");
                Assert.AreEqual(linear.Charge, spline.Charge, 1e-4f, $"charge diverged at t={t}.");
            }
        }

        [Test]
        public void Catmull_InterpolatesItsInnerPair_AtTheEndpoints()
        {
            var p0 = Probe(new Vector3(-5f, 0f, 0f), Quaternion.identity, 0f, 1, false, ProbeStance.Standing, 0x00);
            var p1 = Probe(new Vector3(1f, 0f, 0f), Quaternion.identity, 1f, 2, false, ProbeStance.Standing, 0x11);
            var p2 = Probe(new Vector3(2f, 0f, 0f), Quaternion.identity, 2f, 3, false, ProbeStance.Standing, 0x22);
            var p3 = Probe(new Vector3(40f, 0f, 0f), Quaternion.identity, 3f, 4, false, ProbeStance.Standing, 0x33);

            NetShiftStateGenerated.InterpolateCatmull_InterpolationProbeState(in p0, in p1, in p2, in p3, 0f, out var atStart);
            NetShiftStateGenerated.InterpolateCatmull_InterpolationProbeState(in p0, in p1, in p2, in p3, 1f, out var atEnd);

            Assert.AreEqual(1f, atStart.Position.x, 1e-4f, "Catmull-Rom must pass through p1 at t=0.");
            Assert.AreEqual(2f, atEnd.Position.x, 1e-4f, "Catmull-Rom must pass through p2 at t=1.");
        }

        /// <summary>
        /// Rotation slerps p1→p2 on this rung too, exactly as on the lerp rung — the outer control
        /// points must not touch it. lag_comp.rs computes rotation once, before it decides which
        /// rung to take, for precisely this reason.
        /// </summary>
        [Test]
        public void Catmull_SlerpsRotationAcrossTheInnerPairOnly()
        {
            var wild = Quaternion.Euler(0f, 170f, 0f);
            var p0 = Probe(Vector3.zero, wild, 0f, 1, false, ProbeStance.Standing, 0x00);
            var p1 = Probe(Vector3.zero, Quaternion.identity, 1f, 2, false, ProbeStance.Standing, 0x11);
            var p2 = Probe(Vector3.zero, Quaternion.Euler(0f, 90f, 0f), 2f, 3, false, ProbeStance.Standing, 0x22);
            var p3 = Probe(Vector3.zero, wild, 3f, 4, false, ProbeStance.Standing, 0x33);

            NetShiftStateGenerated.InterpolateCatmull_InterpolationProbeState(in p0, in p1, in p2, in p3, 0.5f, out var r);
            NetShiftStateGenerated.Interpolate_InterpolationProbeState(in p1, in p2, 0.5f, out var lerped);

            Assert.AreEqual(0f, Quaternion.Angle(lerped.Rotation, r.Rotation), 0.01f,
                "The Catmull rung produced a different rotation from the lerp rung. Both must slerp p1->p2.");
            Assert.AreEqual(45f, Quaternion.Angle(Quaternion.identity, r.Rotation), 0.01f);
        }

        [Test]
        public void Catmull_StepsUnmarkedFieldsFromTheInnerPair()
        {
            var p0 = Probe(Vector3.zero, Quaternion.identity, 0f, 1, false, ProbeStance.Crouched, 0x00);
            var p1 = Probe(Vector3.zero, Quaternion.identity, 1f, 2, false, ProbeStance.Standing, 0x11);
            var p2 = Probe(Vector3.zero, Quaternion.identity, 2f, 3, true, ProbeStance.Prone, 0x22);
            var p3 = Probe(Vector3.zero, Quaternion.identity, 3f, 4, true, ProbeStance.Crouched, 0x33);

            NetShiftStateGenerated.InterpolateCatmull_InterpolationProbeState(in p0, in p1, in p2, in p3, 0.5f, out var mid);
            Assert.AreEqual(2, mid.Ammo, "A stepped field took a value from outside the interval being rendered.");
            Assert.IsFalse(mid.Firing);
            Assert.AreEqual(ProbeStance.Standing, mid.Stance);
            Assert.AreEqual(0x11, PayloadByte(in mid, 5));

            NetShiftStateGenerated.InterpolateCatmull_InterpolationProbeState(in p0, in p1, in p2, in p3, 1f, out var end);
            Assert.AreEqual(3, end.Ammo);
            Assert.AreEqual(ProbeStance.Prone, end.Stance);
            Assert.AreEqual(0x22, PayloadByte(in end, 5));
        }

        /// <summary>
        /// Uniform Catmull-Rom is NOT convex-hull-preserving, and this pins by exactly how much.
        ///
        /// <para>Over control points (0, 0, 0, d) - a remote entity that has been standing still and
        /// takes its first step - the basis collapses to 0.5*(-d*t^2 + d*t^3), whose minimum over
        /// [0, 1] is -2d/27 at t = 2/3. So the entity renders BACKWARDS by up to 7.4% of one lattice
        /// interval of travel before it goes forwards, and the sign of that number is the whole
        /// reason this test exists: it is the difference between a spline doing what splines do at a
        /// velocity discontinuity and a client applying a snapshot older than the one it already
        /// drew. RemoteInterpolation_NeverMovesBackwards_UnderJitter separates those two by this
        /// bound, so the bound has to be a measured property of the shipped basis rather than a
        /// constant somebody typed into a scenario test.</para>
        ///
        /// <para>The dip is deliberately not suppressed - see the ladder doc on
        /// NetShiftPredictedBehaviour.Update. The server rewinds along the same basis, so it renders
        /// the same dip, and the two sides agree about where the target was.</para>
        /// </summary>
        [Test]
        public void Catmull_UndershootsBelowItsControlPoints_AtAVelocityStep()
        {
            const float D = 0.5f;
            var p0 = Probe(Vector3.zero, Quaternion.identity, 0f, 1, false, ProbeStance.Standing, 0x00);
            var p1 = Probe(Vector3.zero, Quaternion.identity, 0f, 2, false, ProbeStance.Standing, 0x11);
            var p2 = Probe(Vector3.zero, Quaternion.identity, 0f, 3, false, ProbeStance.Standing, 0x22);
            var p3 = Probe(new Vector3(D, 0f, 0f), Quaternion.identity, D, 4, false, ProbeStance.Standing, 0x33);

            NetShiftStateGenerated.InterpolateCatmull_InterpolationProbeState(in p0, in p1, in p2, in p3, 2f / 3f, out var worst);
            Assert.AreEqual(-2f * D / 27f, worst.Position.x, 1e-6f,
                "The extremum of the shipped Catmull-Rom basis over (0,0,0,d) moved. Every bound " +
                "expressed as a fraction of a lattice interval is derived from this number.");
            Assert.Less(worst.Position.x, 0f,
                "The spline stayed inside the hull of its control points. It is not supposed to - if " +
                "this ever passes, the basis was changed and the server's rewind no longer matches it.");

            // ...and nowhere in the interval does it go further than that. Sampled finely enough
            // that a basis whose extremum had moved off t = 2/3 could not hide between samples.
            float lowest = 0f;
            for (int i = 0; i <= 1000; i++)
            {
                NetShiftStateGenerated.InterpolateCatmull_InterpolationProbeState(
                    in p0, in p1, in p2, in p3, i / 1000f, out var s);
                if (s.Position.x < lowest) lowest = s.Position.x;
            }
            Assert.GreaterOrEqual(lowest, -2f * D / 27f - 1e-6f,
                $"The spline dipped to {lowest}, past its own analytic bound of {-2f * D / 27f}.");
        }

        [Test]
        public void Catmull_ClampsOutOfRangeT()
        {
            var p0 = Probe(new Vector3(0f, 0f, 0f), Quaternion.identity, 0f, 1, false, ProbeStance.Standing, 0x00);
            var p1 = Probe(new Vector3(1f, 0f, 0f), Quaternion.identity, 1f, 2, false, ProbeStance.Standing, 0x11);
            var p2 = Probe(new Vector3(2f, 0f, 0f), Quaternion.identity, 2f, 3, false, ProbeStance.Standing, 0x22);
            var p3 = Probe(new Vector3(3f, 0f, 0f), Quaternion.identity, 3f, 4, false, ProbeStance.Standing, 0x33);

            NetShiftStateGenerated.InterpolateCatmull_InterpolationProbeState(in p0, in p1, in p2, in p3, 9f, out var over);
            Assert.AreEqual(2f, over.Position.x, 1e-4f);

            NetShiftStateGenerated.InterpolateCatmull_InterpolationProbeState(in p0, in p1, in p2, in p3, -9f, out var under);
            Assert.AreEqual(1f, under.Position.x, 1e-4f);
        }
    }
}
