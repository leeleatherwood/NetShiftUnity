// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{

    public interface IPredictedNetShiftEntity<TInput, TState>
        where TInput : IInputData, new()
        where TState : IStateData, new()
    {

        void ExecuteInput(TInput input, bool isResimulation);

        TState CaptureState();

        void RestoreState(TState state);

        bool NeedsReconciliation(TState predictedState, TState serverState)
        {
            return true;
        }
    }
}

