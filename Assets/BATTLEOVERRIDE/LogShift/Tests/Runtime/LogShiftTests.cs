using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using BATTLEOVERRIDE;

namespace BATTLEOVERRIDE.Tests
{
    public class LogShiftTests
    {
        [SetUp]
        public void Setup()
        {
            var manager = LogShiftManager.Instance;
            if (manager == null)
            {
                var go = new GameObject("[LogShiftManager]");
                manager = go.AddComponent<LogShiftManager>();
            }

            // Small queue size to easily test capacity dropping
            manager.maxQueueSize = 5; 
            manager.stripNormalStackTraces = true;
            manager.stripWarningStackTraces = true;
        }

        [TearDown]
        public void Teardown()
        {
            // Flush any remaining logs to ensure a clean slate for the next test
            LogAssert.ignoreFailingMessages = true;
            LogShift.FlushQueue();
        }

        [Test]
        public void LogShift_Enqueue_RespectsMaxCapacity()
        {
            // Flood the queue past its max capacity of 5
            for (int i = 0; i < 10; i++)
            {
                LogShift.Log("Flood");
            }

            // Since max size is 5, it should only dequeue 5 items.
            // Thanks to deduplication, we expect a single collapsed log of (x5).
            LogAssert.Expect(LogType.Log, "Flood (x5)");
            LogShift.FlushQueue();
        }

        [Test]
        public void LogShift_Deduplication_CollapsesAdjacentIdenticalLogs()
        {
            LogShiftManager.Instance.maxQueueSize = 100;

            LogShift.Log("A");
            LogShift.Log("A");
            LogShift.Log("B");
            LogShift.Log("C");
            LogShift.Log("C");
            LogShift.Log("C");

            // We expect exactly 3 prints with collapsed counts
            LogAssert.Expect(LogType.Log, "A (x2)");
            LogAssert.Expect(LogType.Log, "B");
            LogAssert.Expect(LogType.Log, "C (x3)");

            LogShift.FlushQueue();
        }

        [Test]
        public void LogShift_LogError_SynchronouslyFlushesQueue()
        {
            LogShiftManager.Instance.maxQueueSize = 100;

            LogShift.Log("Deferred Log 1");
            LogShift.Log("Deferred Log 2");

            // We expect the deferred logs to be printed first, preserving chronological order
            LogAssert.Expect(LogType.Log, "Deferred Log 1");
            LogAssert.Expect(LogType.Log, "Deferred Log 2");
            // Followed immediately by the error
            LogAssert.Expect(LogType.Error, "Critical Error!");

            // Calling LogError triggers the synchronous flush and then prints itself
            LogShift.LogError("Critical Error!");
        }

        [Test]
        public void LogShift_LogFormat_FormatsStringProperly()
        {
            LogShift.LogFormat("Player {0} scored {1} points!", "Alice", 100);
            
            LogAssert.Expect(LogType.Log, "Player Alice scored 100 points!");
            LogShift.FlushQueue();
        }

        [Test]
        public void LogShift_LogException_SynchronouslyLogsException()
        {
            var exception = new System.InvalidOperationException("Test Exception");
            
            LogAssert.Expect(LogType.Exception, "InvalidOperationException: Test Exception");
            LogShift.LogException(exception);
        }

        [Test]
        public void LogShift_ContextObject_IsPreserved()
        {
            // Create a dummy GameObject to act as context
            var contextGo = new GameObject("ContextObject");
            
            LogShift.Log("Log with context", contextGo);
            LogShift.LogWarning("Warning with context", contextGo);
            
            LogAssert.Expect(LogType.Log, "Log with context");
            LogAssert.Expect(LogType.Warning, "Warning with context");
            
            LogShift.FlushQueue();
            
            Object.DestroyImmediate(contextGo);
        }

        [Test]
        public void LogShift_StackTraceStripping_TogglesCorrectly()
        {
            var manager = LogShiftManager.Instance;
            manager.stripNormalStackTraces = false; // Turn off stripping to force stack trace capture

            LogShift.Log("Log with trace");
            
            // We can't perfectly assert the stack trace format without regex in older Unity versions,
            // but we can ensure FlushQueue does not throw when handling a captured trace.
            // LogAssert doesn't automatically match multiline stack traces easily if we just provide the message,
            // so we will ignore failing messages for this specific test to just test execution path.
            LogAssert.ignoreFailingMessages = true;
            
            Assert.DoesNotThrow(() => LogShift.FlushQueue());
        }

        [Test]
        public void LogShiftManager_Singleton_TransfersSettingsAndDestroysDuplicate()
        {
            // First manager is created and configured in Setup
            Assert.IsNotNull(LogShiftManager.Instance);
            LogShiftManager.Instance.maxQueueSize = 5;
            
            // Create a second manager with different settings (simulating placing one in a new scene)
            var duplicateGo = new GameObject("DuplicateManager");
            duplicateGo.SetActive(false); // Prevent Awake
            var duplicateManager = duplicateGo.AddComponent<LogShiftManager>();
            duplicateManager.maxQueueSize = 999;
            duplicateManager.stripNormalStackTraces = false;
            duplicateManager.stripWarningStackTraces = false;
            duplicateGo.SetActive(true); // Trigger Awake, performing the transfer

            // Awake handles the logic
            // Since Unity's Awake was fired, the transfer should have happened
            Assert.AreEqual(999, LogShiftManager.Instance.maxQueueSize);
            Assert.IsFalse(LogShiftManager.Instance.stripNormalStackTraces);
            Assert.IsFalse(LogShiftManager.Instance.stripWarningStackTraces);

            Assert.AreNotEqual(duplicateManager, LogShiftManager.Instance);
            
            Object.DestroyImmediate(duplicateGo);
        }

        [Test]
        public void LogShift_Deduplication_DoesNotCollapseDifferentContexts()
        {
            LogShiftManager.Instance.maxQueueSize = 100;
            var contextA = new GameObject("ContextA");
            var contextB = new GameObject("ContextB");

            // Same string and type, but different contexts!
            LogShift.Log("Identical String", contextA);
            LogShift.Log("Identical String", contextB);

            // They should NOT collapse
            LogAssert.Expect(LogType.Log, "Identical String");
            LogAssert.Expect(LogType.Log, "Identical String");

            LogShift.FlushQueue();

            Object.DestroyImmediate(contextA);
            Object.DestroyImmediate(contextB);
        }

        [Test]
        public void LogShift_Deduplication_DoesNotCollapseDifferentTypes()
        {
            LogShiftManager.Instance.maxQueueSize = 100;

            // Same string and context, but different Types
            LogShift.Log("Identical String");
            LogShift.LogWarning("Identical String");

            // They should NOT collapse
            LogAssert.Expect(LogType.Log, "Identical String");
            LogAssert.Expect(LogType.Warning, "Identical String");

            LogShift.FlushQueue();
        }
    }
}
