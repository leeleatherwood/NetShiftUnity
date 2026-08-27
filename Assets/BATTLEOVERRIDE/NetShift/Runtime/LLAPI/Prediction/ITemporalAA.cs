// [NetShift LLAPI]
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    /// <summary>
    /// LLAPI contract for visual prediction error smoothing.
    /// The HLAPI's NetShiftTemporalAA implements this.
    /// </summary>
    public interface ITemporalAA
    {
        void ApplyPredictionErrorOffset(Vector3 positionError, Quaternion rotationError);
    }
}
