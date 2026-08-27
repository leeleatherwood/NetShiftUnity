// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public class ShardStatePayloadMessage : INetSerializable
    {
        public global::System.ArraySegment<byte> StateData { get; set; }

        public void Serialize(NetDataWriter writer)
        {
            if (StateData.Array == null || StateData.Count == 0)
            {
                writer.Put((uint)0);
            }
            else
            {
                writer.Put((uint)StateData.Count);
                writer.Put(StateData.Array, StateData.Offset, StateData.Count);
            }
        }

        public void Deserialize(NetDataReader reader)
        {
            uint len = reader.GetUInt();
            if (len > 0)
            {
                byte[] arr = new byte[len];
                reader.GetBytes(arr, (int)len);
                StateData = new global::System.ArraySegment<byte>(arr, 0, (int)len);
            }
            else
            {
                StateData = default;
            }
        }
    }
}

