// [NetShift LLAPI]
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation
{
    public enum HitboxType : byte
    {
        Default = 0,
        Head = 1,
        Torso = 2,
        LeftArm = 3,
        RightArm = 4,
        LeftLeg = 5,
        RightLeg = 6,
        Custom = 255
    }

    public class HitboxPart : MonoBehaviour
    {
        [Tooltip("The type of hitbox this collider represents, used for damage multipliers (e.g., Headshot).")]
        public HitboxType Type = HitboxType.Default;
        
        internal Collider Collider { get; private set; }

        private void Awake()
        {
            Collider = GetComponent<Collider>();
            if (Collider != null && !(Collider is BoxCollider || Collider is SphereCollider || Collider is CapsuleCollider))
            {
                Debug.LogError($"[HitboxPart] Entity {gameObject.name} has unsupported collider type: {Collider.GetType().Name}. Only BoxCollider, SphereCollider, and CapsuleCollider are supported.");
            }
        }
    }
}
