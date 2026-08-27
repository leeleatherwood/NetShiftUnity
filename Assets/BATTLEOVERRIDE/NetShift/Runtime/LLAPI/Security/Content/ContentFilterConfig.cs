// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Security.Content
{
    public sealed class ContentFilterConfig
    {
        public bool Enabled { get; set; } = true;
        public bool RejectUnknownMessageTypes { get; set; } = true;
        public int MaxPayloadSizeForInput { get; set; } = 2048;
        public int MaxPayloadSizeForAuth { get; set; } = 2_048;
        public int MaxPayloadSizeForGeneral { get; set; } = 16_384;
        public int MaxInputsPerTickPerConnection { get; set; } = 30;
        // The native ContentFilter's per-second Input counter is a hard cliff with no
        // burst allowance (unlike EdgeFilter's Packet/BandwidthBurstAllowance fields,
        // which - just like this rate limit - aren't actually forwarded to the native
        // side either). Unity legitimately runs FixedUpdate multiple times in one frame
        // to catch up after any hitch (scene load, shader compilation, a GC pause) -
        // each catch-up tick sends its own Input message, so a single stall can burst
        // well past a tight per-second cap and get an innocent client kicked. 120 (2x a
        // typical 60Hz tick rate) had no headroom for this at all; 300 tolerates a real
        // catch-up burst while still catching sustained flooding.
        public int MaxInputsPerSecondPerConnection { get; set; } = 300;
        public int MaxAuthRequestsPerConnection { get; set; } = 2;
        // Raised alongside MaxInputsPerSecondPerConnection above, for the same reason -
        // more tolerance for a one-off burst before the connection actually gets kicked.
        public int StrikesBeforeKick { get; set; } = 20;
        public float StrikeWindowSeconds { get; set; } = 30f;
        public float StrikeDecaySeconds { get; set; } = 60f;
        public bool AutoBanOnKick { get; set; } = false;
        public float AutoBanDurationSeconds { get; set; } = 300f;

        public ContentFilterConfig Clone()
        {
            return (ContentFilterConfig)MemberwiseClone();
        }
    }
}
