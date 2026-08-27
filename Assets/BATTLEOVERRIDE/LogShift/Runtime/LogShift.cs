using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using UnityEngine;
using Debug = UnityEngine.Debug;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("BATTLEOVERRIDE.LogShift.Tests")]

namespace BATTLEOVERRIDE
{
    public static class LogShift
    {
        private struct LogMessage
        {
            public LogType Type;
            public string Message;
            public UnityEngine.Object Context;
            public string StackTrace;
        }

        private static readonly ConcurrentQueue<LogMessage> _logQueue = new ConcurrentQueue<LogMessage>();

        private static void TryEnqueue(LogType type, string message, UnityEngine.Object context = null, string stackTrace = null)
        {
            var manager = LogShiftManager.Instance;
            if (manager == null)
            {
                switch (type)
                {
                    case LogType.Log:
                        UnityEngine.Debug.Log(message, context);
                        break;
                    case LogType.Warning:
                        UnityEngine.Debug.LogWarning(message, context);
                        break;
                    case LogType.Error:
                    case LogType.Assert:
                    case LogType.Exception:
                        UnityEngine.Debug.LogError(message, context);
                        break;
                }
                return;
            }

            int maxQueue = manager.maxQueueSize;
            
            if (_logQueue.Count >= maxQueue) return;

            _logQueue.Enqueue(new LogMessage 
            { 
                Type = type, 
                Message = message, 
                Context = context,
                StackTrace = stackTrace
            });
        }

        private static string GetHotPathStackTrace(LogType type)
        {
            var manager = LogShiftManager.Instance;
            bool strip = type == LogType.Log ? (manager == null || manager.stripNormalStackTraces) :
                         type == LogType.Warning ? (manager == null || manager.stripWarningStackTraces) : false;

            if (!strip)
            {
                // Capture stack trace, skipping the GetHotPathStackTrace and Log method frames
                return new StackTrace(2, true).ToString();
            }
            return null;
        }

        public static void Log(string message)
        {
            TryEnqueue(LogType.Log, message, null, GetHotPathStackTrace(LogType.Log));
        }

        public static void Log(string message, UnityEngine.Object context)
        {
            TryEnqueue(LogType.Log, message, context, GetHotPathStackTrace(LogType.Log));
        }

        public static void LogWarning(string message)
        {
            TryEnqueue(LogType.Warning, message, null, GetHotPathStackTrace(LogType.Warning));
        }

        public static void LogWarning(string message, UnityEngine.Object context)
        {
            TryEnqueue(LogType.Warning, message, context, GetHotPathStackTrace(LogType.Warning));
        }

        private static long _lastErrorTimeMs = 0;
        private static int _errorCountThisTimeWindow = 0;
        private const int MAX_ERRORS_PER_SECOND = 10;
        private static readonly object _errorLock = new object();

        private static void CheckErrorFlood(string message)
        {
            lock (_errorLock)
            {
                long currentMs = (System.Diagnostics.Stopwatch.GetTimestamp() * 1000) / System.Diagnostics.Stopwatch.Frequency;
                if (currentMs - _lastErrorTimeMs > 1000)
                {
                    _lastErrorTimeMs = currentMs;
                    _errorCountThisTimeWindow = 0;
                }

                _errorCountThisTimeWindow++;
                if (_errorCountThisTimeWindow > MAX_ERRORS_PER_SECOND)
                {
                    throw new Exception($"[LogShift Flood Protection] Too many errors per second (>{MAX_ERRORS_PER_SECOND}). Aborting to prevent Editor lockup. Last error: " + message);
                }
            }
        }

        public static void LogError(string message)
        {
            CheckErrorFlood(message);
            FlushQueue();
            Debug.LogError(message);
        }

        public static void LogError(string message, UnityEngine.Object context)
        {
            CheckErrorFlood(message);
            FlushQueue();
            Debug.LogError(message, context);
        }

        public static void LogFormat(string format, params object[] args)
        {
            string message = string.Format(format, args);
            TryEnqueue(LogType.Log, message, null, GetHotPathStackTrace(LogType.Log));
        }

        public static void LogException(Exception exception)
        {
            CheckErrorFlood(exception.Message);
            FlushQueue();
            Debug.LogException(exception);
        }

        internal static void FlushQueue()
        {
            if (_logQueue.IsEmpty) return;

            var manager = LogShiftManager.Instance;
            
            // Default to stripping if manager is null as this provides the expected performance benefit
            bool stripNormal = manager == null || manager.stripNormalStackTraces;
            bool stripWarning = manager == null || manager.stripWarningStackTraces;

            var originalLogType = Application.GetStackTraceLogType(LogType.Log);
            var originalWarningType = Application.GetStackTraceLogType(LogType.Warning);

            if (stripNormal) Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
            if (stripWarning) Application.SetStackTraceLogType(LogType.Warning, StackTraceLogType.None);

            try
            {
                LogMessage? currentGroup = null;
                int groupCount = 0;

                while (_logQueue.TryDequeue(out var log))
                {
                    if (currentGroup != null && 
                        log.Message == currentGroup.Value.Message && 
                        log.Type == currentGroup.Value.Type && 
                        log.Context == currentGroup.Value.Context)
                    {
                        groupCount++;
                    }
                    else
                    {
                        if (currentGroup != null)
                        {
                            PrintLog(currentGroup.Value, groupCount);
                        }
                        currentGroup = log;
                        groupCount = 1;
                    }
                }

                if (currentGroup != null)
                {
                    PrintLog(currentGroup.Value, groupCount);
                }
            }
            finally
            {
                // Always restore the application's original stack trace settings
                if (stripNormal) Application.SetStackTraceLogType(LogType.Log, originalLogType);
                if (stripWarning) Application.SetStackTraceLogType(LogType.Warning, originalWarningType);
            }
        }

        private static void PrintLog(LogMessage log, int count)
        {
            string finalMessage = log.StackTrace != null ? $"{log.Message}\n{log.StackTrace}" : log.Message;
            
            if (count > 1)
            {
                finalMessage = $"{finalMessage} (x{count})";
            }

            if (log.Context != null)
            {
                if (log.Type == LogType.Log)
                {
                    Debug.Log(finalMessage, log.Context);
                }
                else if (log.Type == LogType.Warning)
                {
                    Debug.LogWarning(finalMessage, log.Context);
                }
            }
            else
            {
                if (log.Type == LogType.Log)
                {
                    Debug.Log(finalMessage);
                }
                else if (log.Type == LogType.Warning)
                {
                    Debug.LogWarning(finalMessage);
                }
            }
        }
    }
}
