// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Animation
{
    /// <summary>
    /// Optional, specialized state for characters requiring precise skeleton replication 
    /// (e.g. active ragdolls, exact melee weapon traces).
    /// Kept separate from standard CharacterState to prevent bloating non-animated entities.
    /// </summary>
    public struct HumanoidAnimationState : IStateData
    {
        public uint Tick { get; set; }
        
        // Using a nullable struct means that if a character is culled, dead, or not animating,
        // NetShift's nullable serializer will write exactly 1 byte (hasValue = false),
        // completely skipping the payload.
        public NetShiftHumanoidPose? Pose;
    }
}
