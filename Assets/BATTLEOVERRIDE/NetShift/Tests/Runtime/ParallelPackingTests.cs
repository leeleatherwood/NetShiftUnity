using NUnit.Framework;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.Generated.BATTLEOVERRIDENetShiftTests;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// The managed half of the parallel packing loop's safety argument.
    ///
    /// <para>The native packer walks its peers on rayon workers, which means it invokes
    /// <c>SerializeKeyframeRaw</c> / <c>SerializeDeltaRaw</c> — Burst-compiled C# statics reached
    /// through a raw <c>extern "C"</c> pointer — from N native threads at once. The bytes those
    /// calls produce end up in a packet a client decodes, so a data race inside one of them is not
    /// a crash: it is a plausible, wrong snapshot, and with value-delta encoding a wrong snapshot
    /// poisons the baseline the next delta is applied to.</para>
    ///
    /// <para>"They allocate nothing managed and write only into caller-supplied buffers, so they
    /// should be re-entrant" is an argument, not evidence — and it has a specific hole:
    /// <c>BurstCompiler.CompileFunctionPointer</c> falls back to
    /// <c>Marshal.GetFunctionPointerForDelegate</c> when Burst compilation is off, which the source
    /// generator already documents at the <c>[AOT.MonoPInvokeCallback]</c> it emits for exactly
    /// that case. That fallback makes every call a reverse P/Invoke into Mono from a thread Mono
    /// has never seen, which is a different proposition entirely.</para>
    ///
    /// <para>So this asks the shipped pointers rather than reasoning about them. The Rust side
    /// (<c>NetShiftCore/src/core/codec_stress.rs</c>) digests what each codec writes
    /// single-threaded, then replays the whole entity set from rayon's workers and compares. Its
    /// own guard test — <c>the_harness_detects_a_codec_that_is_not_reentrant</c> — proves the
    /// comparison can fail, against a deliberately racy codec.</para>
    /// </summary>
    public class BurstCodecReentrancyTests
    {
        private ulong _ctx;

        /// <summary>
        /// Slots in each entity's state ring. Two distinct slots are all the delta path needs
        /// (current and baseline); eight keeps the modular arithmetic legible.
        /// </summary>
        private const int RingCapacity = 8;

        /// <summary>
        /// Entities in the stressed payload. Small on purpose: re-entrancy is a property of one
        /// codec being called twice at once, so it reproduces at 8 entities exactly as it does at
        /// 5,000, and the round count below is what buys the confidence instead.
        /// </summary>
        private const int EntityCount = 8;

        /// <summary>
        /// Rounds of the whole entity set, spread across rayon's pool. 512 x 8 entities x 4 calls
        /// is ~16k concurrent codec invocations, which takes well under a second.
        /// </summary>
        private const uint Iterations = 512;

        [SetUp]
        public void SetUp()
        {
            NetShiftStateGenerated.Register();
            NetShiftCoreNative.LoadNativeLibrary();
            _ctx = NetShiftCoreNative.CreateContext();
            Assert.AreNotEqual(0UL, _ctx, "could not create a native context - the test below would be a no-op");
        }

        [TearDown]
        public void TearDown()
        {
            Assert.IsTrue(NetShiftCoreNative.DestroyContext(_ctx), "the fixture's context was already gone at TearDown");
            _ctx = 0;
        }

        /// <summary>
        /// Every entity gets a ring whose slots differ, so both codecs have real work: the keyframe
        /// writes a populated struct and the delta finds a non-empty change mask between the
        /// current slot and the one behind it.
        /// </summary>
        private static ValueDeltaState StateFor(int entity, int slot)
        {
            return new ValueDeltaState
            {
                Tick = (uint)slot,
                Position = new Vector3(entity * 3.5f + slot, entity - slot * 0.25f, slot * 1.75f),
                Rotation = Quaternion.Euler(entity * 11f, slot * 23f, entity * slot * 3f),
                Planar = new Vector2(entity * 2f - slot, slot * 4f - entity),
                Score = entity * 1000 + slot,
                Health = 100f - entity - slot * 0.5f
            };
        }

        /// <summary>
        /// The prototype the whole parallel packing change was gated on.
        ///
        /// <para>Three assertions, and all three are load bearing. <b>Mismatches == 0</b> is the
        /// result. <b>PeakConcurrency &gt; 1</b> is what makes it mean anything — a run in which no
        /// two codec calls ever overlapped exercised no re-entrancy, so its zero is free.
        /// <b>Reference bytes &gt; 0</b> is the other half of that: a codec that wrote nothing at
        /// all would agree with itself on every thread.</para>
        /// </summary>
        [Test]
        public unsafe void BurstCodecs_ProduceIdenticalBytes_WhenCalledFromManyThreadsAtOnce()
        {
            var keyframeFn = NetShiftStateSerializerRegistry.Cache<ValueDeltaState>.SerializeKeyframeRaw;
            var deltaFn = NetShiftStateSerializerRegistry.Cache<ValueDeltaState>.SerializeDeltaRaw;
            Assert.IsTrue(keyframeFn.IsCreated && deltaFn.IsCreated,
                "the generated raw codecs for ValueDeltaState were never registered - NetShiftStateGenerated.Register() " +
                "did not run, and everything below would be stressing null pointers");

            // Which of the two things CompileFunctionPointer can hand over we are actually testing.
            // Not an assertion: BOTH answers are worth having, and the disabled case is the more
            // dangerous of the two, so a run under it is more evidence rather than less.
            Debug.Log($"[BurstCodecReentrancy] Unity.Burst.BurstCompiler.IsEnabled = {Unity.Burst.BurstCompiler.IsEnabled}");

            var rings = new NativeArray<ValueDeltaState>(EntityCount * RingCapacity, Allocator.Temp);
            var entities = new NativeArray<NetShiftCoreNative.FfiEntityStateHistoryInfo>(EntityCount, Allocator.Temp);
            var probe = new NativeArray<byte>(1024, Allocator.Temp);
            try
            {
                int stride = UnsafeUtility.SizeOf<ValueDeltaState>();
                byte* ringBase = (byte*)rings.GetUnsafePtr();

                for (int e = 0; e < EntityCount; e++)
                {
                    for (int s = 0; s < RingCapacity; s++)
                    {
                        rings[e * RingCapacity + s] = StateFor(e, s);
                    }

                    entities[e] = new NetShiftCoreNative.FfiEntityStateHistoryInfo
                    {
                        EntityId = (uint)(e + 1),
                        DomainId = 0,
                        Position = Vector3.zero,
                        Capacity = RingCapacity,
                        StateBufferPtr = ringBase + (long)e * RingCapacity * stride,
                        Stride = stride,
                        PrefabId = 1,
                        OwnerId = (ulong)(e + 1),
                        // Half the entities are controlled by connection 1, so the stress harness's
                        // controller / non-controller pass covers both sides of the isController
                        // branch the generated codecs take.
                        ControllerId = (ulong)(e % 2 == 0 ? 1 : e + 100),
                        SerializeKeyframeRaw = keyframeFn,
                        SerializeDeltaRaw = deltaFn,
                        LastChangeTick = 0
                    };
                }

                // Non-vacuity: the codecs under stress must actually emit bytes. Identical output
                // across threads proves nothing if the output is empty on every thread.
                const uint CurrentTick = 5;
                byte* probePtr = (byte*)probe.GetUnsafePtr();
                byte* currentSlot = ringBase + (long)(CurrentTick % RingCapacity) * stride;
                byte* baselineSlot = ringBase + (long)((CurrentTick + RingCapacity - 1) % RingCapacity) * stride;
                int keyframeBytes = 0, deltaBytes = 0;
                keyframeFn.Invoke(probePtr, probe.Length, &keyframeBytes, currentSlot, 1u, 1UL);
                deltaFn.Invoke(probePtr, probe.Length, &deltaBytes, currentSlot, baselineSlot, 1u, 1UL);
                Assert.Greater(keyframeBytes, 0, "the keyframe codec wrote nothing, so the stress run below would compare empty answers");
                Assert.Greater(deltaBytes, 0, "the delta codec wrote nothing, so the stress run below would compare empty answers");

                var payload = new NetShiftCoreNative.BroadcastSnapshotsPayload
                {
                    CurrentTick = CurrentTick,
                    TierCount = 2,
                    TierInterval0 = 1,
                    TierInterval1 = 5,
                    TierSplit0 = 0f,
                    TierSplit1 = 1f,
                    AoiHysteresis = 0f,
                    MaxVisibleEntitiesPerPeer = 1024,
                    UseOctree = 1,
                    PeerCount = 0,
                    PeersPtr = null,
                    EntityCount = EntityCount,
                    EntitiesPtr = (NetShiftCoreNative.FfiEntityStateHistoryInfo*)entities.GetUnsafePtr(),
                    MaxFragmentChunkSize = 1200,
                    WorldBoundsMin = new Vector3(-100f, -100f, -100f),
                    WorldBoundsMax = new Vector3(100f, 100f, 100f)
                };

                bool ok = NetShiftCoreNative.StressCodecReentrancy(
                    _ctx, &payload, Iterations, out var report);

                Assert.IsTrue(ok, "netshift_stress_codec_reentrancy reported a failure - nothing below was measured");
                Assert.AreEqual((uint)EntityCount, report.EntitiesExercised,
                    "the harness skipped entities, so it did not stress the codecs it was given");
                Assert.GreaterOrEqual(report.Invocations, (ulong)Iterations * EntityCount * 4,
                    "fewer codec calls than the requested rounds imply - the run was cut short");

                Assert.Greater(report.PeakConcurrency, 1u,
                    $"peak concurrency was {report.PeakConcurrency}: no two codec calls were ever inside the " +
                    "generated code at the same time, so a zero mismatch count proves nothing about " +
                    "re-entrancy. Fix the harness before trusting any result from it.");

                Assert.AreEqual(0UL, report.Mismatches,
                    $"{report.Mismatches} of {report.Invocations} concurrent codec invocations produced different " +
                    "bytes than the same call did single-threaded. The generated codecs are NOT re-entrant, and " +
                    "the native packer must not walk its peers in parallel.");

                Debug.Log($"[BurstCodecReentrancy] {report.Invocations} invocations, peak concurrency " +
                          $"{report.PeakConcurrency}, {report.Mismatches} mismatches.");
            }
            finally
            {
                probe.Dispose();
                entities.Dispose();
                rings.Dispose();
            }
        }
    }
}
