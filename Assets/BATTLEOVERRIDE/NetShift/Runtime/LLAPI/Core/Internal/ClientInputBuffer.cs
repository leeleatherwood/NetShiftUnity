// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

using System.Collections.Generic;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Internal
{
    internal class ClientInputBuffer
    {
        private readonly int _redundantInputCount;
        private readonly Queue<(uint tick, float RenderTick, System.ArraySegment<byte> payload)> _inputHistory = new Queue<(uint, float, System.ArraySegment<byte>)>();
        public bool SentInputThisTick { get; set; }

        public ClientInputBuffer(int redundantInputCount)
        {
            _redundantInputCount = redundantInputCount;
        }

        public bool TryCreateInputBatch(System.ArraySegment<byte> inputPayload, float subTickOffset, uint currentTick, float RenderTick, uint lastSnapshotTick, out InputBatchMessage msg)
        {
            SentInputThisTick = true;
            _inputHistory.Enqueue((currentTick, RenderTick, inputPayload));
            
            while (_inputHistory.Count > _redundantInputCount)
            {
                var discarded = _inputHistory.Dequeue();
                if (discarded.payload.Array != null)
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(discarded.payload.Array);
                }
            }

            msg = MessagePool<InputBatchMessage>.Get();
            msg.SubTickOffset = subTickOffset;
            msg.LastSnapshotTick = lastSnapshotTick;
            msg.HistoryCount = (ushort)_inputHistory.Count;
            
            int idx = 0;
            foreach (var item in _inputHistory)
            {
                msg.History[idx] = new InputHistoryItem
                {
                    Tick = item.tick,
                    RenderTick = item.RenderTick,
                    Payload = item.payload
                };
                idx++;
            }

            return true;
        }

        public void Clear()
        {
            while (_inputHistory.Count > 0)
            {
                var discarded = _inputHistory.Dequeue();
                if (discarded.payload.Array != null)
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(discarded.payload.Array);
                }
            }
        }
    }
}
