// [NetShift LLAPI]
//
// Lives in LLAPI because the generated codecs register into it, and the generator emits its output
// into EVERY assembly the analyzer runs on - LLAPI included. With this type in HLAPI, generated
// code inside LLAPI referenced a facade type and the low layer could not compile on its own.
namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    using Unity.Collections;
    using Unity.Burst;
    using BATTLEOVERRIDE.NetShift.LLAPI.Core;


    public static class NetShiftStateSerializerRegistry
    {
        [BurstCompile]
        public static unsafe bool AreUnmanagedEqual<T>(T a, T b) where T : unmanaged
        {
            return Unity.Collections.LowLevel.Unsafe.UnsafeUtility.MemCmp(Unity.Collections.LowLevel.Unsafe.UnsafeUtility.AddressOf(ref a), Unity.Collections.LowLevel.Unsafe.UnsafeUtility.AddressOf(ref b), Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<T>()) == 0;
        }
        public static class Cache<T> where T : unmanaged, IStateData
        {
            // Replicated state is bit-packed: a field costs its declared width instead of being
            // rounded up to a whole byte. The outer snapshot framing (entity id, update type,
            // per-entity payload length) stays byte-aligned on DataStreamReader - these codecs own
            // only the inside of one entity's payload, which is what makes the payload boundary a
            // safe place to start a fresh bit stream.
            /// <summary>
            /// Writes one delta and returns whether it carried anything.
            ///
            /// <para><b>The return value is what makes "unchanged → emit nothing" possible.</b> The
            /// encoder writes its dirty mask before it writes any field, so <c>BytesWritten</c> is
            /// never zero and a caller could not tell an empty delta from a full one — a completely
            /// static world still cost ~10 bytes per entity per tick where Quake 3 costs zero. The
            /// encoder already computes the mask; this hands back whether it was empty, and
            /// <c>SerializeDeltaRaw_*</c> turns that into a zero byte count so the native packer
            /// elides the record entirely.</para>
            ///
            /// <para>False means nothing was written that a receiver needs. Callers that frame the
            /// payload themselves must not emit a record for it.</para>
            /// </summary>
            public delegate bool SerializeDeltaDelegate(ref NetShiftBitWriter writer, ref T current, ref T baseline, bool isController = true);
            public delegate void DeserializeDeltaDelegate(ref NetShiftBitReader reader, ref T baseline, out T state);

            /// <summary>
            /// Whether any replicated field differs between two captures of this state.
            /// </summary>
            /// <remarks>
            /// This is the delta's own dirty-mask computation with the writing removed, and it is
            /// generated from the same field list in the same loop, so the two cannot disagree about
            /// what "changed" means.
            /// <para>It exists because the question has to be answered ONCE PER ENTITY PER TICK
            /// rather than once per (peer, entity) pair. At 5,000 entities and 100 peers the packer
            /// would otherwise ask ~102,000 times to get 5,000 distinct answers — and it could not
            /// ask at all, because the obvious native memcmp of current against baseline can never
            /// compare equal: <c>IStateData.Tick</c> differs on every capture and native code does
            /// not know its offset.</para>
            /// <para><b>Controller-only fields count as changes here.</b> Whether a controller-only
            /// field is on the wire depends on WHICH peer is being served, which this cannot know,
            /// so it answers conservatively: an entity whose only movement was in a controller-only
            /// field is polled for every peer, and every non-controller peer's codec then reports an
            /// empty mask and is elided one step later. Answering the other way would silently
            /// withhold the controller's own update.</para>
            /// </remarks>
            public delegate bool HasChangedDelegate(ref T current, ref T previous);
            public delegate void SerializeKeyframeDelegate(ref NetShiftBitWriter writer, ref T state, bool isController = true);
            public delegate void DeserializeKeyframeDelegate(ref NetShiftBitReader reader, out T state);
            public delegate void DetectChangesDelegate(ref T current, ref T baseline, object behaviour);

            /// <summary>
            /// Blends two received snapshots for rendering a remote entity — the LERP rung of the
            /// degradation ladder documented on <c>HitboxTimeline::get_interpolated_state</c> in
            /// <c>NetShiftCore/src/state/lag_comp.rs</c>, which is the wire contract both sides run.
            ///
            /// Only fields marked [NetShiftInterpolate] are blended. Everything else STEPS: it holds
            /// <paramref name="a"/> until <c>t &gt;= 1</c> and only then takes <paramref name="b"/>,
            /// because a value the server held from tick A to tick B was A for that whole interval —
            /// taking B early renders a value from the future.
            ///
            /// Null when the generator emitted nothing for T, which is the case for every struct
            /// that opts out — callers must treat null as "snap to newest", not as an error.
            /// </summary>
            public delegate void InterpolateDelegate(in T a, in T b, float t, out T result);

            /// <summary>
            /// The CATMULL-ROM rung of the same ladder: blends between <paramref name="p1"/> and
            /// <paramref name="p2"/> with <paramref name="p0"/> and <paramref name="p3"/> supplying
            /// the tangents. Callers must only reach for this with all four control points genuinely
            /// in hand and evenly spaced — a missing or unevenly spaced endpoint drops to
            /// <see cref="InterpolateDelegate"/>, it does NOT get substituted with its neighbour.
            /// (Catmull-Rom with a duplicated endpoint is a clamped-tangent spline, a third curve
            /// that neither side would reproduce; the Rust side used to do exactly that and it is
            /// called out as a defect in the contract comment.)
            ///
            /// Quaternion fields slerp p1→p2 on this rung too, exactly as on the lerp rung.
            /// </summary>
            public delegate void InterpolateCatmullDelegate(in T p0, in T p1, in T p2, in T p3, float t, out T result);

            public static SerializeDeltaDelegate SerializeDelta;
            public static HasChangedDelegate HasChanged;
            public static DeserializeDeltaDelegate DeserializeDelta;
            public static SerializeKeyframeDelegate SerializeKeyframe;
            public static DeserializeKeyframeDelegate DeserializeKeyframe;
            public static DetectChangesDelegate DetectChanges;
            public static InterpolateDelegate Interpolate;
            public static InterpolateCatmullDelegate InterpolateCatmull;

            public static FunctionPointer<SerializeDeltaRawDelegate> SerializeDeltaRaw;
            public static FunctionPointer<SerializeKeyframeRawDelegate> SerializeKeyframeRaw;
        }
    }
}




