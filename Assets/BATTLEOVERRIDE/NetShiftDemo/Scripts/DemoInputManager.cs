using UnityEngine;
using UnityEngine.InputSystem;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI;

namespace BATTLEOVERRIDE.NetShiftDemo
{
    public class DemoInputManager : MonoBehaviour
    {
        public static DemoInputManager Instance { get; private set; }
        

        private InputAction _moveAction;
        private InputAction _jumpAction;
        private InputAction _sprintAction;


        private void Awake()
        {
            Instance = this;

            // Barebones Modern Input setup
            _moveAction = new InputAction("Move", type: InputActionType.Value, expectedControlType: "Vector2");
            _moveAction.AddCompositeBinding("SOCDVector2")
                .With("forward", "<Keyboard>/w")
                .With("back", "<Keyboard>/s")
                .With("left", "<Keyboard>/a")
                .With("right", "<Keyboard>/d");
            
            _jumpAction = new InputAction("Jump", type: InputActionType.Button);
            _jumpAction.AddBinding("<Keyboard>/space");

            _sprintAction = new InputAction("Sprint", type: InputActionType.Button);
            _sprintAction.AddBinding("<Keyboard>/leftShift");
        }

        private void OnEnable()
        {
            _moveAction.Enable();
            _jumpAction.Enable();
            _sprintAction.Enable();
        }

        private void OnDisable()
        {
            _moveAction.Disable();
            _jumpAction.Disable();
            _sprintAction.Disable();
        }

        public DemoPlayerInput PollDeviceInputs()
        {
            Vector2 move = _moveAction.ReadValue<Vector2>();
            bool jump = _jumpAction.ReadValue<float>() > 0.5f;
            bool sprint = _sprintAction.ReadValue<float>() > 0.5f;

            var input = new DemoPlayerInput
            {
                MoveDirection = new Vector3(move.x, 0, move.y).normalized,
                LookYaw = 0f, 
                InputMagnitude = move.magnitude,
                Jump = jump,
                Sprint = sprint
            };


            return input;
        }
    }
}
