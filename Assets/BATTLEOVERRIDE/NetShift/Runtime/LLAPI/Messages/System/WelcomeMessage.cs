// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public class WelcomeMessage : INetSerializable
    {
        public WelcomeMessage() {}
        public uint ServerTick;
        public string PeerId;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(ServerTick);
            writer.Put(PeerId ?? string.Empty);
        }

        public void Deserialize(NetDataReader reader)
        {
            ServerTick = reader.GetUInt();
            PeerId = reader.GetString();
        }
    }
}
