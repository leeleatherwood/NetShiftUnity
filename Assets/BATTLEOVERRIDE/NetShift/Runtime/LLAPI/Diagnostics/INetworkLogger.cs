// [NetShift LLAPI]
using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System.Diagnostics;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics
{

    public interface INetworkLogger
    {
        void Info(string message);
        void Warning(string message);
        void Error(string message);
        void Verbose(string message);
    }

    public sealed class UnityNetworkLogger : INetworkLogger
    {
        private const string PREFIX = "[NetShift]";

        public void Info(string message) => LogShift.Log($"{PREFIX} {message}");
        public void Warning(string message) => LogShift.LogWarning($"{PREFIX} {message}");
        public void Error(string message) => LogShift.LogError($"{PREFIX} {message}");
        public void Verbose(string message)
        {
#if NetShift_VERBOSE
            LogShift.Log($"{PREFIX} [VERBOSE] {message}");
#endif
        }
    }
}

