using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace NetShiftBenchmarks.CSP
{
    [System.Serializable]
    public struct CSPCharacterState : INetShiftTransformState
    {
        public Vector3 Position;
        public Quaternion Rotation;
        public float YVelocity;

        public uint _tick;
        public uint Tick { get => _tick; set => _tick = value; }

        Vector3 INetShiftTransformState.Position => Position;
        Quaternion INetShiftTransformState.Rotation => Rotation;
    }
}
