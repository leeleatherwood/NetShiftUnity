// [NetShift LLAPI]
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    /// <summary>
    /// Blend primitives the generated per-field interpolators call into.
    ///
    /// These exist as a runtime helper rather than as expressions inlined into the generated source
    /// for one reason: the Catmull-Rom basis has to be byte-for-byte the same arithmetic as
    /// <c>HitboxTimeline::get_interpolated_state</c> in <c>NetShiftCore/src/state/lag_comp.rs</c>,
    /// which is the wire contract both sides run. A formula duplicated per field, per state struct,
    /// per assembly is a formula that will eventually be edited in one place only. There is one
    /// copy here, and it is written in the same operation order as the Rust one so the two agree to
    /// the last ulp on the same inputs.
    ///
    /// UnityEngine.Mathf and Unity.Mathematics both ship Lerp and Slerp already, so only the spline
    /// lives here.
    /// </summary>
    public static class NetShiftInterpolationMath
    {
        /// <summary>
        /// Uniform Catmull-Rom through <paramref name="p1"/> and <paramref name="p2"/>, with
        /// <paramref name="p0"/> and <paramref name="p3"/> supplying the tangents.
        ///
        /// Operation order is copied verbatim from lag_comp.rs so the client reproduces the curve
        /// the server rewinds against. Do not "simplify" it.
        /// </summary>
        public static float CatmullRom(float p0, float p1, float p2, float p3, float t)
        {
            float tSq = t * t;
            float tCb = tSq * t;
            return 0.5f * ((2f * p1)
                + (-p0 + p2) * t
                + (2f * p0 - 5f * p1 + 4f * p2 - p3) * tSq
                + (-p0 + 3f * p1 - 3f * p2 + p3) * tCb);
        }

        public static double CatmullRom(double p0, double p1, double p2, double p3, float t)
        {
            double td = t;
            double tSq = td * td;
            double tCb = tSq * td;
            return 0.5 * ((2.0 * p1)
                + (-p0 + p2) * td
                + (2.0 * p0 - 5.0 * p1 + 4.0 * p2 - p3) * tSq
                + (-p0 + 3.0 * p1 - 3.0 * p2 + p3) * tCb);
        }

        public static Vector2 CatmullRom(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float t)
        {
            return new Vector2(
                CatmullRom(p0.x, p1.x, p2.x, p3.x, t),
                CatmullRom(p0.y, p1.y, p2.y, p3.y, t));
        }

        public static Vector3 CatmullRom(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
        {
            return new Vector3(
                CatmullRom(p0.x, p1.x, p2.x, p3.x, t),
                CatmullRom(p0.y, p1.y, p2.y, p3.y, t),
                CatmullRom(p0.z, p1.z, p2.z, p3.z, t));
        }

        public static Vector4 CatmullRom(Vector4 p0, Vector4 p1, Vector4 p2, Vector4 p3, float t)
        {
            return new Vector4(
                CatmullRom(p0.x, p1.x, p2.x, p3.x, t),
                CatmullRom(p0.y, p1.y, p2.y, p3.y, t),
                CatmullRom(p0.z, p1.z, p2.z, p3.z, t),
                CatmullRom(p0.w, p1.w, p2.w, p3.w, t));
        }

        public static Unity.Mathematics.float2 CatmullRom(
            Unity.Mathematics.float2 p0, Unity.Mathematics.float2 p1,
            Unity.Mathematics.float2 p2, Unity.Mathematics.float2 p3, float t)
        {
            return new Unity.Mathematics.float2(
                CatmullRom(p0.x, p1.x, p2.x, p3.x, t),
                CatmullRom(p0.y, p1.y, p2.y, p3.y, t));
        }

        public static Unity.Mathematics.float3 CatmullRom(
            Unity.Mathematics.float3 p0, Unity.Mathematics.float3 p1,
            Unity.Mathematics.float3 p2, Unity.Mathematics.float3 p3, float t)
        {
            return new Unity.Mathematics.float3(
                CatmullRom(p0.x, p1.x, p2.x, p3.x, t),
                CatmullRom(p0.y, p1.y, p2.y, p3.y, t),
                CatmullRom(p0.z, p1.z, p2.z, p3.z, t));
        }

        public static Unity.Mathematics.float4 CatmullRom(
            Unity.Mathematics.float4 p0, Unity.Mathematics.float4 p1,
            Unity.Mathematics.float4 p2, Unity.Mathematics.float4 p3, float t)
        {
            return new Unity.Mathematics.float4(
                CatmullRom(p0.x, p1.x, p2.x, p3.x, t),
                CatmullRom(p0.y, p1.y, p2.y, p3.y, t),
                CatmullRom(p0.z, p1.z, p2.z, p3.z, t),
                CatmullRom(p0.w, p1.w, p2.w, p3.w, t));
        }
    }
}
