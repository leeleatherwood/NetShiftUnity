// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Security.Edge
{
    public sealed class EdgeFilterConfig
    {
        public bool Enabled { get; set; } = true;
        public int MaxPacketsPerSecond { get; set; } = 1000;
        public int PacketBurstAllowance { get; set; } = 200;
        public int MaxBytesPerSecond { get; set; } = 1024 * 1024; // 1 MB/s
        public int BandwidthBurstAllowance { get; set; } = 1024 * 256; // 256 KB burst allowance
        public int MinPacketSize { get; set; } = 4;
        public int MaxPacketSize { get; set; } = 65_539;
        public int MaxNewConnectionsPerSecondPerIP { get; set; } = 3;
        public int MaxConnectionsPerIP { get; set; } = 4;
        public int MaxNewConnectionsPerSecondGlobal { get; set; } = 20;
        public int StrikesBeforeKick { get; set; } = 50;
        public float StrikeWindowSeconds { get; set; } = 10f;
        public bool LogDroppedPackets { get; set; } = false;

        public EdgeFilterConfig Clone()
        {
            return (EdgeFilterConfig)MemberwiseClone();
        }
    }
}
