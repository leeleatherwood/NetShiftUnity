// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    public interface INetShiftController 
    {
        INetShiftPawn ControlledPawn { get; }

        void TakeControl(INetShiftPawn pawn);
    }
}
