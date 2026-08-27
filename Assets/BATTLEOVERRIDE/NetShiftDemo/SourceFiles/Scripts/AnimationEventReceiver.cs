using UnityEngine;

namespace StarterAssets
{

    public class AnimationEventReceiver : MonoBehaviour
    {
        private CharacterMotor _motor;

        private void Awake()
        {

            _motor = GetComponentInParent<CharacterMotor>();
        }

        public void OnFootstep(AnimationEvent animationEvent)
        {
            if (_motor != null)
            {
                _motor.OnFootstep(animationEvent);
            }
        }

        public void OnLand(AnimationEvent animationEvent)
        {
            if (_motor != null)
            {
                _motor.OnLand(animationEvent);
            }
        }
    }
}
