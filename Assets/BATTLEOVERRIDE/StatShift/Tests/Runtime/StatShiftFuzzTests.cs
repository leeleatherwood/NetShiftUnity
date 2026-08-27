using NUnit.Framework;
using System.Threading;
using System.Threading.Tasks;
using BATTLEOVERRIDE;

namespace BATTLEOVERRIDE.StatShiftTests
{
    [TestFixture]
    public class StatShiftFuzzTests
    {
        [SetUp]
        public void Setup()
        {
            StatShift.SetMaxQueueSize(1000000);
            
            // Clear queue from previous tests
            StatShift.Tick(); 
        }

        [Test]
        public void StatShift_WithstandsConcurrentFuzzing_NoDeadlocksOrCrashes()
        {
            int numThreads = 8;
            int iterationsPerThread = 10000;
            
            Task[] tasks = new Task[numThreads];
            
            bool isFuzzing = true;

            // Start background drainer to simulate Update() loop
            Task drainer = Task.Run(() =>
            {
                while (isFuzzing)
                {
                    StatShift.Tick();
                    Thread.Sleep(1);
                }
                // Final drain
                StatShift.Tick();
            });

            for (int i = 0; i < numThreads; i++)
            {
                int threadId = i;
                tasks[i] = Task.Run(() =>
                {
                    for (int j = 0; j < iterationsPerThread; j++)
                    {
                        StatShift.RecordCounter($"fuzz_counter_{threadId}", 1);
                        StatShift.SetGauge($"fuzz_gauge_{threadId}", j);
                        
                        using (StatShift.Measure($"fuzz_timing_{threadId}"))
                        {
                            // Tiny artificial work
                            int x = j * threadId;
                        }
                    }
                });
            }

            Task.WaitAll(tasks);
            isFuzzing = false;
            drainer.Wait();

            for (int i = 0; i < numThreads; i++)
            {
                // Counter should precisely equal iterationsPerThread
                // since we cleared state and nothing else touches it
                double counterVal = StatShift.GetCounter($"fuzz_counter_{i}");
                Assert.AreEqual(iterationsPerThread, counterVal, $"Counter {i} lost events.");

                double gaugeVal = StatShift.GetGauge($"fuzz_gauge_{i}");
                Assert.AreEqual(iterationsPerThread - 1, gaugeVal, $"Gauge {i} is incorrect.");
                
                double timingAvg = StatShift.GetTimingAverage($"fuzz_timing_{i}");
                Assert.That(timingAvg, NUnit.Framework.Is.GreaterThanOrEqualTo(0.0), $"Timing {i} is incorrect.");
            }
        }
    }
}
