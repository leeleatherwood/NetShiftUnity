// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public class HitValidationRequestMessage : INetSerializable
    {
        public uint RequestId { get; set; }
        public uint TargetEntityId { get; set; }
        public float ClientAckFrame { get; set; }
        public UnityEngine.Vector3 RayOrigin { get; set; }
        public UnityEngine.Vector3 RayDirection { get; set; }
        public float MaxDistance { get; set; }

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(RequestId);
            writer.Put(TargetEntityId);
            writer.Put(ClientAckFrame);
            writer.Put(RayOrigin.x); writer.Put(RayOrigin.y); writer.Put(RayOrigin.z);
            writer.Put(RayDirection.x); writer.Put(RayDirection.y); writer.Put(RayDirection.z);
            writer.Put(MaxDistance);
        }

        public void Deserialize(NetDataReader reader)
        {
            RequestId = reader.GetUInt();
            TargetEntityId = reader.GetUInt();
            ClientAckFrame = reader.GetFloat();
            RayOrigin = new UnityEngine.Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
            RayDirection = new UnityEngine.Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
            MaxDistance = reader.GetFloat();
        }
    }
}

