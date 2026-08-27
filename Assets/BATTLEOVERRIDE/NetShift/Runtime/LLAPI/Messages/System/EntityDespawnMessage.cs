// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public class EntityDespawnMessage : INetSerializable
    {
        public uint EntityId { get; set; }

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(EntityId);
        }

        public void Deserialize(NetDataReader reader)
        {
            EntityId = reader.GetUInt();
        }
    }
}

