using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;
using BATTLEOVERRIDE.NetShift.Generated.BATTLEOVERRIDENetShiftTests;
using BATTLEOVERRIDE.NetShift.LLAPI.Animation;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    // A mock state data for testing the source generator
    public struct MockStateData : IStateData
    {
        public uint Tick { get; set; }
        public Vector3 Position;
        public float Health;
    }

    public struct MockStateVarintAndPacking : IStateData
    {
        public uint Tick { get; set; }
        
        [NetShiftRange(0, 3)]
        public int WeaponSlot;

        [NetShiftRange(0, 15)]
        public int ArmorType;

        public int DefaultInt;

        public byte ActiveElements;

        [NetShiftFixedBuffer(nameof(ActiveElements))]
        public unsafe fixed byte Buffer[16];

        public Unity.Collections.FixedString32Bytes Name;
    }

    public struct MockStateAdvanced : IStateData
    {
        public uint Tick { get; set; }
        public int? OptionalValue;
        public float? OptionalFloat;
        public NetworkTimer Timer { get; set; }

        [NetShiftPosition(-100f, 100f, 0.01f)]
        public Vector3? OptionalPosition { get; set; }
    }

    public struct MockStateControllerOnly : IStateData
    {
        public uint Tick { get; set; }
        public Vector3 Position;

        [NetShiftVar(ControllerOnly = true)]
        public Vector3 Velocity;
    }

    // Regression coverage for the enum-serializes-to-zero-bytes fix: before that fix,
    // IsCustomStruct(type) returned true for any user-namespace enum (a value type with
    // SpecialType.None), which routed it into the custom-struct branch. GetSerializableMembers
    // on an enum returns only its static/const constant fields (all filtered out), so nothing
    // was ever written or read for the member - it silently serialized to zero bytes and
    // deserialized to default(TEnum).
    public enum MockIntBackedEnum : int
    {
        Alpha = 0,
        Beta = 1000000,
        Gamma = -42,
    }

    public struct MockStateWithIntEnum : IStateData
    {
        public uint Tick { get; set; }
        public MockIntBackedEnum Mode;
        public Vector3 Position;
    }

    public class GeneratedStateTests
    {
        [SetUp]
        public void SetUp()
        {
            NetShiftStateGenerated.Register();
        }

        [Test]
        public unsafe void SourceGenerator_CreatesKeyframeSerializer()
        {
            // Ensure the generated code registered the mock state
            var rawSerialize = NetShiftStateSerializerRegistry.Cache<MockStateData>.SerializeKeyframeRaw;
            Assert.IsTrue(rawSerialize.IsCreated, "SerializeKeyframeRaw function pointer was not generated or registered.");

            var rawDeserialize = NetShiftStateSerializerRegistry.Cache<MockStateData>.DeserializeKeyframe;
            Assert.IsNotNull(rawDeserialize, "DeserializeKeyframe delegate was not generated or registered.");

            var writer = new DataStreamWriter(1024, Allocator.Temp);
            var originalState = new MockStateData
            {
                Tick = 12345,
                Position = new Vector3(10f, 20f, 30f),
                Health = 99.5f
            };

            // Call raw serialization
            int bytesWritten = 0;
            var tempArray = new NativeArray<byte>(1024, Allocator.Temp);
            byte* ptr = (byte*)tempArray.GetUnsafePtr();
            
            rawSerialize.Invoke(ptr, 1024, &bytesWritten, (void*)UnsafeUtility.AddressOf(ref originalState), 0, 0);
            Assert.Greater(bytesWritten, 0, "DataStreamWriter should have data written to it.");

            var reader = new NetShiftBitReader((byte*)tempArray.GetUnsafePtr(), bytesWritten);
            rawDeserialize.Invoke(ref reader, out var deserializedState);
            tempArray.Dispose();

            // IStateData.Tick is intentionally never written to the wire (see the
            // generator's stateDataTickProperty exclusion) - the receiver's default-
            // initialized copy keeps its default value regardless of what the sender's
            // Tick was, not because of a bug but because nothing reads it off the wire.
            Assert.AreEqual(0u, deserializedState.Tick, "Tick must stay at its default value - it is not serialized.");
            Assert.AreEqual(originalState.Position, deserializedState.Position);
            Assert.AreEqual(originalState.Health, deserializedState.Health);
        }

        [Test]
        public unsafe void SourceGenerator_CreatesDeltaSerializer()
        {
            var rawSerializeDelta = NetShiftStateSerializerRegistry.Cache<MockStateData>.SerializeDeltaRaw;
            Assert.IsTrue(rawSerializeDelta.IsCreated, "SerializeDeltaRaw function pointer was not generated or registered.");

            var rawDeserializeDelta = NetShiftStateSerializerRegistry.Cache<MockStateData>.DeserializeDelta;
            Assert.IsNotNull(rawDeserializeDelta, "DeserializeDelta delegate was not generated or registered.");

            var baselineState = new MockStateData
            {
                Tick = 100,
                Position = new Vector3(0, 0, 0),
                Health = 100f
            };

            // Create a current state with only Position changed
            var currentState = new MockStateData
            {
                Tick = 100, // No change
                Position = new Vector3(1, 2, 3), // Changed!
                Health = 100f // No change
            };

            int bytesWritten = 0;
            var tempArray = new NativeArray<byte>(1024, Allocator.Temp);
            byte* ptr = (byte*)tempArray.GetUnsafePtr();
            
            rawSerializeDelta.Invoke(ptr, 1024, &bytesWritten, (void*)UnsafeUtility.AddressOf(ref currentState), (void*)UnsafeUtility.AddressOf(ref baselineState), 0, 0);
            
            // Expected length: 1 byte for mask (byte) + 12 bytes for Vector3 = 13 bytes total
            Assert.AreEqual(13, bytesWritten, "Delta length should be mask + Vector3 only.");

            var reader = new NetShiftBitReader((byte*)tempArray.GetUnsafePtr(), bytesWritten);
            rawDeserializeDelta.Invoke(ref reader, ref baselineState, out var deserializedState);
            tempArray.Dispose();

            // IStateData.Tick is intentionally never written to the wire, so delta
            // deserialization - which starts by copying `typed = baseline` - leaves Tick
            // at whatever the baseline held, not whatever currentState.Tick was.
            Assert.AreEqual(baselineState.Tick, deserializedState.Tick, "Tick must retain the baseline's value - it is not part of the delta.");
            Assert.AreEqual(currentState.Position, deserializedState.Position);
            Assert.AreEqual(currentState.Health, deserializedState.Health);
        }

        [Test]
        public unsafe void SourceGenerator_ControllerOnlyExcludesFields()
        {
            var rawSerializeDelta = NetShiftStateSerializerRegistry.Cache<MockStateControllerOnly>.SerializeDeltaRaw;
            var rawDeserializeDelta = NetShiftStateSerializerRegistry.Cache<MockStateControllerOnly>.DeserializeDelta;

            var baselineState = new MockStateControllerOnly
            {
                Tick = 100,
                Position = new Vector3(0, 0, 0),
                Velocity = new Vector3(0, 0, 0)
            };

            var currentState = new MockStateControllerOnly
            {
                Tick = 100,
                Position = new Vector3(1, 1, 1),
                Velocity = new Vector3(5, 5, 5)
            };

            // 1. Test isController = true (simulate controller target)
            int bytesWrittenAsController = 0;
            var tempArrayController = new NativeArray<byte>(1024, Allocator.Temp);
            byte* ptrController = (byte*)tempArrayController.GetUnsafePtr();
            // Pass targetConnectionId = 1, controllerId = 1 (matches)
            rawSerializeDelta.Invoke(ptrController, 1024, &bytesWrittenAsController, (void*)UnsafeUtility.AddressOf(ref currentState), (void*)UnsafeUtility.AddressOf(ref baselineState), 1, 1);
            
            var readerC = new NetShiftBitReader((byte*)tempArrayController.GetUnsafePtr(), bytesWrittenAsController);
            rawDeserializeDelta.Invoke(ref readerC, ref baselineState, out var deserializedAsController);
            tempArrayController.Dispose();

            Assert.AreEqual(new Vector3(5, 5, 5), deserializedAsController.Velocity, "Controller should receive Velocity.");
            Assert.AreEqual(new Vector3(1, 1, 1), deserializedAsController.Position);

            // 2. Test isController = false (simulate proxy target)
            int bytesWrittenAsProxy = 0;
            var tempArrayProxy = new NativeArray<byte>(1024, Allocator.Temp);
            byte* ptrProxy = (byte*)tempArrayProxy.GetUnsafePtr();
            // Pass targetConnectionId = 2, controllerId = 1 (mismatch)
            rawSerializeDelta.Invoke(ptrProxy, 1024, &bytesWrittenAsProxy, (void*)UnsafeUtility.AddressOf(ref currentState), (void*)UnsafeUtility.AddressOf(ref baselineState), 2, 1);
            
            var readerP = new NetShiftBitReader((byte*)tempArrayProxy.GetUnsafePtr(), bytesWrittenAsProxy);
            rawDeserializeDelta.Invoke(ref readerP, ref baselineState, out var deserializedAsProxy);
            tempArrayProxy.Dispose();

            Assert.AreEqual(new Vector3(0, 0, 0), deserializedAsProxy.Velocity, "Proxy should NOT receive Velocity, preserving baseline.");
            Assert.AreEqual(new Vector3(1, 1, 1), deserializedAsProxy.Position, "Proxy should still receive standard properties like Position.");
            
            // The proxy packet should be smaller since it omitted the 12 bytes of Velocity!
            Assert.Less(bytesWrittenAsProxy, bytesWrittenAsController, "Proxy payload should be smaller since it omitted ControllerOnly fields.");
        }

        [Test]
        public unsafe void SourceGenerator_OptimizesVarintPackingAndFixedBuffers()
        {
            var rawSerialize = NetShiftStateSerializerRegistry.Cache<MockStateVarintAndPacking>.SerializeKeyframeRaw;
            var rawDeserialize = NetShiftStateSerializerRegistry.Cache<MockStateVarintAndPacking>.DeserializeKeyframe;

            Assert.IsTrue(rawSerialize.IsCreated, "SerializeKeyframeRaw function pointer was not generated or registered.");
            Assert.IsNotNull(rawDeserialize, "DeserializeKeyframe delegate was not generated or registered.");

            var originalState = new MockStateVarintAndPacking
            {
                Tick = 1,
                WeaponSlot = 2,
                ArmorType = 9,
                DefaultInt = 456,
                ActiveElements = 5,
                Name = "Bob"
            };
            for (int i = 0; i < 5; i++)
            {
                originalState.Buffer[i] = (byte)(10 + i);
            }

            int bytesWritten = 0;
            var tempArray = new NativeArray<byte>(1024, Allocator.Temp);
            byte* ptr = (byte*)tempArray.GetUnsafePtr();
            
            rawSerialize.Invoke(ptr, 1024, &bytesWritten, (void*)UnsafeUtility.AddressOf(ref originalState), 0, 0);

            var reader = new NetShiftBitReader((byte*)tempArray.GetUnsafePtr(), bytesWritten);
            rawDeserialize.Invoke(ref reader, out var deserializedState);
            tempArray.Dispose();

            Assert.AreEqual(0u, deserializedState.Tick, "Tick must stay at its default value - it is not serialized.");
            Assert.AreEqual(originalState.WeaponSlot, deserializedState.WeaponSlot);
            Assert.AreEqual(originalState.ArmorType, deserializedState.ArmorType);
            Assert.AreEqual(originalState.DefaultInt, deserializedState.DefaultInt);
            Assert.AreEqual(originalState.ActiveElements, deserializedState.ActiveElements);
            Assert.AreEqual(originalState.Name, deserializedState.Name);
            for (int i = 0; i < 5; i++)
            {
                Assert.AreEqual(originalState.Buffer[i], deserializedState.Buffer[i]);
            }
        }

        [Test]
        public unsafe void SourceGenerator_NullableAndTimer_Symmetry()
        {
            var rawSerialize = NetShiftStateSerializerRegistry.Cache<MockStateAdvanced>.SerializeKeyframeRaw;
            var rawDeserialize = NetShiftStateSerializerRegistry.Cache<MockStateAdvanced>.DeserializeKeyframe;

            var originalState = new MockStateAdvanced
            {
                Tick = 12345,
                OptionalValue = 42,
                OptionalFloat = null,
                Timer = new NetworkTimer { EndTick = 999 },
                OptionalPosition = new Vector3(10.5f, 20.3f, -50.1f)
            };

            int bytesWritten = 0;
            var tempArray = new NativeArray<byte>(1024, Allocator.Temp);
            byte* ptr = (byte*)tempArray.GetUnsafePtr();
            
            rawSerialize.Invoke(ptr, 1024, &bytesWritten, (void*)UnsafeUtility.AddressOf(ref originalState), 0, 0);
            
            var reader = new NetShiftBitReader((byte*)tempArray.GetUnsafePtr(), bytesWritten);
            rawDeserialize.Invoke(ref reader, out var deserializedState);
            tempArray.Dispose();

            Assert.AreEqual(0u, deserializedState.Tick, "Tick must stay at its default value - it is not serialized.");
            Assert.AreEqual(originalState.OptionalValue.HasValue, deserializedState.OptionalValue.HasValue);
            Assert.AreEqual(originalState.OptionalValue.Value, deserializedState.OptionalValue.Value);
            Assert.IsFalse(deserializedState.OptionalFloat.HasValue);
            Assert.AreEqual(originalState.Timer.EndTick, deserializedState.Timer.EndTick);
            Assert.AreEqual(originalState.OptionalPosition.HasValue, deserializedState.OptionalPosition.HasValue);
            Assert.IsTrue(Vector3.Distance(originalState.OptionalPosition.Value, deserializedState.OptionalPosition.Value) < 0.05f);

            // Test null symmetry
            var originalStateNull = new MockStateAdvanced
            {
                Tick = 12346,
                OptionalValue = null,
                OptionalFloat = null,
                Timer = new NetworkTimer { EndTick = 1000 },
                OptionalPosition = null
            };

            bytesWritten = 0;
            var tempArrayNull = new NativeArray<byte>(1024, Allocator.Temp);
            byte* ptrNull = (byte*)tempArrayNull.GetUnsafePtr();
            rawSerialize.Invoke(ptrNull, 1024, &bytesWritten, (void*)UnsafeUtility.AddressOf(ref originalStateNull), 0, 0);
            
            var readerNull = new NetShiftBitReader((byte*)tempArrayNull.GetUnsafePtr(), bytesWritten);
            rawDeserialize.Invoke(ref readerNull, out var deserializedStateNull);
            tempArrayNull.Dispose();

            Assert.IsFalse(deserializedStateNull.OptionalValue.HasValue);
            Assert.IsFalse(deserializedStateNull.OptionalPosition.HasValue);
            Assert.AreEqual(originalStateNull.Timer.EndTick, deserializedStateNull.Timer.EndTick);
        }

        [Test]
        public unsafe void Deserializer_HandlesFuzzedAndMalformedDataSafely()
        {
            var rawDeserialize = NetShiftStateSerializerRegistry.Cache<MockStateVarintAndPacking>.DeserializeKeyframe;
            Assert.IsNotNull(rawDeserialize);

            var rand = new System.Random(42);

            // Test 1: Empty payload
            {
                using (var nativeData = new NativeArray<byte>(0, Allocator.Temp))
                {
                    var reader = new NetShiftBitReader((byte*)nativeData.GetUnsafePtr(), nativeData.Length);
                    rawDeserialize.Invoke(ref reader, out var deserializedState);
                }
            }

            // Test 2: Truncated payloads of varying sizes
            for (int size = 1; size <= 20; size++)
            {
                var fuzzedData = new byte[size];
                rand.NextBytes(fuzzedData);
                using (var nativeData = new NativeArray<byte>(fuzzedData, Allocator.Temp))
                {
                    var reader = new NetShiftBitReader((byte*)nativeData.GetUnsafePtr(), nativeData.Length);
                    rawDeserialize.Invoke(ref reader, out var deserializedState);
                }
            }

            // Test 3: Large garbage payloads (fuzz testing)
            for (int i = 0; i < 50; i++)
            {
                int size = rand.Next(1, 1024);
                var fuzzedData = new byte[size];
                rand.NextBytes(fuzzedData);
                using (var nativeData = new NativeArray<byte>(fuzzedData, Allocator.Temp))
                {
                    var reader = new NetShiftBitReader((byte*)nativeData.GetUnsafePtr(), nativeData.Length);
                    rawDeserialize.Invoke(ref reader, out var deserializedState);
                }
            }
        }

        [Test]
        public unsafe void SourceGenerator_CreatesHumanoidAnimationStateSerializer()
        {
            var rawSerialize = NetShiftStateSerializerRegistry.Cache<HumanoidAnimationState>.SerializeKeyframeRaw;
            var rawDeserialize = NetShiftStateSerializerRegistry.Cache<HumanoidAnimationState>.DeserializeKeyframe;

            Assert.IsTrue(rawSerialize.IsCreated, "SerializeKeyframeRaw function pointer was not generated or registered.");
            Assert.IsNotNull(rawDeserialize, "DeserializeKeyframe delegate was not generated or registered.");

            var originalState = new HumanoidAnimationState
            {
                Tick = 12345,
                Pose = new NetShiftHumanoidPose
                {
                    LOD = NetShiftPoseLOD.Expressive,
                    HipsPosition = new Vector3(1.1f, 2.2f, 3.3f)
                }
            };
            
            // Set some dummy bones, including the LAST element of the 56-entry array.
            // Regression coverage for the FixedSize element-vs-byte-count bug: BoneRotations
            // is `fixed ushort[56]` = 112 bytes, but the generator used to pass the element
            // count (56) directly as a BYTE count to WriteBytesUnsafe/ReadBytesUnsafe, so
            // only the first 56 bytes (elements 0-27) ever round-tripped. Element 55 sits at
            // byte offset 110-111 - entirely outside that old truncated window - so it could
            // never have round-tripped correctly before the fix.
            var pose = originalState.Pose.Value;
            pose.BoneRotations[0] = 5000;
            pose.BoneRotations[55] = 4321;
            pose.FaceBlendShapes[0] = 128;
            originalState.Pose = pose;

            int bytesWritten = 0;
            var tempArray = new NativeArray<byte>(1024, Allocator.Temp);
            byte* ptr = (byte*)tempArray.GetUnsafePtr();

            rawSerialize.Invoke(ptr, 1024, &bytesWritten, (void*)UnsafeUtility.AddressOf(ref originalState), 0, 0);
            // Full payload is Tick (varint) + Pose HasValue (1) + LOD (1) + BoneRotations
            // (112, full fix) + FaceBlendShapes (52) + HipsPosition (12, unquantized raw
            // blit - see NetShiftHumanoidPose's own doc comment). Before the fix,
            // BoneRotations alone was 56 bytes short of that.
            Assert.GreaterOrEqual(bytesWritten, 1 + 1 + 112 + 52 + 12, "Humanoid pose payload is missing bytes - BoneRotations may be truncated again.");

            var reader = new NetShiftBitReader((byte*)tempArray.GetUnsafePtr(), bytesWritten);
            rawDeserialize.Invoke(ref reader, out var deserializedState);
            tempArray.Dispose();

            Assert.AreEqual(0u, deserializedState.Tick, "Tick must stay at its default value - it is not serialized.");
            Assert.IsTrue(deserializedState.Pose.HasValue);
            var deserializedPose = deserializedState.Pose.Value;
            Assert.AreEqual(NetShiftPoseLOD.Expressive, deserializedPose.LOD);
            Assert.AreEqual(5000, deserializedPose.BoneRotations[0]);
            Assert.AreEqual(4321, deserializedPose.BoneRotations[55], "The last element of BoneRotations did not round-trip - the fixed buffer is being truncated.");
            Assert.AreEqual(128, deserializedPose.FaceBlendShapes[0]);
            Assert.IsTrue(Vector3.Distance(originalState.Pose.Value.HipsPosition, deserializedPose.HipsPosition) < 0.05f);

            // Test nullable (culled pose)
            var originalStateNull = new HumanoidAnimationState
            {
                Tick = 12346,
                Pose = null
            };

            bytesWritten = 0;
            var tempArrayNull = new NativeArray<byte>(1024, Allocator.Temp);
            byte* ptrNull = (byte*)tempArrayNull.GetUnsafePtr();
            rawSerialize.Invoke(ptrNull, 1024, &bytesWritten, (void*)UnsafeUtility.AddressOf(ref originalStateNull), 0, 0);
            
            // Tick is no longer serialized at all, so a culled/null Pose now writes
            // exactly 1 byte total: the nullable wrapper's HasValue = false marker.
            Assert.AreEqual(1, bytesWritten, "Null pose should serialize to exactly 1 byte (the nullable HasValue marker) now that Tick is not written.");

            var readerNull = new NetShiftBitReader((byte*)tempArrayNull.GetUnsafePtr(), bytesWritten);
            rawDeserialize.Invoke(ref readerNull, out var deserializedStateNull);
            tempArrayNull.Dispose();

            Assert.IsFalse(deserializedStateNull.Pose.HasValue);
        }

        [Test]
        public unsafe void SourceGenerator_RoundTripsIntBackedEnum()
        {
            // Complements SourceGenerator_CreatesHumanoidAnimationStateSerializer, which
            // covers a byte-backed enum (NetShiftPoseLOD). This covers an int-backed one,
            // including a negative value, to prove the fix is not width- or sign-specific.
            var rawSerialize = NetShiftStateSerializerRegistry.Cache<MockStateWithIntEnum>.SerializeKeyframeRaw;
            var rawDeserialize = NetShiftStateSerializerRegistry.Cache<MockStateWithIntEnum>.DeserializeKeyframe;

            Assert.IsTrue(rawSerialize.IsCreated, "SerializeKeyframeRaw function pointer was not generated or registered.");
            Assert.IsNotNull(rawDeserialize, "DeserializeKeyframe delegate was not generated or registered.");

            foreach (var value in new[] { MockIntBackedEnum.Alpha, MockIntBackedEnum.Beta, MockIntBackedEnum.Gamma })
            {
                var originalState = new MockStateWithIntEnum
                {
                    Tick = 42,
                    Mode = value,
                    Position = new Vector3(1f, 2f, 3f)
                };

                int bytesWritten = 0;
                var tempArray = new NativeArray<byte>(1024, Allocator.Temp);
                byte* ptr = (byte*)tempArray.GetUnsafePtr();

                rawSerialize.Invoke(ptr, 1024, &bytesWritten, (void*)UnsafeUtility.AddressOf(ref originalState), 0, 0);
                Assert.Greater(bytesWritten, 0, "State with an enum field should still serialize non-enum members.");

                var reader = new NetShiftBitReader((byte*)tempArray.GetUnsafePtr(), bytesWritten);
                rawDeserialize.Invoke(ref reader, out var deserializedState);
                tempArray.Dispose();

                Assert.AreEqual(0u, deserializedState.Tick, "Tick must stay at its default value - it is not serialized.");
                Assert.AreEqual(originalState.Position, deserializedState.Position);
                Assert.AreEqual(value, deserializedState.Mode, $"enum value {value} did not survive the round trip - it would previously deserialize as default(MockIntBackedEnum) == Alpha");
            }
        }
    }
}
