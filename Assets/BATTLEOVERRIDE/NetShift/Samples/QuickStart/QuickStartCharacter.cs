using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.Samples.QuickStart
{
    /// <summary>
    /// A server-authoritative character with client-side prediction and reconciliation.
    ///
    /// ExecuteInput is the whole movement model, and it runs in three situations: on the client the
    /// moment input is sampled (the prediction), on the server when that input arrives (the
    /// authority), and on the client again for every tick after a correction (the replay). Writing
    /// it once is what makes those three agree. <paramref name="isResimulation"/> is true only in
    /// the third case, and exists so one-shot effects - sounds, muzzle flashes, damage numbers - can
    /// be skipped while re-running history.
    /// </summary>
    [RequireComponent(typeof(CharacterController))]
    public sealed class QuickStartCharacter : NetShiftPlayer<NetShiftCharacterInput, NetShiftCharacterState>
    {
        [SerializeField] private float _speed = 6f;
        [SerializeField] private float _jumpSpeed = 7f;
        [SerializeField] private float _gravity = -20f;

        private CharacterController _controller;
        private float _verticalSpeed;

        protected override void Awake()
        {
            base.Awake();
            _controller = GetComponent<CharacterController>();
        }

        public override void ExecuteInput(NetShiftCharacterInput input, bool isResimulation)
        {
            Vector3 move = new Vector3(input.Move.x, 0f, input.Move.y);
            if (move.sqrMagnitude > 1f) move.Normalize();

            _verticalSpeed = _controller.isGrounded
                ? (input.Held(NetShiftButtons.Jump) ? _jumpSpeed : -1f)
                : _verticalSpeed + _gravity * TickDeltaTime;

            Vector3 velocity = move * _speed;
            velocity.y = _verticalSpeed;
            _controller.Move(velocity * TickDeltaTime);

            if (move.sqrMagnitude > 0.0001f) transform.rotation = Quaternion.LookRotation(move);
        }

        /// <summary>Everything ExecuteInput reads that is not already in the input.</summary>
        public override NetShiftCharacterState CaptureState() => new NetShiftCharacterState
        {
            Position = transform.position,
            Rotation = transform.rotation,
            Velocity = new Vector3(0f, _verticalSpeed, 0f),
            IsGrounded = _controller.isGrounded,
        };

        /// <summary>The exact inverse of CaptureState. Rollback rewinds to here, then replays.</summary>
        public override void RestoreState(NetShiftCharacterState state)
        {
            transform.position = state.Position;
            transform.rotation = state.Rotation;
            _verticalSpeed = state.Velocity.y;
        }

        /// <summary>
        /// Replaying is not free, so only do it when the server disagrees by something a player
        /// could see. The base default returns true and replays every single tick.
        /// </summary>
        public override bool NeedsReconciliation(NetShiftCharacterState predicted, NetShiftCharacterState server)
            => (predicted.Position - server.Position).sqrMagnitude > 0.0001f;
    }
}
