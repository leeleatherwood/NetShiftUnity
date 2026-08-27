using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace NetShiftBenchmarks.CSP
{
    [System.Serializable]
    public struct CSPCharacterInput : IInputData, INetSerializable
    {
        public float Horizontal;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        public bool JumpPressed;
        
        public uint _tick;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        public bool _isExtrapolated;
        public uint _remoteTick;

        public uint Tick { get => _tick; set => _tick = value; }
        public bool IsExtrapolated { get => _isExtrapolated; set => _isExtrapolated = value; }
        public uint RemoteTick { get => _remoteTick; set => _remoteTick = value; }

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Horizontal);
            writer.Put(JumpPressed);
            writer.Put(_tick);
            writer.Put(_isExtrapolated);
            writer.Put(_remoteTick);
        }

        public void Deserialize(NetDataReader reader)
        {
            Horizontal = reader.GetFloat();
            JumpPressed = reader.GetBool();
            _tick = reader.GetUInt();
            _isExtrapolated = reader.GetBool();
            _remoteTick = reader.GetUInt();
        }
    }
}
