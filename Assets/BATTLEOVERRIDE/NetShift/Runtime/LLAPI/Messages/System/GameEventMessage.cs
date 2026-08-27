// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public class GameEventMessage : INetSerializable
    {
        public byte[] EventData { get; set; }

        public void Serialize(NetDataWriter writer)
        {
            // PutBytesWithLength matches the reflection path's array handling (WriteArray -> PutBytesWithLength).
            writer.PutBytesWithLength(EventData ?? global::System.Array.Empty<byte>());
        }

        public void Deserialize(NetDataReader reader)
        {
            EventData = reader.GetBytesWithLength();
        }
    }
}

