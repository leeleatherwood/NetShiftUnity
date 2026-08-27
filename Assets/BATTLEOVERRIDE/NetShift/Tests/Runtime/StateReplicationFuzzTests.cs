using BATTLEOVERRIDE;
using NUnit.Framework;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using System;
using BATTLEOVERRIDE.NetShift.Generated.BATTLEOVERRIDENetShiftTests;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class StateReplicationFuzzTests
    {
        [SetUp]
        public void SetUp()
        {
            NetShiftStateGenerated.Register();
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;
        }

        [Test]
        public void DeserializeKeyframe_WithstandsGarbageData_FixedSeed()
        {
            RunKeyframeFuzzTest(new System.Random(42));
        }

        [Test]
        public void DeserializeKeyframe_WithstandsGarbageData_RandomSeed()
        {
            var seed = Environment.TickCount;
            LogShift.Log($"[StateReplicationFuzzTest] Running keyframe fuzz with seed: {seed}");
            RunKeyframeFuzzTest(new System.Random(seed));
        }

        [Test]
        public void DeserializeDelta_WithstandsGarbageData_FixedSeed()
        {
            RunDeltaFuzzTest(new System.Random(42));
        }

        [Test]
        public void DeserializeDelta_WithstandsGarbageData_RandomSeed()
        {
            var seed = Environment.TickCount;
            LogShift.Log($"[StateReplicationFuzzTest] Running delta fuzz with seed: {seed}");
            RunDeltaFuzzTest(new System.Random(seed));
        }

        private unsafe void RunKeyframeFuzzTest(System.Random rnd)
        {
            for (int i = 0; i < 1000; i++)
            {
                int bufferSize = rnd.Next(1, 100);
                byte[] garbage = new byte[bufferSize];
                rnd.NextBytes(garbage);

                var garbageNative = new NativeArray<byte>(garbage, Allocator.Temp);
                var reader = new NetShiftBitReader((byte*)garbageNative.GetUnsafePtr(), bufferSize);
                
                try
                {
                    NetShiftStateGenerated.DeserializeKeyframe_MockStateData(ref reader, out var _);
                }
                catch (Exception e)
                {
                    Assert.Fail($"DeserializeKeyframe threw an exception with garbage data: {e}");
                }

                garbageNative.Dispose();
            }
        }

        private unsafe void RunDeltaFuzzTest(System.Random rnd)
        {
            var baseline = new MockStateData();

            for (int i = 0; i < 1000; i++)
            {
                int bufferSize = rnd.Next(1, 100);
                byte[] garbage = new byte[bufferSize];
                rnd.NextBytes(garbage);

                var garbageNative = new NativeArray<byte>(garbage, Allocator.Temp);
                var reader = new NetShiftBitReader((byte*)garbageNative.GetUnsafePtr(), bufferSize);

                try
                {
                    NetShiftStateGenerated.DeserializeDelta_MockStateData(ref reader, ref baseline, out var _);
                }
                catch (Exception e)
                {
                    Assert.Fail($"DeserializeDelta threw an exception with garbage data: {e}");
                }

                garbageNative.Dispose();
            }
        }
    }
}
