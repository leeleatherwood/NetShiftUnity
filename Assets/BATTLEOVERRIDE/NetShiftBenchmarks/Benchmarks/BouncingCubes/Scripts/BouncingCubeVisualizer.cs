using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace NetShiftBenchmarks.BouncingCubes
{
    public class BouncingCubeVisualizer : NetShiftPredictedBehaviour<EmptyInput, BouncingCubeState>
    {
        public override void ExecuteInput(EmptyInput input, bool isResimulation)
        {
            // Do nothing, no input
        }

        public override BouncingCubeState CaptureState()
        {
            return new BouncingCubeState
            {
                Position = transform.position,
                Rotation = transform.rotation
            };
        }

        public override void RestoreState(BouncingCubeState state)
        {
            transform.position = state.Position;
            transform.rotation = state.Rotation;
        }
    }
}
