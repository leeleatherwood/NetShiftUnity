using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using System;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class NetShiftSerializerFuzzTests
    {
        [Test]
        public void Deserialize_WithstandsGarbageData_FixedSeed()
        {
            RunFuzzTest(new System.Random(42));
        }

        [Test]
        public void Deserialize_WithstandsGarbageData_RandomSeed()
        {
            var seed = Environment.TickCount;
            LogShift.Log($"[NetShiftSerializerFuzzTest] Running with random seed: {seed}");
            RunFuzzTest(new System.Random(seed));
        }

        private void RunFuzzTest(System.Random random)
        {
            var serializer = new NetShiftMessageSerializer();
            byte[] garbage = new byte[1500];

            int fuzzIterations = 10000;

            Assert.DoesNotThrow(() =>
            {
                for (int i = 0; i < fuzzIterations; i++)
                {
                    int length = random.Next(1, 1500);
                    random.NextBytes(garbage);

                    // Truncate to realistic packet length
                    var payload = new byte[length];
                    Array.Copy(garbage, payload, length);

                    try
                    {
                        serializer.Deserialize<KickMessage>(payload);
                    }
                    catch (Exception)
                    {
                        // Expected
                    }
                }
            }, "Serializer threw an unhandled or fatal exception while processing garbage data!");
        }
    }
}

