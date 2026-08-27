using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class TickManagerTests
    {
        [Test]
        public void TickManager_AdvancesTickCorrectly()
        {
            var config = new NetShiftConfig();
            var tickManager = new TickManager(config, 0);

            Assert.AreEqual(0u, tickManager.CurrentTick);
            tickManager.Advance();
            Assert.AreEqual(1u, tickManager.CurrentTick);
        }

        [Test]
        public void TickManager_SetsTickCorrectly()
        {
            var config = new NetShiftConfig();
            var tickManager = new TickManager(config, 0);

            tickManager.SetTick(50);
            Assert.AreEqual(50u, tickManager.CurrentTick);
        }

        [Test]
        public void TickManager_IsNewer_HandlesWraparound()
        {
            Assert.IsTrue(TickManager.IsNewer(10, 5));
            Assert.IsFalse(TickManager.IsNewer(5, 10));

            // Wrap around test if using ulong or specialized wrapping
            // Assuming 32-bit uint wrapping
            uint max = uint.MaxValue;
            uint one = 1;

            Assert.IsTrue(TickManager.IsNewer(one, max));
            Assert.IsFalse(TickManager.IsNewer(max, one));
        }

        [Test]
        public void TickManager_ServerTime_IsCorrect()
        {
            var config = new NetShiftConfig();
            var tickManager = new TickManager(config, 10);

            // Time = Tick * DeltaTime
            float expectedTime = 10 * UnityEngine.Time.fixedDeltaTime;
            Assert.AreEqual(expectedTime, tickManager.ServerTime);
        }
    }
}

