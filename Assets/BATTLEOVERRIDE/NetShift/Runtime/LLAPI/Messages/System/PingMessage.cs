// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public class PingMessage : INetSerializable
    {
        // A server-owned sequence number, not a timestamp: RttMonitor tracks which
        // sequence is currently outstanding per connection and only accepts a Pong that
        // echoes it back exactly once. A wall-clock Time field let a peer forge a Pong
        // with an arbitrary elapsed time with no corresponding Ping ever having been
        // sent, inflating the measured RTT (and with it the anti-lag-switch rewind
        // window) at will.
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
