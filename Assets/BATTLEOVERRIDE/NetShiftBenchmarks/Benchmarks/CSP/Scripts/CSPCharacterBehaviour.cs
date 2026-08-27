using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace NetShiftBenchmarks.CSP
{
    public class CSPCharacterBehaviour : NetShiftPredictedBehaviour<CSPCharacterInput, CSPCharacterState>
    {
        [Header("Movement Settings")]
        public float MoveSpeed = 30f;
        public float JumpForce = 15f;
        public float Gravity = -40f;

        private float currentYVelocity;

        [Header("Visuals")]
        public Transform PredictedVisual;
        public Transform ServerGhostVisual;

        protected override void Awake()
        {
            base.Awake();
            if (PredictedVisual != null)
            {
                var renderer = PredictedVisual.GetComponentInChildren<MeshRenderer>();
                if (renderer != null) renderer.material.color = Color.blue;
            }
            if (ServerGhostVisual != null)
            {
                var renderer = ServerGhostVisual.GetComponentInChildren<MeshRenderer>();
                // Red and semi-transparent
                if (renderer != null) renderer.material.color = new Color(1f, 0f, 0f, 0.5f);
            }
        }

         public override void ExecuteInput(CSPCharacterInput input, bool isResimulation)
        {
            float dt = 1f / 60f;

            // Apply gravity
            currentYVelocity += Gravity * dt;

            // Simple floor collision at Y = 1 (assuming cube is 2 units tall, or floor is at 0)
            bool isGrounded = transform.position.y <= 1.001f && currentYVelocity <= 0;
            
            if (isGrounded)
            {
                currentYVelocity = 0f;
                Vector3 pos = transform.position;
                pos.y = 1f;
                transform.position = pos;

                if (input.JumpPressed)
                {
                    currentYVelocity = JumpForce;
                }
            }

            Vector3 move = new Vector3(input.Horizontal * MoveSpeed, currentYVelocity, 0);
            Vector3 newPos = transform.position + (move * dt);
            newPos.x = Mathf.Clamp(newPos.x, -20f, 20f);
            transform.position = newPos;
        }

        public override CSPCharacterState CaptureState()
        {
            return new CSPCharacterState
            {
                Position = transform.position,
                Rotation = transform.rotation,
                YVelocity = currentYVelocity
            };
        }

        public override void RestoreState(CSPCharacterState state)
        {
            transform.position = state.Position;
            transform.rotation = state.Rotation;
            currentYVelocity = state.YVelocity;
        }

        protected override void ClientReconcile(CSPCharacterState serverState, uint serverTick, uint ackTick, uint currentTick)
        {
            base.ClientReconcile(serverState, serverTick, ackTick, currentTick);
            
            // This is called when the server's authoritative state arrives.
            // We visualize the exact raw server state by snapping the ghost cube to it!
            if (ServerGhostVisual != null)
            {
                ServerGhostVisual.position = serverState.Position;
                ServerGhostVisual.rotation = serverState.Rotation;
            }
        }

        private int _lastPressedKey = 0; // -1 for A/Left, 1 for D/Right, 0 for none

        private void Update()
        {
            if (!Identity.IsController) return;

            bool aWasPressedThisFrame = false;
            bool dWasPressedThisFrame = false;

            if (UnityEngine.InputSystem.Keyboard.current != null)
            {
                aWasPressedThisFrame = UnityEngine.InputSystem.Keyboard.current.aKey.wasPressedThisFrame || UnityEngine.InputSystem.Keyboard.current.leftArrowKey.wasPressedThisFrame;
                dWasPressedThisFrame = UnityEngine.InputSystem.Keyboard.current.dKey.wasPressedThisFrame || UnityEngine.InputSystem.Keyboard.current.rightArrowKey.wasPressedThisFrame;
            }
            else
            {
                aWasPressedThisFrame = UnityEngine.Input.GetKeyDown(KeyCode.A) || UnityEngine.Input.GetKeyDown(KeyCode.LeftArrow);
                dWasPressedThisFrame = UnityEngine.Input.GetKeyDown(KeyCode.D) || UnityEngine.Input.GetKeyDown(KeyCode.RightArrow);
            }

            if (aWasPressedThisFrame) _lastPressedKey = -1;
            if (dWasPressedThisFrame) _lastPressedKey = 1;
        }

        private void FixedUpdate()
        {
            if (!Identity.IsController) return;

            // Only capture input if we own this object
            float horizontal = 0f;
            bool jump = false;
            
            bool aIsPressed = false;
            bool dIsPressed = false;

            // Support both new Input System and legacy Input Manager
            if (UnityEngine.InputSystem.Keyboard.current != null)
            {
                aIsPressed = UnityEngine.InputSystem.Keyboard.current.aKey.isPressed || UnityEngine.InputSystem.Keyboard.current.leftArrowKey.isPressed;
                dIsPressed = UnityEngine.InputSystem.Keyboard.current.dKey.isPressed || UnityEngine.InputSystem.Keyboard.current.rightArrowKey.isPressed;
                jump = UnityEngine.InputSystem.Keyboard.current.spaceKey.isPressed;
            }
            else
            {
                aIsPressed = UnityEngine.Input.GetKey(KeyCode.A) || UnityEngine.Input.GetKey(KeyCode.LeftArrow);
                dIsPressed = UnityEngine.Input.GetKey(KeyCode.D) || UnityEngine.Input.GetKey(KeyCode.RightArrow);
                jump = UnityEngine.Input.GetKey(KeyCode.Space);
            }

            if (aIsPressed && dIsPressed)
            {
                horizontal = _lastPressedKey;
            }
            else if (aIsPressed)
            {
                horizontal = -1f;
                _lastPressedKey = -1;
            }
            else if (dIsPressed)
            {
                horizontal = 1f;
                _lastPressedKey = 1;
            }
            else
            {
                _lastPressedKey = 0;
            }

            var input = new CSPCharacterInput 
            { 
                Horizontal = horizontal,
                JumpPressed = jump
            };
            
            _lastInput = input;
        }

        private CSPCharacterInput _lastInput;

        protected override void OnEnable()
        {
            base.OnEnable();
            if (NetShiftClient.Instance != null)
            {
                NetShiftClient.Instance.OnProvideInput += OnProvideInput;
            }
        }

        protected override void OnDisable()
        {
            base.OnDisable();
            if (NetShiftClient.Instance != null)
            {
                NetShiftClient.Instance.OnProvideInput -= OnProvideInput;
            }
        }

        private void OnProvideInput(NetShiftInputBuilder builder)
        {
            if (!Identity.IsController) return;
            builder.AddInput(Identity.NetShiftEntityId, _lastInput);
        }
    }
}
