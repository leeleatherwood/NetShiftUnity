using NUnit.Framework;
using UnityEngine;
using System.Threading.Tasks;
using BATTLEOVERRIDE;

namespace BATTLEOVERRIDE.Tests
{
    public class LogShiftFuzzTests
    {
        [Test]
        public void LogShift_WithstandsMultiThreadedSpam()
        {
            var managerGo = new GameObject("LogShiftManagerFuzz");
            var manager = managerGo.AddComponent<LogShiftManager>();
            manager.maxQueueSize = 50000; // Large queue so we don't artificially drop logs during the fuzz

            int threadCount = 8;
            int logsPerThread = 5000;
            Task[] tasks = new Task[threadCount];

            Assert.DoesNotThrow(() =>
            {
                for (int i = 0; i < threadCount; i++)
                {
                    tasks[i] = Task.Run(() =>
                    {
                        for (int j = 0; j < logsPerThread; j++)
                        {
                            // By sending identical strings, LogShift's deduplication 
                            // will collapse them during the concurrent FlushQueue calls, 
                            // preventing the Unity Test Runner from freezing/OOMing due to 40,000 unique log lines.
                            LogShift.Log("Identical Fuzz Spam");
                        }
                    });
                }

                // The main thread simulates aggressive cold-path processing (LateUpdate)
                // while the background threads are simultaneously hammering the enqueue method.
                while (!Task.WaitAll(tasks, 10))
                {
                    // Flush concurrently
                    LogShift.FlushQueue();
                }

                // Final flush to clear remaining
                LogShift.FlushQueue();
                
            }, "LogShift threw an exception under heavy concurrent load! The ConcurrentQueue or Deduplication logic failed.");

            Object.DestroyImmediate(managerGo);
        }

        [Test]
        public void LogShift_WithstandsVariedLogSpam()
        {
            var managerGo = new GameObject("LogShiftManagerVariedFuzz");
            var manager = managerGo.AddComponent<LogShiftManager>();
            manager.maxQueueSize = 50000;

            int threadCount = 4;
            int logsPerThread = 2000;
            Task[] tasks = new Task[threadCount];
            var random = new System.Random(42);

            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;

            Assert.DoesNotThrow(() =>
            {
                for (int i = 0; i < threadCount; i++)
                {
                    tasks[i] = Task.Run(() =>
                    {
                        var localRandom = new System.Random(System.Environment.TickCount + i);
                        for (int j = 0; j < logsPerThread; j++)
                        {
                            int action = localRandom.Next(0, 3);
                            if (action == 0) LogShift.Log("Varied Log");
                            else if (action == 1) LogShift.LogWarning("Varied Warning");
                            else LogShift.LogFormat("Varied Format {0}", j);
                        }
                    });
                }

                while (!Task.WaitAll(tasks, 10))
                {
                    LogShift.FlushQueue();
                }

                LogShift.FlushQueue();
            }, "LogShift threw an exception when fuzzing with mixed log types!");

            Object.DestroyImmediate(managerGo);
        }
    }
}
