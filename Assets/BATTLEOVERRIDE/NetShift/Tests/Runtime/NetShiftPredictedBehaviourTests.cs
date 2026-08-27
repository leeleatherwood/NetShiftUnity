using NUnit.Framework;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class NetShiftPredictedBehaviourTests
    {
        public struct BehaviourTestInput : IInputData
        {
            public uint Tick { get; set; }
            [field: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
            public bool IsExtrapolated { get; set; }
            public float MoveAmount;
        }

        public struct BehaviourTestState : INetShiftTransformState
        {
            public uint Tick { get; set; }
            public Vector3 Position { get; set; }
            public Quaternion Rotation { get; set; }
        }

        public class BehaviourTestPredictedBehaviour : NetShiftPredictedBehaviour<BehaviourTestInput, BehaviourTestState>
        {
            public float Speed = 1f;
            public Vector3 Position = Vector3.zero;

            public override void ExecuteInput(BehaviourTestInput input, bool isResimulation)
            {
                Position.x += input.MoveAmount * Speed;
            }

            public override BehaviourTestState CaptureState()
            {
                return new BehaviourTestState
                {
                    Tick = Identity.Peer != null ? Identity.Peer.Tick.CurrentTick : 0,
                    Position = Position,
                    Rotation = Quaternion.identity
                };
            }

            public override void RestoreState(BehaviourTestState state)
            {
                Position = state.Position;
            }

            public override bool NeedsReconciliation(BehaviourTestState predictedState, BehaviourTestState serverState)
            {
                return Vector3.Distance(predictedState.Position, serverState.Position) > 0.01f;
            }

            public void InvokeAwake()
            {
                Awake();
            }

            public void InvokeOnDestroy()
            {
                OnDestroy();
            }

            public void TestClientReconcile(BehaviourTestState serverState, uint serverTick, uint ackTick, uint currentTick)
            {
                ClientReconcile(serverState, serverTick, ackTick, currentTick);
            }
        }

        [SetUp]
        public void SetUp()
        {
            // Setup dummy serialization delegates so no exceptions are thrown when resolving caches
            NetShiftStateSerializerRegistry.Cache<BehaviourTestState>.SerializeKeyframe = (ref BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftBitWriter w, ref BehaviourTestState s, bool isController) => {
                w.WriteFloat(s.Position.x);
            };
            NetShiftStateSerializerRegistry.Cache<BehaviourTestState>.DeserializeKeyframe = (ref BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftBitReader r, out BehaviourTestState s) => {
                s = new BehaviourTestState {
                    Position = new Vector3(r.ReadFloat(), 0f, 0f),
                    Rotation = Quaternion.identity
                };
            };
            NetShiftStateSerializerRegistry.Cache<BehaviourTestState>.DetectChanges = (ref BehaviourTestState current, ref BehaviourTestState baseline, object behaviour) => {};
        }

        [TearDown]
        public void TearDown()
        {
            NetShiftStateSerializerRegistry.Cache<BehaviourTestState>.SerializeKeyframe = null;
            NetShiftStateSerializerRegistry.Cache<BehaviourTestState>.DeserializeKeyframe = null;
            NetShiftStateSerializerRegistry.Cache<BehaviourTestState>.DetectChanges = null;
        }

        [Test]
        public void ClientPredictInput_SavesStateAndExecutesInput()
        {
            var go = new GameObject();
            var identity = go.AddComponent<NetShiftEntity>();
            var behaviour = go.AddComponent<BehaviourTestPredictedBehaviour>();
            behaviour.InvokeAwake();

            behaviour.ClientPredictInput(new BehaviourTestInput { MoveAmount = 5f }, 1);

            Assert.AreEqual(5f, behaviour.Position.x, "Input execution failed to modify position");
            
            var state = behaviour.GetPredictedState(1);
            Assert.AreEqual(1u, state.Tick);
            Assert.AreEqual(5f, state.Position.x, "Predicted state was not saved in buffer correctly");

            behaviour.InvokeOnDestroy();
            GameObject.DestroyImmediate(go);
        }


    }
}
