using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;

namespace NetShiftBenchmarks.BouncingCubes
{
    public struct EmptyInput : IInputData, INetSerializable
    {
        public uint Tick { get; set; }
        [field: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        public bool IsExtrapolated { get; set; }
        public void Serialize(NetDataWriter writer) { writer.Put(Tick); writer.Put(IsExtrapolated); }
        public void Deserialize(NetDataReader reader) { Tick = reader.GetUInt(); IsExtrapolated = reader.GetBool(); }
    }

    public partial struct BouncingCubeState : INetShiftTransformState
    {
        public uint Tick { get; set; }
        public Vector3 Position { get; set; }
        public Quaternion Rotation { get; set; }
    }
}
