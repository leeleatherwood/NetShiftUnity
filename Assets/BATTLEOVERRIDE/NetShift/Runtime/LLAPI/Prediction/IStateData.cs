// [NetShift LLAPI]
namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    public interface IStateData
    {
        uint Tick { get; set; }
    }

    public interface INetShiftTransformState : IStateData
    {
        UnityEngine.Vector3 Position { get; }
        UnityEngine.Quaternion Rotation { get; }
    }
}
