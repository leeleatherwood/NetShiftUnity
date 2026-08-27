using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;

namespace BATTLEOVERRIDE.NetShiftDemo
{
    public struct DemoPlayerInput : IInputData
    {
        public uint Tick { get; set; }
        public Vector3 MoveDirection { get; set; }
        public float LookYaw { get; set; }
        public float InputMagnitude { get; set; }
        [field: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        public bool Jump { get; set; }
        [field: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        public bool Sprint { get; set; }
        [field: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        public bool IsExtrapolated { get; set; }
    }

    public partial struct PlayerState : INetShiftTransformState
    {
        public uint Tick { get; set; }
        public Vector3 Position { get; set; }
        public Quaternion Rotation { get; set; }
        public Vector3 Velocity { get; set; }
        public float TargetRotation { get; set; }
        public float VerticalVelocity { get; set; }
        public float Speed { get; set; }
        public float AnimationBlend { get; set; }
        public float MotionSpeed { get; set; }

        public float RotationVelocity { get; set; }
        public float FallTimeoutDelta { get; set; }
        public float JumpTimeoutDelta { get; set; }

        [field: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        public bool IsGrounded { get; set; }

        [field: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        public bool IsJumping { get; set; }

        [field: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        public bool IsFreeFalling { get; set; }
        
        [NetShiftVar(OnChange = nameof(StarterAssets.Character.OnSprintStateChanged))]
        [field: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        public bool Sprint { get; set; }
    }
}
