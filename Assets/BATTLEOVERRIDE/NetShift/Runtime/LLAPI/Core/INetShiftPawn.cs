// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    public interface INetShiftPawn
    {
        INetShiftController Controller { get; }

        void OnGainedControl(INetShiftController controller);
    }
}
