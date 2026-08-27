// [NetShift LLAPI]
using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

using System;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Burst;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    [BurstCompile]
    public static class NetShiftCompressionUtils
    {
        private struct WorldMinXKey {}
        private struct WorldMaxXKey {}
        private struct WorldMinYKey {}
        private struct WorldMaxYKey {}
        private struct WorldMinZKey {}
        private struct WorldMaxZKey {}

        public static readonly Unity.Burst.SharedStatic<float> WorldMinX = Unity.Burst.SharedStatic<float>.GetOrCreate<WorldMinXKey>();
        public static readonly Unity.Burst.SharedStatic<float> WorldMaxX = Unity.Burst.SharedStatic<float>.GetOrCreate<WorldMaxXKey>();
        public static readonly Unity.Burst.SharedStatic<float> WorldMinY = Unity.Burst.SharedStatic<float>.GetOrCreate<WorldMinYKey>();
        public static readonly Unity.Burst.SharedStatic<float> WorldMaxY = Unity.Burst.SharedStatic<float>.GetOrCreate<WorldMaxYKey>();
        public static readonly Unity.Burst.SharedStatic<float> WorldMinZ = Unity.Burst.SharedStatic<float>.GetOrCreate<WorldMinZKey>();
        public static readonly Unity.Burst.SharedStatic<float> WorldMaxZ = Unity.Burst.SharedStatic<float>.GetOrCreate<WorldMaxZKey>();


        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetBounds()
        {
            WorldMinX.Data = -10000f;
            WorldMaxX.Data = 10000f;
            WorldMinY.Data = -1000f;
            WorldMaxY.Data = 1000f;
            WorldMinZ.Data = -10000f;
            WorldMaxZ.Data = 10000f;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void OutOfBoundsLoggerDelegate(float value, float min, float max);

        [AOT.MonoPInvokeCallback(typeof(OutOfBoundsLoggerDelegate))]
        private static void LogOutOfBoundsManaged(float value, float min, float max)
        {
#if NetShift_VERBOSE
            LogShift.LogWarning($"[NetShift] Value {value} is out of quantization bounds [{min}, {max}]! Clamping to bounds. Please adjust Min/Max attributes.");
#endif
        }

        private struct QuantizationWarningTag {}

        private static readonly SharedStatic<IntPtr> s_LogCallback = SharedStatic<IntPtr>.GetOrCreate<QuantizationWarningTag, IntPtr>();
        private static readonly SharedStatic<int> s_WarningCount = SharedStatic<int>.GetOrCreate<QuantizationWarningTag, int>();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        public static void InitializeLogging()
        {
            s_WarningCount.Data = 0;
            s_LogCallback.Data = Marshal.GetFunctionPointerForDelegate((OutOfBoundsLoggerDelegate)LogOutOfBoundsManaged);
        }

        /// <summary>
        /// Warns, at most ten times, that a value fell outside its declared quantization range and
        /// will be clamped. Silent clamping is the failure mode a designer cannot see: the value
        /// arrives in range and plausible, just wrong.
        ///
        /// Called through a function pointer rather than directly so the check survives Burst
        /// compilation of the calling codec. Lives here because the SharedStatics and the callback
        /// registration do; it is the last thing in this file that is not world-bounds config.
        /// </summary>
        [BurstCompile]
        public static void WarnIfOutOfQuantizationBounds(float value, float min, float max)
        {
#if UNITY_EDITOR
            if (value < min || value > max)
            {
                if (s_WarningCount.Data < 10)
                {
                    s_WarningCount.Data++;
                    IntPtr ptr = s_LogCallback.Data;
                    if (ptr != IntPtr.Zero)
                    {
                        unsafe
                        {
                            var call = (delegate* unmanaged[Cdecl]<float, float, float, void>)ptr;
                            call(value, min, max);
                        }
                    }
                }
            }
#endif
        }

        /// <summary>
        /// Reports a FixedString whose claimed length exceeded the capacity it is being decoded
        /// into. [BurstDiscard] so it compiles out of Burst jobs entirely rather than costing a
        /// branch on the decode path.
        /// </summary>
        [BurstDiscard]
        public static void LogFixedStringTruncation(int originalLen, int clampLimit)
        {
#if NetShift_VERBOSE
            LogShift.LogWarning($"[NetShift] FixedString truncated from original length {originalLen} to {clampLimit} capacity limit. Potential malformed UTF-8 character sequence.");
#endif
        }

    }
}
