// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Transport
{

    [Flags]
    public enum SendMode
    {

        Unreliable = 0,

        Reliable = 1 << 0,

        Immediate = 1 << 1,

        Encrypted = 1 << 2,
    }
}

