using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShiftDemo;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;

namespace StarterAssets
{
    [RequireComponent(typeof(CharacterController))]
    public class CharacterMotor : MonoBehaviour
    {

        [Header("Player")]
        [SerializeField] private float moveSpeed = 4.0f;
        [SerializeField] private float sprintSpeed = 7.0f;
        [SerializeField] private float speedChangeRate = 10.0f;

        [SerializeField] private AudioClip landingAudioClip;
        [SerializeField] private AudioClip[] footstepAudioClips;
        [Range(0, 1)] [SerializeField] private float footstepAudioVolume = 0.5f;

        [Space(10)]
        [SerializeField] private float jumpHeight = 1.2f;
        [SerializeField] private float gravity = -15.0f;

        [Space(10)]
        [SerializeField] private float jumpTimeout = 0.50f;
        [SerializeField] private float fallTimeout = 0.15f;

        [Header("Player Grounded")]
        [SerializeField] private bool grounded = true;
        [SerializeField] private float groundedOffset = -0.14f;
        [SerializeField] private float groundedRadius = 0.28f;
        [SerializeField] private LayerMask groundLayers;

        private float _speed;
        private float _animationBlend;
        private float _targetRotation = 0.0f;
        private float _rotationVelocity;
        private float _verticalVelocity;
        private float _terminalVelocity = 53.0f;

        private float _jumpTimeoutDelta;
        private float _fallTimeoutDelta;
        private bool _isJumping;
        private bool _isFreeFalling;
        private bool _sprinting;

        private int _animIDSpeed;
        private int _animIDGrounded;
        private int _animIDJump;
        private int _animIDFreeFall;
        private int _animIDMotionSpeed;

        private Animator _animator;
        private bool _hasAnimator;
        private CharacterController _controller;
        private NetShiftEntity _identity;
        // 1: Capacity of 1 is sufficient since we only need to verify if at least one overlap exists for the grounded check.
        private readonly Collider[] _groundedOverlapResults = new Collider[1];
        private void Awake()
        {
            _animator = GetComponentInChildren<Animator>();
            _hasAnimator = _animator != null;
            _controller = GetComponent<CharacterController>();
            _identity = GetComponent<NetShiftEntity>();
            
            AssignAnimationIDs();
        }

        private void Start()
        {
            _jumpTimeoutDelta = jumpTimeout;
            _fallTimeoutDelta = fallTimeout;
        }

        public void ExecuteMovement(DemoPlayerInput input, float deltaTime, bool isResimulation)
        {
            if (_controller != null && !_controller.enabled)
            {
                UnityEngine.Debug.LogWarning($"[CharacterMotor] CharacterController is disabled before Move! Enabling it.");
                _controller.enabled = true;
            }

            JumpAndGravity(input, deltaTime, isResimulation);
            GroundedCheck();
            Move(input, deltaTime, isResimulation);
        }

        public PlayerState CaptureState()
        {
            return new PlayerState
            {
                Position = transform.position,
                Rotation = transform.rotation,
                TargetRotation = _targetRotation,
                VerticalVelocity = _verticalVelocity,
                Speed = _speed,
                AnimationBlend = _animationBlend,
                MotionSpeed = _hasAnimator ? _animator.GetFloat(_animIDMotionSpeed) : 1f,
                RotationVelocity = _rotationVelocity,
                FallTimeoutDelta = _fallTimeoutDelta,
                JumpTimeoutDelta = _jumpTimeoutDelta,
                IsGrounded = grounded,
                IsJumping = _isJumping,
                IsFreeFalling = _isFreeFalling,
                Sprint = _sprinting
            };
        }

        public void RestoreState(PlayerState state)
        {
            if (_controller != null)
            {
                _controller.enabled = false;
                transform.localPosition = state.Position;
                transform.localRotation = state.Rotation;
                _controller.enabled = true;
            }
            else
            {
                transform.localPosition = state.Position;
                transform.localRotation = state.Rotation;
            }

            _targetRotation = state.TargetRotation;

            _verticalVelocity = state.VerticalVelocity;
            _speed = state.Speed;
            _animationBlend = state.AnimationBlend;
            _rotationVelocity = state.RotationVelocity;
            _fallTimeoutDelta = state.FallTimeoutDelta;
            _jumpTimeoutDelta = state.JumpTimeoutDelta;
            
            grounded = state.IsGrounded;
            _isJumping = state.IsJumping;
            _isFreeFalling = state.IsFreeFalling;
            _sprinting = state.Sprint;

            if (_hasAnimator)
            {
                _animator.SetFloat(_animIDSpeed, _animationBlend);
                _animator.SetFloat(_animIDMotionSpeed, state.MotionSpeed);
                _animator.SetBool(_animIDGrounded, grounded);
                _animator.SetBool(_animIDJump, _isJumping);
                _animator.SetBool(_animIDFreeFall, _isFreeFalling);
            }
        }

        public void UpdateAnimations(DemoPlayerInput input)
        {
            if (!_hasAnimator) return;

            _animator.SetFloat(_animIDSpeed, _animationBlend);
            _animator.SetFloat(_animIDMotionSpeed, input.InputMagnitude);
            _animator.SetBool(_animIDGrounded, grounded);
            _animator.SetBool(_animIDJump, _isJumping);
            _animator.SetBool(_animIDFreeFall, _isFreeFalling);
        }

        public void ApplyAnimationState(PlayerState before, PlayerState after, float t)
        {
            if (!_hasAnimator) return;
            if (before.Tick == 0) return;

            float blend = after.Tick > 0 ? Mathf.Lerp(before.AnimationBlend, after.AnimationBlend, t) : before.AnimationBlend;
            float motion = after.Tick > 0 ? Mathf.Lerp(before.MotionSpeed, after.MotionSpeed, t) : before.MotionSpeed;

            _animator.SetFloat(_animIDSpeed, blend);
            _animator.SetFloat(_animIDMotionSpeed, motion);
            _animator.SetBool(_animIDGrounded, before.IsGrounded);
            _animator.SetBool(_animIDJump, before.IsJumping);
            _animator.SetBool(_animIDFreeFall, before.IsFreeFalling);
        }

        private void AssignAnimationIDs()
        {
            _animIDSpeed = Animator.StringToHash("Speed");
            _animIDGrounded = Animator.StringToHash("Grounded");
            _animIDJump = Animator.StringToHash("Jump");
            _animIDFreeFall = Animator.StringToHash("FreeFall");
            _animIDMotionSpeed = Animator.StringToHash("MotionSpeed");
        }

        private void GroundedCheck()
        {
            Vector3 spherePosition = new Vector3(transform.position.x, transform.position.y - groundedOffset, transform.position.z);
            
            // Resolve correct active physics scene (local client prediction / server shard / default)
            PhysicsScene activePhysicsScene = (_identity != null && _identity.Peer != null)
                ? _identity.Peer.GetActivePhysicsScene()
                : Physics.defaultPhysicsScene;

            int count = activePhysicsScene.OverlapSphere(spherePosition, groundedRadius, _groundedOverlapResults, groundLayers, QueryTriggerInteraction.Ignore);
            grounded = count > 0;
        }

        private void Move(DemoPlayerInput input, float deltaTime, bool isResimulation)
        {
            _sprinting = input.Sprint;
            float targetSpeed = _sprinting ? sprintSpeed : moveSpeed;
            if (input.MoveDirection == Vector3.zero) targetSpeed = 0.0f;

            float currentHorizontalSpeed = _speed;
            float speedOffset = 0.1f;
            float inputMagnitude = input.InputMagnitude;

            if (currentHorizontalSpeed < targetSpeed - speedOffset || currentHorizontalSpeed > targetSpeed + speedOffset)
            {
                _speed = Mathf.Lerp(currentHorizontalSpeed, targetSpeed * inputMagnitude, deltaTime * speedChangeRate);
                _speed = Mathf.Round(_speed * 1000f) / 1000f;
            }
            else
            {
                _speed = targetSpeed;
            }

            _animationBlend = Mathf.Lerp(_animationBlend, targetSpeed, deltaTime * speedChangeRate);
            if (_animationBlend < 0.01f) _animationBlend = 0f;

            _targetRotation = input.LookYaw;
            transform.rotation = Quaternion.Euler(0.0f, _targetRotation, 0.0f);

            Vector3 moveVector = input.MoveDirection.normalized * (_speed * deltaTime) + new Vector3(0.0f, _verticalVelocity, 0.0f) * deltaTime;
            
            _controller.Move(moveVector);
        }

        private void JumpAndGravity(DemoPlayerInput input, float deltaTime, bool isResimulation)
        {
            if (grounded)
            {
                _fallTimeoutDelta = fallTimeout;
                _isJumping = false;
                _isFreeFalling = false;

                if (_verticalVelocity < 0.0f) _verticalVelocity = -2f;

                if (input.Jump && _jumpTimeoutDelta <= 0.0f)
                {
                    _verticalVelocity = Mathf.Sqrt(jumpHeight * -2f * gravity);
                    _isJumping = true;
                }

                if (_jumpTimeoutDelta >= 0.0f) _jumpTimeoutDelta -= deltaTime;
            }
            else
            {
                _jumpTimeoutDelta = jumpTimeout;

                if (_fallTimeoutDelta >= 0.0f)
                {
                    _fallTimeoutDelta -= deltaTime;
                }
                else
                {
                    _isFreeFalling = true;
                }
            }

            if (_verticalVelocity < _terminalVelocity)
            {
                _verticalVelocity += gravity * deltaTime;
            }
        }

        private void OnDrawGizmosSelected()
        {
            Color transparentGreen = new Color(0.0f, 1.0f, 0.0f, 0.35f);
            Color transparentRed = new Color(1.0f, 0.0f, 0.0f, 0.35f);

            if (grounded) Gizmos.color = transparentGreen;
            else Gizmos.color = transparentRed;

            Gizmos.DrawSphere(
                new Vector3(transform.position.x, transform.position.y - groundedOffset, transform.position.z),
                groundedRadius);
        }

        public void OnFootstep(AnimationEvent animationEvent)
        {
            if (animationEvent.animatorClipInfo.weight > 0.5f && footstepAudioClips.Length > 0)
            {
                var index = Random.Range(0, footstepAudioClips.Length);
                AudioSource.PlayClipAtPoint(footstepAudioClips[index], transform.TransformPoint(_controller.center), footstepAudioVolume);
            }
        }

        public void OnLand(AnimationEvent animationEvent)
        {
            if (animationEvent.animatorClipInfo.weight > 0.5f && landingAudioClip != null)
            {
                AudioSource.PlayClipAtPoint(landingAudioClip, transform.TransformPoint(_controller.center), footstepAudioVolume);
            }
        }
    }
}
