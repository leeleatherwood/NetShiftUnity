// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public class KickMessage : INetSerializable
    {
        public string Reason { get; set; }

        // Hand-written so this never reaches the reflection serializer. Declaration order and primitives match
        // what the reflection path emitted (Put(string)/GetString), so the wire format is unchanged.
        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Reason ?? string.Empty);
        }

        public void Deserialize(NetDataReader reader)
        {
            Reason = reader.GetString();
        }
    }
}

