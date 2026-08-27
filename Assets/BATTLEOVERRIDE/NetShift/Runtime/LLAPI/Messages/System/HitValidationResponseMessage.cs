// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public class HitValidationResponseMessage : INetSerializable
    {
        public uint RequestId { get; set; }
        public bool IsHit { get; set; }
        public UnityEngine.Vector3 HitPoint { get; set; }
        public UnityEngine.Vector3 HitNormal { get; set; }
        public uint HitEntityId { get; set; }
        public byte HitboxType { get; set; }

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(RequestId);
            writer.Put(IsHit);
            if (IsHit)
            {
                writer.Put(HitPoint.x); writer.Put(HitPoint.y); writer.Put(HitPoint.z);
                writer.Put(HitNormal.x); writer.Put(HitNormal.y); writer.Put(HitNormal.z);
                writer.Put(HitEntityId);
                writer.Put(HitboxType);
            }
        }

        public void Deserialize(NetDataReader reader)
        {
            RequestId = reader.GetUInt();
            IsHit = reader.GetBool();
            if (IsHit)
            {
                HitPoint = new UnityEngine.Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
                HitNormal = new UnityEngine.Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
                HitEntityId = reader.GetUInt();
                HitboxType = reader.GetByte();
            }
        }
    }
}

