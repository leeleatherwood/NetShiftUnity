// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics
{

    public sealed class NetworkStats
    {

        public uint CurrentTick { get; internal set; }

        public float ServerTime { get; internal set; }

        public int ConnectionCount { get; internal set; }

        public long BytesSentThisTick { get; internal set; }

        public long BytesReceivedThisTick { get; internal set; }

        public long TotalBytesSent { get; internal set; }

        public long TotalBytesReceived { get; internal set; }

        public int MessagesSentThisTick { get; internal set; }

        public int MessagesReceivedThisTick { get; internal set; }

        public long BytesSentPerSecond { get; internal set; }

        public long BytesReceivedPerSecond { get; internal set; }

        public int MessagesSentPerSecond { get; internal set; }

        public int MessagesReceivedPerSecond { get; internal set; }

        private float _lastStatsTime;
        private long _bytesSentAccumulator;
        private long _bytesReceivedAccumulator;
        private int _messagesSentAccumulator;
        private int _messagesReceivedAccumulator;

        public int NetShiftEntityCount { get; internal set; }

        public int HitboxTimelineCount { get; internal set; }

        public float AverageRTT { get; internal set; }

        public float AveragePacketLoss { get; internal set; }

        public int SnapshotsSentThisTick { get; internal set; }

        public int InputsProcessedThisTick { get; internal set; }

        public int ReconciliationsThisTick { get; internal set; }

        public int RewindsThisTick { get; internal set; }

        internal void UpdatePerSecondStats(float currentTime)
        {
            _bytesSentAccumulator += BytesSentThisTick;
            _bytesReceivedAccumulator += BytesReceivedThisTick;
            _messagesSentAccumulator += MessagesSentThisTick;
            _messagesReceivedAccumulator += MessagesReceivedThisTick;

            if (currentTime - _lastStatsTime >= 1f)
            {
                BytesSentPerSecond = _bytesSentAccumulator;
                BytesReceivedPerSecond = _bytesReceivedAccumulator;
                MessagesSentPerSecond = _messagesSentAccumulator;
                MessagesReceivedPerSecond = _messagesReceivedAccumulator;

                _bytesSentAccumulator = 0;
                _bytesReceivedAccumulator = 0;
                _messagesSentAccumulator = 0;
                _messagesReceivedAccumulator = 0;
                _lastStatsTime = currentTime;
            }
        }

        internal void ResetTickCounters()
        {
            BytesSentThisTick = 0;
            BytesReceivedThisTick = 0;
            MessagesSentThisTick = 0;
            MessagesReceivedThisTick = 0;
            SnapshotsSentThisTick = 0;
            InputsProcessedThisTick = 0;
            ReconciliationsThisTick = 0;
            RewindsThisTick = 0;
        }
    }
}

