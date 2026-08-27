using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShiftDemo;

namespace StarterAssets
{
    [RequireComponent(typeof(CharacterMotor))]
    [RequireComponent(typeof(NetShiftEntity))]
    public class Character : NetShiftPredictedBehaviour<DemoPlayerInput, PlayerState>, INetShiftPawn
    {
        public INetShiftController Controller => _controllerInterface;
        
        private INetShiftController _controllerInterface;
        private CharacterMotor _motor;


        protected override void Awake()
        {
            base.Awake();
            // Remote state is applied directly through RestoreState. The NetShiftTemporalAA
            // OnRemoteInterpolate path this used to rely on was removed in 60be411; buffered
            // remote interpolation is GATE 1 work. While this is false the base class applies
            // remote state itself, so remote players move (in hard tick steps) rather than freeze.
            InterpolateRemoteEntities = false;
            _motor = GetComponent<CharacterMotor>();

            if (Identity != null)
            {
                Identity.OnControlGained += HandleControlGained;
                Identity.OnControlLost += HandleControlLost;
            }

            UpdateControllerState();
        }

        protected override void OnEnable()
        {
            base.OnEnable();
            if (NetShiftClient.Instance != null)
            {
                NetShiftClient.Instance.OnProvideInput += HandleProvideInput;
            }
        }

        protected override void OnDisable()
        {
            base.OnDisable();
            if (NetShiftClient.Instance != null)
            {
                NetShiftClient.Instance.OnProvideInput -= HandleProvideInput;
            }
        }

        // Replaces NetShiftRunner.RegisterInputProvider, which was removed in 60be411. The entity
        // id has to come from the behaviour rather than the scene-level DemoInputManager, which is
        // why this lives here; DemoInputManager is now a pure device poller.
        private void HandleProvideInput(NetShiftInputBuilder builder)
        {
            if (Identity == null || !Identity.IsController) return;
            if (DemoInputManager.Instance == null) return;
            builder.AddInput(Identity.NetShiftEntityId, DemoInputManager.Instance.PollDeviceInputs());
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
            if (Identity != null)
            {
                Identity.OnControlGained -= HandleControlGained;
                Identity.OnControlLost -= HandleControlLost;
            }
        }

        private void HandleControlGained()
        {
            var animator = GetComponentInChildren<Animator>();
            if (CameraManager.Instance != null)
            {
                Transform followTarget = (animator != null && animator.transform != transform) ? animator.transform : transform;
                CameraManager.Instance.SetTarget(followTarget);
            }
            UpdateControllerState();
        }

        private void HandleControlLost()
        {
            UpdateControllerState();
        }

        private void UpdateControllerState()
        {
            var controller = GetComponent<CharacterController>();
            if (controller == null) return;

            if (Identity.Peer is NetShiftServer)
            {
                controller.enabled = true;
                if (_motor != null) _motor.enabled = true;
            }
            else
            {
                bool isPredictiveLocal = Identity.IsController && PredictionMode != NetShiftPredictionMode.Disabled;
                controller.enabled = isPredictiveLocal;
                if (_motor != null) _motor.enabled = isPredictiveLocal;
            }
        }

        public void OnGainedControl(INetShiftController controller)
        {
            _controllerInterface = controller;
        }

        public void OnLostControl()
        {
            _controllerInterface = null;
        }

        public void UpdateAnimations(DemoPlayerInput input)
        {
            _motor.UpdateAnimations(input);
        }


        public override void ExecuteInput(DemoPlayerInput input, bool isResimulation)
        {


            if (input.IsExtrapolated)
            {
                input.Jump = false;
            }
            var peer = Identity.Peer;
            float deltaTime = Time.fixedDeltaTime;

            Vector3 posBefore = transform.position;

            _motor.ExecuteMovement(input, deltaTime, isResimulation);

            if (!isResimulation)
            {
                _motor.UpdateAnimations(input);
            }

            Vector3 posAfter = transform.position;
            
            if (Identity.Peer is NetShiftServer)
            {

            }
        }

        public override PlayerState CaptureState()
        {
            return _motor.CaptureState();
        }

        public override void RestoreState(PlayerState state)
        {
            _motor.RestoreState(state);
        }

        public override void OnRemoteStateReceived(PlayerState state)
        {
            // The base class stores states in _serverStateBuffer and, with
            // InterpolateRemoteEntities false, applies them through RestoreState.
        }

        public override bool NeedsReconciliation(PlayerState predictedState, PlayerState serverState)
        {
            float dist = Vector3.Distance(predictedState.Position, serverState.Position);
            if (dist > 0.15f)
            {
                return true;
            }
            return false;
        }

        public void OnSprintStateChanged(bool oldSprint, bool newSprint)
        {
        }
    }
}
