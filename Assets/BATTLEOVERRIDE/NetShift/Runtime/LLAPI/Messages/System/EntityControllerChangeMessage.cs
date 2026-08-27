// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public class EntityControllerChangeMessage : INetSerializable
    {
        public uint EntityId { get; set; }

        /// <summary>
        /// The new persistent Platform ID of the player who has Input Authority.
        /// </summary>
        public ulong ControllerId { get; set; }

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(EntityId);
            writer.Put(ControllerId);
        }

        public void Deserialize(NetDataReader reader)
        {
            EntityId = reader.GetUInt();
            ControllerId = reader.GetULong();
        }
    }
}

