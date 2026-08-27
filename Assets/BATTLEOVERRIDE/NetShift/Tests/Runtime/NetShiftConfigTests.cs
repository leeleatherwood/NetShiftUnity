using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class NetShiftConfigTests
    {
        [Test]
        public void NetShiftConfig_Clone_IsDeepCopy()
        {
            var original = new NetShiftConfig();
            original.PingIntervalTicks = 123;
            original.HandshakeTimeoutTicks = 555;

            var clone = original.Clone();

            // Verify values are identical initially
            Assert.AreEqual(original.PingIntervalTicks, clone.PingIntervalTicks);
            Assert.AreEqual(original.HandshakeTimeoutTicks, clone.HandshakeTimeoutTicks);

            // Mutate clone and assert original remains unchanged
            clone.PingIntervalTicks = 456;
            clone.HandshakeTimeoutTicks = 999;

            Assert.AreEqual(123, original.PingIntervalTicks);
            Assert.AreEqual(555, original.HandshakeTimeoutTicks);
        }
    }
}
