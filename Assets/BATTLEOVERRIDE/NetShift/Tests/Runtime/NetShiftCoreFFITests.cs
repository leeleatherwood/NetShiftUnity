using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using System;
using NUnit.Framework;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class NetShiftCoreFFITests
    {
        /// <summary>
        /// This fixture's own native context.
        ///
        /// <para>The spatial trees, the replication table, the lag compensator and the event queue
        /// used to be process globals that persisted across every test here - and across Play
        /// sessions in the Editor, since the DLL stays loaded - so this fixture had to reset them
        /// before AND after every test and could still be polluted by anything running in
        /// parallel. A context per fixture makes the isolation structural instead of procedural,
        /// and the destroy in TearDown is also the leak check: a handle that outlives its fixture
        /// shows up in netshift_context_count.</para>
        /// </summary>
        private ulong _ctx;

        [SetUp]
        public void SetUp()
        {
            NetShiftCoreNative.LoadNativeLibrary();
            _ctx = NetShiftCoreNative.CreateContext();
            Assert.AreNotEqual(0UL, _ctx, "could not create a native context - every test below would be a no-op");
        }

        [TearDown]
        public void TearDown()
        {
            Assert.IsTrue(NetShiftCoreNative.DestroyContext(_ctx), "the fixture's context was already gone at TearDown");
            _ctx = 0;
        }

        [Test]
        public unsafe void FFI_Math_BasicCall_DoesNotCrash()
        {
            int result = NetShiftCoreNative.netshift_dispatch_command(_ctx, NetShiftCoreNative.FfiCommandType.TestMath, null, 0);
            Assert.AreEqual(1, result, "The Rust FFI boundary did not return the expected test value.");
        }

        [Test]
        public unsafe void FFI_Serialization_Buffer_WriteAndRead()
        {
            var buffer = new NativeArray<byte>(1024, Allocator.Temp);
            
            var payload = new NetShiftCoreNative.TestSerializationPayload
            {
                buffer = (byte*)buffer.GetUnsafePtr(),
                len = (uint)buffer.Length
            };

            int result = NetShiftCoreNative.netshift_dispatch_command(
                _ctx,
                NetShiftCoreNative.FfiCommandType.TestSerialization, 
                &payload, 
                sizeof(NetShiftCoreNative.TestSerializationPayload)
            );
            Assert.AreEqual(1, result, "The Rust serialization FFI test failed buffer write/read roundtrip.");
            
            buffer.Dispose();
        }

        [Test]
        public unsafe void FFI_Spatial_AOI_Query()
        {
            var flatObserverIds = new NativeArray<uint>(1, Allocator.Temp);
            var peerOffsets = new NativeArray<int2>(1, Allocator.Temp);
            var outResults = new NativeArray<uint>(32, Allocator.Temp);
            var outCounts = new NativeArray<int>(1, Allocator.Temp);
            
            flatObserverIds[0] = 1;
            peerOffsets[0] = new int2(0, 1);
            
            var payload = new NetShiftCoreNative.TestAoiPayload
            {
                positionsPtr = null, // Mocking positions for now in test
                positionsLen = 0,
                outVisiblePtr = (uint*)outResults.GetUnsafePtr(),
                outVisibleLen = (uint)outResults.Length
            };
            
            int result = NetShiftCoreNative.netshift_dispatch_command(
                _ctx,
                NetShiftCoreNative.FfiCommandType.TestAoi,
                &payload,
                sizeof(NetShiftCoreNative.TestAoiPayload)
            );
            
            Assert.AreEqual(1, result, "The Rust AOI FFI query failed.");
            
            flatObserverIds.Dispose();
            peerOffsets.Dispose();
            outResults.Dispose();
            outCounts.Dispose();
        }

        [Test]
        public unsafe void FFI_Snapshot_Interpolation_Query()
        {
            var push1 = new NetShiftCoreNative.TestPushSnapshotPayload { entityId = 100, tick = 10, position = new Vector3(0, 0, 0) };
            NetShiftCoreNative.netshift_dispatch_command(_ctx, NetShiftCoreNative.FfiCommandType.TestPushSnapshot, &push1, sizeof(NetShiftCoreNative.TestPushSnapshotPayload));
            
            var push2 = new NetShiftCoreNative.TestPushSnapshotPayload { entityId = 100, tick = 11, position = new Vector3(10, 0, 0) };
            NetShiftCoreNative.netshift_dispatch_command(_ctx, NetShiftCoreNative.FfiCommandType.TestPushSnapshot, &push2, sizeof(NetShiftCoreNative.TestPushSnapshotPayload));
            
            var push3 = new NetShiftCoreNative.TestPushSnapshotPayload { entityId = 100, tick = 12, position = new Vector3(20, 0, 0) };
            NetShiftCoreNative.netshift_dispatch_command(_ctx, NetShiftCoreNative.FfiCommandType.TestPushSnapshot, &push3, sizeof(NetShiftCoreNative.TestPushSnapshotPayload));

            Vector3 interpolatedPos;
            var query = new NetShiftCoreNative.TestQuerySnapshotPayload
            {
                entityId = 100,
                exactTick = 11.5f,
                outPos = &interpolatedPos
            };

            int result = NetShiftCoreNative.netshift_dispatch_command(_ctx, NetShiftCoreNative.FfiCommandType.TestQuerySnapshot, &query, sizeof(NetShiftCoreNative.TestQuerySnapshotPayload));
            
            Assert.AreEqual(1, result, "The Rust lag compensation query failed.");
            Assert.AreEqual(15.0f, interpolatedPos.x, 0.001f, "Interpolated X position does not match.");
            Assert.AreEqual(0.0f, interpolatedPos.y, 0.001f, "Interpolated Y position does not match.");
            Assert.AreEqual(0.0f, interpolatedPos.z, 0.001f, "Interpolated Z position does not match.");
        }

        // --- PHASE 5.5: Generalized Prediction MVP ---
        private static int s_ResimulatedTickCount = 0;
        private static uint s_LastResimulatedEntity = 0;

        private static unsafe void PollTestEvents(ulong ctx)
        {
            byte[] tempBuf = new byte[1024];
            fixed (byte* bufferPtr = tempBuf)
            {
                int eventType = 0;
                uint connectionId = 0;
                byte channelId = 0;
                int dataLen = 0;

                while (NetShiftCoreNative.netshift_poll_event(
                    ctx,
                    &eventType,
                    &connectionId,
                    &channelId,
                    bufferPtr,
                    tempBuf.Length,
                    &dataLen
                ) > 0)
                {
                    if ((NetShiftCoreNative.FfiEventType)eventType == NetShiftCoreNative.FfiEventType.ResimulateTick)
                    {
                        s_ResimulatedTickCount++;
                        s_LastResimulatedEntity = connectionId;
                        uint tickValue = (uint)dataLen;
                        Debug.Log($"[FFI Event Bus] Polled resimulate for Entity {connectionId} at Tick {tickValue}!");
                    }
                }
            }
        }

        [Test]
        public unsafe void FFI_Prediction_Strategy_And_Callback()
        {
            // Clear any stale events
            PollTestEvents(_ctx);

            // 1. Register Entity 1 with ServerAuthOnly
            var reg1 = new NetShiftCoreNative.RegisterEntityPredictionPayload { entityId = 1, mode = NetShiftCoreNative.PredictionMode.ServerAuthOnly };
            NetShiftCoreNative.netshift_dispatch_command(_ctx, NetShiftCoreNative.FfiCommandType.RegisterEntityPrediction, &reg1, sizeof(NetShiftCoreNative.RegisterEntityPredictionPayload));
            
            // 2. Register Entity 2 with StrictCSP
            var reg2 = new NetShiftCoreNative.RegisterEntityPredictionPayload { entityId = 2, mode = NetShiftCoreNative.PredictionMode.StrictCSP };
            NetShiftCoreNative.netshift_dispatch_command(_ctx, NetShiftCoreNative.FfiCommandType.RegisterEntityPrediction, &reg2, sizeof(NetShiftCoreNative.RegisterEntityPredictionPayload));

            s_ResimulatedTickCount = 0;

            // 3. Test Entity 1 (ServerAuth)
            var rec1 = new NetShiftCoreNative.TestPredictionReconcilePayload { entityId = 1, serverSnapshotTick = 100, currentClientTick = 105 };
            NetShiftCoreNative.netshift_dispatch_command(_ctx, NetShiftCoreNative.FfiCommandType.TestPredictionReconcile, &rec1, sizeof(NetShiftCoreNative.TestPredictionReconcilePayload));
            
            PollTestEvents(_ctx);
            Assert.AreEqual(0, s_ResimulatedTickCount, "ServerAuth should not have triggered any resimulation events.");

            // 4. Test Entity 2 (StrictCSP)
            var rec2 = new NetShiftCoreNative.TestPredictionReconcilePayload { entityId = 2, serverSnapshotTick = 100, currentClientTick = 105 };
            NetShiftCoreNative.netshift_dispatch_command(_ctx, NetShiftCoreNative.FfiCommandType.TestPredictionReconcile, &rec2, sizeof(NetShiftCoreNative.TestPredictionReconcilePayload));
            
            PollTestEvents(_ctx);
            Assert.AreEqual(6, s_ResimulatedTickCount, "StrictCSP should have triggered exactly 6 resimulation events.");
            Assert.AreEqual(2u, s_LastResimulatedEntity, "StrictCSP should have passed the correct entity ID.");
        }

        [Unity.Burst.BurstCompile]
        [AOT.MonoPInvokeCallback(typeof(SerializeKeyframeRawDelegate))]
        private static unsafe void MockSerializeKeyframeRaw(byte* buffer, int capacity, int* bytesWritten, void* statePtr, uint targetConnectionId, ulong controllerId)
        {
            *bytesWritten = 10;
        }

        [Test]
        public unsafe void FFI_Snapshot_Broadcasting_Test()
        {
            // BroadcastSnapshots (opcode 7) was deleted as dead code - it duplicated the
            // live ComputeAoi + BroadcastSnapshotsFiltered pair while mutating the same
            // global spatial trees, and was reachable only from this test. Exercise the
            // real two-step pipeline instead, with explicit non-degenerate world bounds
            // (the exact bug this pipeline was fixed to catch - see task #20).
            var stateBuffer = new NativeArray<byte>(32 * 16, Allocator.Temp);

            var entityInfo = new NetShiftCoreNative.FfiEntityStateHistoryInfo
            {
                EntityId = 1,
                DomainId = 0,
                Position = UnityEngine.Vector3.zero,
                Capacity = 32,
                StateBufferPtr = stateBuffer.GetUnsafePtr(),
                Stride = 16,
                PrefabId = 1,
                OwnerId = 0,
                ControllerId = 0,
                SerializeKeyframeRaw = Unity.Burst.BurstCompiler.CompileFunctionPointer<SerializeKeyframeRawDelegate>(MockSerializeKeyframeRaw),
                SerializeDeltaRaw = default
            };

            // The peer observes entity 1 and is positioned to observe itself - a
            // zero-distance self-observation lands inside CloseRange, so the AOI query
            // should report it visible whenever the world bounds passed through the
            // payload actually reach the spatial tree (rather than being silently
            // discarded in favor of a hardcoded default).
            var observerEntities = new NativeArray<uint>(1, Allocator.Temp);
            observerEntities[0] = 1;

            var visibleOut = new NativeArray<uint>(1, Allocator.Temp);
            int visibleOutCount = 0;

            // The visibility-change output the packer writes: this entity is new to this peer, so
            // the one change it should report is an enter. Capacity 2 because the buffer's bound is
            // one enter plus one exit per entity.
            var visibilityChanges = new NativeArray<uint>(2, Allocator.Temp);
            int visibilityChangeCount = -1;

            // Same sentinel discipline as visibilityChangeCount: -1 is a value the native side
            // cannot legitimately produce, so "ComputeAoi wrote a real 0 here" is distinguishable
            // from "ComputeAoi never touched this". One entity against a cap of 16 truncates
            // nothing, so the correct answer is a written 0.
            int discardedCount = -1;

            var peerInfo = new NetShiftCoreNative.FfiPeerInfo
            {
                ConnectionId = 100,
                BaseTick = 10,
                CloseRange = 10f,
                FarRange = 30f,
                ObserverCount = 1,
                ObserverEntitiesPtr = (uint*)observerEntities.GetUnsafePtr(),
                ObservedDomainCount = 0,
                ObservedDomainsPtr = null,
                VisibleOutCapacity = 1,
                VisibleOutPtr = (uint*)visibleOut.GetUnsafePtr(),
                VisibleOutCount = &visibleOutCount,
                VisibilityChangesCapacity = visibilityChanges.Length,
                VisibilityChangesPtr = (uint*)visibilityChanges.GetUnsafePtr(),
                VisibilityChangesCount = &visibilityChangeCount,
                DiscardedOutPtr = &discardedCount
            };

            var payload = new NetShiftCoreNative.BroadcastSnapshotsPayload
            {
                CurrentTick = 11,
                // The two-rung default ladder, which is what `FarRangeLodRate = 10` used to say:
                // close range every tick, everything out to far range every tenth. Hysteresis off,
                // so the entity's visibility here depends only on the ranges.
                TierCount = 2,
                TierInterval0 = 1,
                TierInterval1 = 10,
                TierSplit0 = 0f,
                TierSplit1 = 1f,
                AoiHysteresis = 0f,
                MaxVisibleEntitiesPerPeer = 16,
                UseOctree = 0,
                PeerCount = 1,
                PeersPtr = &peerInfo,
                EntityCount = 1,
                EntitiesPtr = &entityInfo,
                MaxFragmentChunkSize = 768,
                WorldBoundsMin = new UnityEngine.Vector3(-100f, -100f, -100f),
                WorldBoundsMax = new UnityEngine.Vector3(100f, 100f, 100f)
            };

            int aoiResult = NetShiftCoreNative.netshift_dispatch_command(_ctx, NetShiftCoreNative.FfiCommandType.ComputeAoi, &payload, sizeof(NetShiftCoreNative.BroadcastSnapshotsPayload));
            Assert.AreEqual(1, aoiResult, "The Rust ComputeAoi FFI boundary failed.");
            Assert.AreEqual(1, visibleOutCount, "Entity 1 should be visible to its own self-observing peer within CloseRange.");
            Assert.AreEqual(1u, visibleOut[0], "The visible entity ID should be entity 1, unmasked (within CloseRange, not LOD-restricted).");

            int broadcastResult = NetShiftCoreNative.netshift_dispatch_command(_ctx, NetShiftCoreNative.FfiCommandType.BroadcastSnapshotsFiltered, &payload, sizeof(NetShiftCoreNative.BroadcastSnapshotsPayload));
            Assert.AreEqual(1, broadcastResult, "The Rust snapshot broadcasting FFI boundary failed.");

            // The visibility diff moved into the packer with per-entity baselines, so this is the
            // boundary test for it: a "returned without failing" assertion would pass identically
            // if the native side never wrote the buffer at all, which is why the count starts at -1.
            Assert.AreEqual(1, visibilityChangeCount,
                "BroadcastSnapshotsFiltered must report exactly one visibility change: entity 1 entering this peer's view for the first time.");
            Assert.AreEqual(1u, visibilityChanges[0],
                "An enter is the bare entity id; the LOD bit marks an exit.");

            Assert.AreEqual(0, discardedCount,
                "One entity against a cap of 16 truncates nothing, so ComputeAoi must write a real 0 " +
                "here. Still -1 means it never wrote the field at all, which is the state the managed " +
                "[AOI Backpressure] warning spent its whole life reading.");

            stateBuffer.Dispose();
            observerEntities.Dispose();
            visibleOut.Dispose();
            visibilityChanges.Dispose();
        }

        /// <summary>
        /// The AOI backpressure count, at the boundary that was broken: native computes it, C# must
        /// receive it through <c>FfiPeerInfo.DiscardedOutPtr</c>.
        ///
        /// <para>Ten entities against a cap of four is a scenario that provably truncates — the
        /// visible count coming back as exactly the cap is asserted first, so the discard assertion
        /// cannot pass for the wrong reason (an empty AOI result also discards nothing). N is ten
        /// rather than the production 1025 because truncation is a property of exceeding the cap,
        /// not of the cap's size, and this way the whole scenario is ten structs on the stack.</para>
        ///
        /// <para>This is the C# half of the guard;
        /// <c>compute_aoi_reports_the_discarded_count_through_the_peer_struct</c> in
        /// <c>NetShiftCore/src/core/broadcaster.rs</c> is the Rust half. Both are needed: the Rust
        /// test proves the core writes the field, and this one proves the two struct layouts agree
        /// about where it is.</para>
        /// </summary>
        [Test]
        public unsafe void FFI_ComputeAoi_ReportsTruncatedEntityCount()
        {
            const int EntityCount = 10;
            const int MaxVisible = 4;

            var entities = new NativeArray<NetShiftCoreNative.FfiEntityStateHistoryInfo>(EntityCount, Allocator.Temp);
            for (int i = 0; i < EntityCount; i++)
            {
                entities[i] = new NetShiftCoreNative.FfiEntityStateHistoryInfo
                {
                    EntityId = (uint)(i + 1),
                    DomainId = 0,
                    // Spread along +x, all well inside CloseRange so far-range LOD throttling plays
                    // no part: every one of the ten is a plain visible candidate competing for the
                    // four slots.
                    Position = new UnityEngine.Vector3(i * 2f, 0f, 0f),
                    Capacity = 0,
                    StateBufferPtr = null,
                    Stride = 0,
                    PrefabId = 0,
                    OwnerId = 0,
                    ControllerId = 0,
                    LastChangeTick = 0,
                    SerializeKeyframeRaw = default,
                    SerializeDeltaRaw = default
                };
            }

            var observerEntities = new NativeArray<uint>(1, Allocator.Temp);
            observerEntities[0] = 1; // entity 1, at the origin, observes for this peer

            var visibleOut = new NativeArray<uint>(MaxVisible, Allocator.Temp);
            int visibleOutCount = -1;
            int discardedCount = -1;

            var peerInfo = new NetShiftCoreNative.FfiPeerInfo
            {
                ConnectionId = 200,
                BaseTick = 0,
                CloseRange = 1000f,
                FarRange = 1000f,
                ObserverCount = 1,
                ObserverEntitiesPtr = (uint*)observerEntities.GetUnsafePtr(),
                ObservedDomainCount = 0,
                ObservedDomainsPtr = null,
                VisibleOutCapacity = MaxVisible,
                VisibleOutPtr = (uint*)visibleOut.GetUnsafePtr(),
                VisibleOutCount = &visibleOutCount,
                VisibilityChangesCapacity = 0,
                VisibilityChangesPtr = null,
                VisibilityChangesCount = null,
                SnapshotByteBudget = 0,
                DiscardedOutPtr = &discardedCount
            };

            var payload = new NetShiftCoreNative.BroadcastSnapshotsPayload
            {
                CurrentTick = 1,
                // One rung, every tick: no ladder, so nothing here is throttled and the visible
                // count is the truncation result and nothing else.
                TierCount = 1,
                TierInterval0 = 1,
                TierInterval1 = 1,
                TierInterval2 = 1,
                TierSplit0 = 1f,
                TierSplit1 = 1f,
                TierSplit2 = 1f,
                AoiHysteresis = 0f,
                MaxVisibleEntitiesPerPeer = MaxVisible,
                UseOctree = 0,
                PeerCount = 1,
                PeersPtr = &peerInfo,
                EntityCount = EntityCount,
                EntitiesPtr = (NetShiftCoreNative.FfiEntityStateHistoryInfo*)entities.GetUnsafePtr(),
                MaxFragmentChunkSize = 768,
                WorldBoundsMin = new UnityEngine.Vector3(-1000f, -1000f, -1000f),
                WorldBoundsMax = new UnityEngine.Vector3(1000f, 1000f, 1000f)
            };

            int aoiResult = NetShiftCoreNative.netshift_dispatch_command(
                _ctx,
                NetShiftCoreNative.FfiCommandType.ComputeAoi,
                &payload,
                sizeof(NetShiftCoreNative.BroadcastSnapshotsPayload));
            Assert.AreEqual(1, aoiResult, "The Rust ComputeAoi FFI boundary failed.");

            // The vacuity guard. If the AOI found fewer than MaxVisible candidates then nothing was
            // truncated, and a zero discard count below would be correct rather than a bug - so the
            // scenario has to be shown to truncate before its discard count means anything.
            Assert.AreEqual(MaxVisible, visibleOutCount,
                $"Precondition: {EntityCount} entities all inside CloseRange must fill the cap of " +
                $"{MaxVisible} exactly. Anything less and this scenario does not truncate, which " +
                $"would make the discard assertion below vacuous.");

            Assert.AreNotEqual(-1, discardedCount,
                "ComputeAoi never wrote DiscardedOutPtr. This is precisely the defect: the managed " +
                "broadcaster then sums its own buffer and reports no backpressure while six entities " +
                "per peer per tick are being dropped.");
            Assert.AreEqual(EntityCount - MaxVisible, discardedCount,
                $"{EntityCount} candidates truncated to {MaxVisible} discards {EntityCount - MaxVisible}.");

            entities.Dispose();
            observerEntities.Dispose();
            visibleOut.Dispose();
        }

        [Test]
        public unsafe void FFI_Diagnostics_CallbackOnPanic_Works()
        {
            bool callbackCalled = false;
            NetShiftCoreNative.LogCallbackDelegate logCb = (level, message) =>
            {
                if (level == 3 && message.Contains("Rust FFI Panic Caught"))
                {
                    callbackCalled = true;
                }
            };
            
            NetShiftCoreNative.LoadNativeLibrary();
            var fp = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(logCb);
            NetShiftCoreNative.netshift_register_log_callback(fp);
            
            try
            {
                NetShiftCoreNative.netshift_dispatch_command(_ctx, NetShiftCoreNative.FfiCommandType.TestTriggerPanic, null, 0);
            }
            finally
            {
                NetShiftCoreNative.netshift_register_log_callback(IntPtr.Zero);
            }
            
            Assert.IsTrue(callbackCalled, "The native log callback was not invoked when Rust panicked.");
            GC.KeepAlive(logCb);
        }
    }
}
