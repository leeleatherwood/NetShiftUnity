using BATTLEOVERRIDE.NetShift.HLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.Samples.QuickStart
{
    /// <summary>
    /// Starts the game and feeds it input. Everything else - the socket, the tick loop, snapshots,
    /// area of interest, the prediction ring, rollback - is the runner's job.
    ///
    /// Scene setup: one GameObject with NetShiftRunner, a transport (MemoryTransport for a single
    /// process, RustNativeTransport for a real one) and this script. Set the runner's PlayerPrefab
    /// to a prefab carrying NetShiftEntity + QuickStartCharacter + CharacterController, and register
    /// it with NetShift/Scan and Build Prefab Database.
    /// </summary>
    [RequireComponent(typeof(NetShiftRunner))]
    public sealed class QuickStartGame : MonoBehaviour
    {
        private NetShiftRunner _runner;

        private void Awake()
        {
            _runner = GetComponent<NetShiftRunner>();
            _runner.OnProvideInput += ProvideInput;
        }

        // StartHost runs server and client in this process. A dedicated server calls StartServer,
        // and the machines connecting to it call StartClient; nothing else here changes.
        private void Start() => _runner.StartHost();

        /// <summary>
        /// Fires once per client tick. What goes in here is predicted locally and sent to the
        /// server to be executed authoritatively - the same struct through the same code path, which
        /// is what makes the two agree.
        /// </summary>
        private void ProvideInput(NetShiftInputBuilder builder)
        {
            var character = _runner.ControlledEntity;
            if (character == null) return;

            var input = new NetShiftCharacterInput
            {
                Move = new Vector2(Input.GetAxisRaw("Horizontal"), Input.GetAxisRaw("Vertical")),
                Look = new Vector2(Input.GetAxis("Mouse X"), Input.GetAxis("Mouse Y")),
            };
            input.Set(NetShiftButtons.Jump, Input.GetButton("Jump"));

            builder.AddInput(character.NetShiftEntityId, input);
        }
    }
}
