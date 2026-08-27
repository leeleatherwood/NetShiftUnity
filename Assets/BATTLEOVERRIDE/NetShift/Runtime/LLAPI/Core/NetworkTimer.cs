// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System.Runtime.InteropServices;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    [StructLayout(LayoutKind.Sequential)]
    public struct NetworkTimer
    {
        public uint EndTick;

        public bool IsActive(uint currentTick)
        {
            return currentTick < EndTick;
        }

        public bool IsExpired(uint currentTick)
        {
            return currentTick >= EndTick;
        }

        public float TimeRemaining(uint currentTick, float tickDeltaTime)
        {
            return IsActive(currentTick) ? (EndTick - currentTick) * tickDeltaTime : 0f;
        }
    }
}
