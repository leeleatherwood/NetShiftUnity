// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public class PongMessage : INetSerializable
    {
        // Echoes the Sequence from the PingMessage this Pong answers. RttMonitor
        // validates this against a server-owned outstanding-ping table before trusting
        // it for an RTT sample - see the comment on PingMessage.Sequence.
        public uint Sequence;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Sequence);
        }

        public void Deserialize(NetDataReader reader)
        {
            Sequence = reader.GetUInt();
        }
    }
}
