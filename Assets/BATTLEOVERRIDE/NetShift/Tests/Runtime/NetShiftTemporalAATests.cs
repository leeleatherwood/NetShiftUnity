using System;
using NUnit.Framework;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    [TestFixture]
    public class NetShiftTemporalAATests
    {
        private static Vector3 GetPositionErrorOffset(NetShiftTemporalAA aa)
        {
            var field = typeof(NetShiftTemporalAA).GetField("_positionErrorOffset",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.IsNotNull(field, "NetShiftTemporalAA no longer has a _positionErrorOffset field");
            return (Vector3)field.GetValue(aa);
        }

        // Regression guard for the 60be411 rewrite, which dropped the interface without any compile
        // error: NetShiftPredictionManager resolves ITemporalAA with GetComponent, so losing it turns
        // prediction error smoothing into a silent no-op rather than a build break.
        [Test]
        public void NetShiftTemporalAA_ImplementsITemporalAA()
        {
            var go = new GameObject();
            try
            {
                var aa = go.AddComponent<NetShiftTemporalAA>();
                Assert.IsInstanceOf<ITemporalAA>(aa, "NetShiftTemporalAA must implement ITemporalAA or error smoothing silently stops running");
                Assert.IsNotNull(go.GetComponent<ITemporalAA>(), "GetComponent<ITemporalAA>() must resolve, which is how NetShiftPredictionManager finds it");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void ApplyPredictionErrorOffset_AccumulatesSuccessiveCorrections()
        {
            var go = new GameObject();
            try
            {
                var aa = go.AddComponent<NetShiftTemporalAA>();
                aa.ApplyPredictionErrorOffset(new Vector3(0.1f, 0f, 0f), Quaternion.identity);
                aa.ApplyPredictionErrorOffset(new Vector3(0.2f, 0f, 0f), Quaternion.identity);

                Vector3 offset = GetPositionErrorOffset(aa);
                Assert.AreEqual(0.3f, offset.x, 0.0001f, "Successive corrections should compose into one offset");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        // A respawn or teleport is not a misprediction worth hiding: smoothing one makes the character
        // glide across the map, which reads far worse than the snap it replaced.
        [Test]
        public void ApplyPredictionErrorOffset_SnapsRatherThanSmoothingLargeCorrections()
        {
            var go = new GameObject();
            try
            {
                var aa = go.AddComponent<NetShiftTemporalAA>();
                aa.ApplyPredictionErrorOffset(new Vector3(0.5f, 0f, 0f), Quaternion.identity);
                aa.ApplyPredictionErrorOffset(new Vector3(100f, 0f, 0f), Quaternion.identity);

                Assert.AreEqual(Vector3.zero, GetPositionErrorOffset(aa), "A correction beyond errorSnapDistance must clear the offset, not smooth it");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Update_WithUnassignedRenderTransform_DoesNotThrow()
        {
            var go = new GameObject();
            try
            {
                var aa = go.AddComponent<NetShiftTemporalAA>();
                var update = typeof(NetShiftTemporalAA).GetMethod("Update",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                Assert.IsNotNull(update, "NetShiftTemporalAA no longer has an Update method");

                Assert.DoesNotThrow(() => update.Invoke(aa, null),
                    "An unassigned renderTransform must degrade quietly, not throw once per frame");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void TryGetHistoricalTransform_ExtractsTransformCorrectly()
        {
            var go = new GameObject();
            var identity = go.AddComponent<NetShiftEntity>();
            var behaviour = go.AddComponent<MockPredictionBehaviour>();
            var prediction = (INetShiftEntityPrediction)behaviour;

            var awakeMethod = typeof(NetShiftPredictedBehaviour<MockInput, MockTransformState>).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            awakeMethod.Invoke(behaviour, null);

            behaviour.NextPosition = new Vector3(10f, 20f, 30f);
            behaviour.NextRotation = Quaternion.Euler(0f, 90f, 0f);

            uint testTick = 42;
            prediction.ServerCaptureState(testTick);

            bool success = prediction.TryGetHistoricalTransform(testTick, out Vector3 pos, out Quaternion rot);

            Assert.IsTrue(success, "Failed to get historical transform from prediction buffer");
            Assert.AreEqual(new Vector3(10f, 20f, 30f), pos, "Position mismatch");
            Assert.AreEqual(Quaternion.Euler(0f, 90f, 0f), rot, "Rotation mismatch");

            var destroyMethod = typeof(NetShiftPredictedBehaviour<MockInput, MockTransformState>).GetMethod("OnDestroy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            destroyMethod.Invoke(behaviour, null);

            UnityEngine.Object.DestroyImmediate(go);
        }

        [Test]
        public void DetectChanges_InvokesOnChangeCallback()
        {
            var go = new GameObject();
            var behaviourObj = go.AddComponent<MockCallbackBehaviour>();

            bool registeredDelegateFired = false;
            NetShiftStateSerializerRegistry.Cache<MockTransformState>.DetectChanges = (ref MockTransformState current, ref MockTransformState baseline, object behaviour) =>
            {
                registeredDelegateFired = true;
                var b = (MockCallbackBehaviour)behaviour;
                b.OnSprintStateChanged((int)baseline.Tick, (int)current.Tick);
            };

            var current = new MockTransformState { Tick = 10 };
            var baseline = new MockTransformState { Tick = 5 };

            var detectChanges = NetShiftStateSerializerRegistry.Cache<MockTransformState>.DetectChanges;
            Assert.IsNotNull(detectChanges, "DetectChanges delegate was not registered correctly in cache");

            detectChanges(ref current, ref baseline, behaviourObj);

            Assert.IsTrue(registeredDelegateFired, "Delegate did not fire");
            Assert.IsTrue(behaviourObj.CallbackFired, "Callback method on behaviour did not fire");
            Assert.AreEqual(5, behaviourObj.OldVal, "Old value mismatch");
            Assert.AreEqual(10, behaviourObj.NewVal, "New value mismatch");

            NetShiftStateSerializerRegistry.Cache<MockTransformState>.DetectChanges = null;

            UnityEngine.Object.DestroyImmediate(go);
        }
    }

    public struct MockInput : IInputData
    {
        public uint Tick { get; set; }
        [field: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        public bool IsExtrapolated { get; set; }
    }

    public struct MockTransformState : INetShiftTransformState
    {
        public uint Tick { get; set; }
        public Vector3 Position { get; set; }
        public Quaternion Rotation { get; set; }
    }

    public class MockPredictionBehaviour : NetShiftPredictedBehaviour<MockInput, MockTransformState>
    {
        public Vector3 NextPosition;
        public Quaternion NextRotation;

        public override void ExecuteInput(MockInput input, bool isResimulation) {}
        public override MockTransformState CaptureState()
        {
            return new MockTransformState
            {
                Position = NextPosition,
                Rotation = NextRotation
            };
        }
        public override void RestoreState(MockTransformState state) {}
    }

    public class MockCallbackBehaviour : MonoBehaviour
    {
        public bool CallbackFired = false;
        public int OldVal;
        public int NewVal;

        public void OnSprintStateChanged(int oldVal, int newVal)
        {
            CallbackFired = true;
            OldVal = oldVal;
            NewVal = newVal;
        }
    }
}
