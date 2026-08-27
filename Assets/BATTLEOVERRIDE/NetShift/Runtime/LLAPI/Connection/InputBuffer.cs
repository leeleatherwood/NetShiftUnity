// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Connection
{

    public sealed class InputBuffer
    {
        private readonly byte[][] buffer;
        private readonly int[] payloadLengths;
        private readonly uint[] tickTags;
        private readonly float[] subTickOffsets;
        private readonly float[] renderTicks;
        private readonly int capacity;

        public InputBuffer(int capacity)
        {
            this.capacity = capacity;
            buffer = new byte[capacity][];
            payloadLengths = new int[capacity];
            tickTags = new uint[capacity];
            subTickOffsets = new float[capacity];
            renderTicks = new float[capacity];

            for (int i = 0; i < capacity; i++)
            {
                buffer[i] = new byte[256];
            }
        }

        public void Store(uint tick, ArraySegment<byte> payload, float subTickOffset = 0f, float RenderTick = 0f)
        {
            int index = (int)(tick % capacity);
            tickTags[index] = tick;
            payloadLengths[index] = payload.Count;
            subTickOffsets[index] = subTickOffset;
            renderTicks[index] = RenderTick;

            if (buffer[index] == null || buffer[index].Length < payload.Count)
            {
                buffer[index] = new byte[payload.Count];
            }

            if (payload.Count > 0 && payload.Array != null)
            {
                Buffer.BlockCopy(payload.Array, payload.Offset, buffer[index], 0, payload.Count);
            }
        }

        public ArraySegment<byte> Get(uint tick, out float subTickOffset, out float RenderTick)
        {
            int index = (int)(tick % capacity);
            if (tickTags[index] == tick)
            {
                subTickOffset = subTickOffsets[index];
                RenderTick = renderTicks[index];
                return new ArraySegment<byte>(buffer[index], 0, payloadLengths[index]);
            }
            
            subTickOffset = 0f;
            RenderTick = 0f;
            return default;
        }

        /// <summary>
        /// Empties the ring.
        ///
        /// Both arrays, not just the tags. Zeroing <see cref="tickTags"/> alone leaves slot 0
        /// tagged with tick 0 - which is a legitimate tick - while still holding the previous
        /// occupant's payload length, so the very next <c>Get(0)</c> matches by tag and hands back
        /// a stale, non-zero-length segment. Tick 0 reads as occupied on a ring that was just
        /// cleared, and the caller executes bytes from the session before.
        /// </summary>
        public void Clear()
        {
            Array.Clear(tickTags, 0, capacity);
            Array.Clear(payloadLengths, 0, capacity);
        }
    }
}

