// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{

    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class NetShiftVarAttribute : Attribute
    {
        public string OnChange { get; set; }
        public bool Interpolated { get; set; } = false;
        public bool ServerOnly { get; set; } = false;
        public bool ControllerOnly { get; set; } = false;
    }

    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class NetShiftPositionAttribute : Attribute
    {
        public float MinX { get; set; } = float.MinValue;
        public float MaxX { get; set; } = float.MaxValue;
        public float MinY { get; set; } = float.MinValue;
        public float MaxY { get; set; } = float.MaxValue;
        public float MinZ { get; set; } = float.MinValue;
        public float MaxZ { get; set; } = float.MaxValue;
        public float Precision { get; set; } = 0.01f;

        public NetShiftPositionAttribute() {}

        public NetShiftPositionAttribute(float min, float max, float precision)
        {
            MinX = MinY = MinZ = min;
            MaxX = MaxY = MaxZ = max;
            Precision = precision;
        }
    }

    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class NetShiftRotationAttribute : Attribute
    {
        public NetShiftRotationAttribute() {}
    }

    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class NetShiftPosition2DAttribute : Attribute
    {
        public float MinX { get; set; } = float.MinValue;
        public float MaxX { get; set; } = float.MaxValue;
        public float MinY { get; set; } = float.MinValue;
        public float MaxY { get; set; } = float.MaxValue;
        public float Precision { get; set; } = 0.01f;

        public NetShiftPosition2DAttribute() {}

        public NetShiftPosition2DAttribute(float min, float max, float precision)
        {
            MinX = MinY = min;
            MaxX = MaxY = max;
            Precision = precision;
        }
    }

    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class NetShiftDirectionAttribute : Attribute
    {
        public NetShiftDirectionAttribute() {}
    }

    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class NetShiftRangeAttribute : Attribute
    {
        public int Min { get; }
        public int Max { get; }

        public NetShiftRangeAttribute(int min, int max)
        {
            Min = min;
            Max = max;
        }
    }

    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class NetShiftFixedBufferAttribute : Attribute
    {
        public string LengthFieldName { get; }

        public NetShiftFixedBufferAttribute(string lengthFieldName)
        {
            LengthFieldName = lengthFieldName;
        }
    }

    [AttributeUsage(AttributeTargets.Field)]
    public class NetShiftTickAttribute : Attribute {}

    /// <summary>
    /// How a field is blended when a remote entity is rendered between two received snapshots.
    /// </summary>
    public enum NetShiftInterpolationMode
    {
        /// <summary>Pick the mode from the field's type: linear for scalars and vectors, spherical for quaternions.</summary>
        Auto = 0,
        /// <summary>Linear blend. Valid on float/double and the float vector types.</summary>
        Linear = 1,
        /// <summary>Shortest-arc spherical blend. Valid on quaternion types.</summary>
        Spherical = 2,
    }

    /// <summary>
    /// Opt a field into remote interpolation. A struct with no field carrying this attribute gets no
    /// generated interpolator at all, and its remote state is applied straight from the newest
    /// snapshot — the behaviour of every state struct that predates this, so adding interpolation to
    /// the library changes nothing until a field asks for it.
    ///
    /// Opt-in rather than opt-out because blending is only correct for quantities that are
    /// continuous in time. Lerping a health total, an ammo count, an enum or a bool produces values
    /// the server never authored: half-open doors, 87.5 rounds, an animation enum midway between two
    /// states. The compiler cannot tell which of a game's floats are positions and which are
    /// cooldown timers, so the safe default is to blend nothing and let the author say.
    ///
    /// Within a struct that DOES opt some field in, every other field steps: it holds the older
    /// snapshot's value for the whole interval and takes the newer one only at the far end. That is
    /// what the value actually was — the server held it from tick A until tick B — where taking the
    /// newer value at the start of the interval renders it early, out of step with the position
    /// being blended alongside it.
    ///
    /// Only meaningful on entities the local client does not control; predicted local state is
    /// reconciled, not interpolated.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class NetShiftInterpolateAttribute : Attribute
    {
        public NetShiftInterpolationMode Mode { get; }

        public NetShiftInterpolateAttribute(NetShiftInterpolationMode mode = NetShiftInterpolationMode.Auto)
        {
            Mode = mode;
        }
    }
}
