// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public class EntityOwnershipChangeMessage : INetSerializable
    {
        public uint EntityId { get; set; }

        /// <summary>
        /// The new durable ID of the Shard that has State Authority over this entity.
        /// </summary>
        public ulong OwnerId { get; set; }

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(EntityId);
            writer.Put(OwnerId);
        }

        public void Deserialize(NetDataReader reader)
        {
            EntityId = reader.GetUInt();
            OwnerId = reader.GetULong();
        }
    }
}

