// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public class InputBatchMessage : INetSerializable
    {
        public float SubTickOffset { get; set; }
        public uint LastSnapshotTick { get; set; }
        public InputHistoryItem[] History { get; set; } = new InputHistoryItem[64];
        public ushort HistoryCount { get; set; }

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(SubTickOffset);
            writer.Put(LastSnapshotTick);
            writer.Put(HistoryCount);
            for (int i=0; i<HistoryCount; i++) {
                writer.Put(History[i].Tick);
                writer.Put(History[i].RenderTick);
                var b = History[i].Payload;
                if (b.Array == null || b.Count == 0) writer.Put(0);
                else { writer.Put(b.Count); writer.Put(b.Array, b.Offset, b.Count); }
            }
        }

        public void Deserialize(NetDataReader reader)
        {
            SubTickOffset = reader.GetFloat();
            LastSnapshotTick = reader.GetUInt();
            HistoryCount = reader.GetUShort();
            
            // Constrain HistoryCount to our static array limit to prevent IndexOutOfRange
            if (HistoryCount > 64) 
            {
                HistoryCount = 64; 
            }

            for (int i=0; i<HistoryCount; i++) {
                var item = new InputHistoryItem();
                item.Tick = reader.GetUInt();
                item.RenderTick = reader.GetFloat();
                int bLen = reader.GetInt();
                // Prevent negative lengths and bounds check against available bytes
                if (bLen < 0 || bLen > reader.AvailableBytes)
                {
                    // If payload length is corrupt, the rest of the message structure is compromised.
                    HistoryCount = (ushort)i; // Trim the count to valid items only
                    break;
                }
                else if (bLen == 0) 
                {
                    item.Payload = default;
                }
                else 
                {
                    item.Payload = new global::System.ArraySegment<byte>(reader.RawData, reader.Position, bLen);
                    reader.SkipBytes(bLen);
                }
                History[i] = item;
            }
        }
    }
}

