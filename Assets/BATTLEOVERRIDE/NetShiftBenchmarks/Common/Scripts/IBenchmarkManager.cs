using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
﻿namespace NetShiftBenchmarks.Common
{
    public interface IBenchmarkManager
    {
        string BenchmarkTitle { get; }
        string BenchmarkDescription { get; }
        bool IsReady { get; }
    }
}
