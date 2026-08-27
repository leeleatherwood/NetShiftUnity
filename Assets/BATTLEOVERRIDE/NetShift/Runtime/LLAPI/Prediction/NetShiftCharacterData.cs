// [NetShift LLAPI]
using System.Runtime.InteropServices;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    /// <summary>
    /// The buttons <see cref="NetShiftCharacterInput"/> carries, as a bitmask.
    ///
    /// A mask rather than one bool per button for two reasons. It is 2 bytes on the wire instead of
    /// one field each, and - the reason that actually shows up when you write the struct - a C# bool
    /// is 4 bytes in a marshalled struct but 1 byte to the Rust core, so every bool in a replicated
    /// type needs <c>[field: MarshalAs(UnmanagedType.U1)]</c> hung off it or the generator refuses to
    /// emit a codec (NSG001). Sixteen flags in one field costs that ceremony once, in here, instead of
    /// sixteen times in the game's own source.
    ///
    /// Sixteen is the limit. A game that needs more writes its own input struct - which is the normal
    /// path, not a failure: this type exists so the FIRST one does not have to.
    /// </summary>
    [System.Flags]
    public enum NetShiftButtons : ushort
    {
        None = 0,
        Jump = 1 << 0,
        Sprint = 1 << 1,
        Crouch = 1 << 2,
        Fire = 1 << 3,
        AltFire = 1 << 4,
        Reload = 1 << 5,
        Interact = 1 << 6,
        Ability1 = 1 << 7,
        Ability2 = 1 << 8,
        Ability3 = 1 << 9,
        Ability4 = 1 << 10,
        Custom1 = 1 << 11,
        Custom2 = 1 << 12,
        Custom3 = 1 << 13,
        Custom4 = 1 << 14,
        Custom5 = 1 << 15,
    }

    /// <summary>
    /// A ready-made input type covering what a character controller almost always sends: a movement
    /// axis, a look axis, and some buttons.
    ///
    /// NetShift requires input and state to be unmanaged POD, and that requirement is not going
    /// anywhere - it is what lets the prediction ring index by <c>tick % capacity</c>, the diff run as
    /// a memcmp, and the Rust core address a state buffer without knowing the type. What it does NOT
    /// have to mean is that the first thing a new user writes is a struct full of marshalling
    /// attributes. Use this until you need a field it does not have, then write your own; nothing
    /// here is special-cased by the framework.
    /// </summary>
    public struct NetShiftCharacterInput : IInputData
    {
        public uint Tick { get; set; }

        [field: MarshalAs(UnmanagedType.U1)]
        public bool IsExtrapolated { get; set; }

        /// <summary>Movement axis, normally in [-1,1] per component. X is strafe, Y is forward.</summary>
        public Vector2 Move;

        /// <summary>Look axis. X is yaw, Y is pitch, both in degrees.</summary>
        public Vector2 Look;

        public NetShiftButtons Buttons;

        /// <summary>True while every button in <paramref name="mask"/> is held.</summary>
        public bool Held(NetShiftButtons mask) => (Buttons & mask) == mask;

        /// <summary>True while any button in <paramref name="mask"/> is held.</summary>
        public bool HeldAny(NetShiftButtons mask) => (Buttons & mask) != 0;

        public void Set(NetShiftButtons mask, bool held)
        {
            if (held) Buttons |= mask;
            else Buttons &= ~mask;
        }
    }

    /// <summary>
    /// The matching state type: where the character is, how fast, and whether it is on the ground.
    ///
    /// Implements <see cref="INetShiftTransformState"/>, which is what lets lag compensation rewind
    /// this entity - a state struct that does not expose a position and rotation cannot be rewound,
    /// and hit validation silently skips it.
    ///
    /// Position, rotation and velocity are marked <see cref="NetShiftInterpolateAttribute"/> because
    /// all three are continuous in time and this struct is only ever used for a moving character.
    /// <c>IsGrounded</c> deliberately is not: blending a bool produces a value the server never
    /// authored. See the attribute's own documentation for why interpolation is opt-in.
    /// </summary>
    public struct NetShiftCharacterState : INetShiftTransformState
    {
        public uint Tick { get; set; }

        [NetShiftInterpolate]
        public Vector3 Position { get; set; }

        [NetShiftInterpolate]
        public Quaternion Rotation { get; set; }

        [NetShiftInterpolate]
        public Vector3 Velocity { get; set; }

        [field: MarshalAs(UnmanagedType.U1)]
        public bool IsGrounded { get; set; }
    }
}
