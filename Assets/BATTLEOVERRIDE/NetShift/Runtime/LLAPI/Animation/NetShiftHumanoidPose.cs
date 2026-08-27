// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Animation
{
    /// <summary>
    /// Represents the Level of Detail for a synchronized humanoid pose.
    /// This allows dynamic scaling of bandwidth based on distance or entity importance.
    /// </summary>
    public enum NetShiftPoseLOD : byte
    {
        None = 0,         // No animation synced
        CoreBody = 1,     // Only primary joints
        FullBody = 2,     // Primary + Fingers
        Expressive = 3    // FullBody + Facial Blendshapes
    }

    /// <summary>
    /// A Zero-GC, fixed-size blittable struct for storing networked character animation poses.
    /// Because it contains fixed buffers, it must be compiled as unsafe and unmanaged.
    /// </summary>
    public unsafe struct NetShiftHumanoidPose
    {
        public NetShiftPoseLOD LOD;
        
        // 56 standard bones (e.g., Unity HumanTrait.BoneCount)
        // Quantized to 16-bit compressed rotations (2 bytes per bone)
        public fixed ushort BoneRotations[56];
        
        // 52 ARKit standard facial blendshape weights (quantized 0.0 - 1.0 into 0 - 255)
        public fixed byte FaceBlendShapes[52];
        
        
        // Root motion offset / Hips positional delta if needed.
        // NOTE: Generator attributes (like [NetShiftPosition]) are ignored on nested struct fields,
        // because the source generator serializes nested structs as raw uncompressed byte blocks.
        // If quantization is required for this position, move it to the top level of the state struct.
        public Vector3 HipsPosition;
    }
}
