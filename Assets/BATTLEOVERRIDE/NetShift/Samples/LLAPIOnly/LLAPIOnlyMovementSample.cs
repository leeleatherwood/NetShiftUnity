// [NetShift LLAPI sample]
//
// The A3 self-sufficiency probe. This assembly references BATTLEOVERRIDE.NetShift.LLAPI and
// NOTHING ELSE - see its .asmdef. It exists to make one product promise falsifiable:
//
//     "LLAPI is complete and self-sufficient. A game may ship on LLAPI alone."
//
// It is not a tutorial and not the QuickStart sample (that is B3, and it uses HLAPI). It is a
// compile gate. If it stops compiling, the low layer has stopped being able to stand on its own,
// and the failure names exactly which capability leaked upward into the facade.
//
// It covers all four things the promise has to mean at minimum:
//   1. start a server            2. connect a client
//   3. spawn a player-controlled character
//   4. server-authoritative movement with client-side prediction and reconciliation
//
// Deliberately uses MemoryTransport so the probe is self-contained: no sockets, no connect
// tokens, no private key, nothing that could fail for a reason unrelated to the boundary.

using System.Runtime.InteropServices;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.Samples.LLAPIOnly
{
    /// <summary>
    /// What the player sends. Authored by the game, not the framework - a POD struct so the
    /// generated codec can bit-pack it and the prediction ring can index it by tick.
    /// </summary>
    public struct MoveInput : IInputData
    {
        public uint Tick { get; set; }

        // MarshalAs(U1) on every bool: C# bool is 4 bytes in a marshalled struct but 1 byte to the
        // Rust core, and the generator refuses to emit a codec without it (NSG001) rather than let
        // the layouts silently disagree across the FFI boundary.
        [field: MarshalAs(UnmanagedType.U1)]
        public bool IsExtrapolated { get; set; }

        public float Horizontal;
        public float Vertical;

        [MarshalAs(UnmanagedType.U1)]
        public bool Jump;
    }

    /// <summary>
    /// What the server replicates back. Compared against the prediction to decide whether this
    /// client mispredicted and has to roll back.
    /// </summary>
    public struct MoveState : IStateData, INetShiftTransformState
    {
        public uint Tick { get; set; }

        public Vector3 Pos;
        public Vector3 Vel;
        public float Yaw;

        public Vector3 Position => Pos;
        public Quaternion Rotation => Quaternion.Euler(0f, Yaw, 0f);
    }

    /// <summary>
    /// The predicted character. Runs identically on the client (predicting ahead) and the server
    /// (authoritative); <paramref name="isResimulation"/> is the only thing that differs, and only
    /// so effects can be suppressed during replay.
    /// </summary>
    public sealed class SampleCharacter : NetShiftPredictedBehaviour<MoveInput, MoveState>
    {
        [SerializeField] private float _speed = 6f;
        [SerializeField] private float _gravity = -20f;

        private CharacterController _controller;

        protected override void Awake()
        {
            base.Awake();
            _controller = GetComponent<CharacterController>();
        }

        public override void ExecuteInput(MoveInput input, bool isResimulation)
        {
            Vector3 wish = new Vector3(input.Horizontal, 0f, input.Vertical);
            if (wish.sqrMagnitude > 1f) wish.Normalize();

            Vector3 velocity = wish * _speed;
            velocity.y = _controller.isGrounded
                ? (input.Jump ? 7f : -1f)
                : _velocityY + _gravity * TickDeltaTime;
            _velocityY = velocity.y;

            _controller.Move(velocity * TickDeltaTime);

            if (wish.sqrMagnitude > 0.0001f)
            {
                transform.rotation = Quaternion.LookRotation(wish);
            }
        }

        private float _velocityY;

        public override MoveState CaptureState() => new MoveState
        {
            Pos = transform.position,
            Vel = new Vector3(0f, _velocityY, 0f),
            Yaw = transform.eulerAngles.y,
        };

        public override void RestoreState(MoveState state)
        {
            transform.position = state.Pos;
            transform.rotation = Quaternion.Euler(0f, state.Yaw, 0f);
            _velocityY = state.Vel.y;
        }

        /// <summary>
        /// Rolling back is not free, so only do it when the server actually disagrees by an amount
        /// a player could see. Returning true unconditionally (the base default) replays every tick.
        /// </summary>
        public override bool NeedsReconciliation(MoveState predicted, MoveState server)
            => (predicted.Pos - server.Pos).sqrMagnitude > 0.0001f;
    }

    /// <summary>
    /// Boots a host (server + local client) over MemoryTransport, spawns a character for each
    /// authenticated player, and pumps that player's input every tick.
    /// </summary>
    public sealed class LLAPIOnlyBootstrap : MonoBehaviour
    {
        [SerializeField] private GameObject _playerPrefab;

        private NetShiftServer _server;
        private NetShiftClient _client;

        private void Start()
        {
            var transport = gameObject.AddComponent<MemoryTransport>();
            StartServer(transport);
            StartClient(transport);
        }

        private void StartServer(ITransport transport)
        {
            _server = gameObject.AddComponent<NetShiftServer>();
            // The peer calls Prefabs.Initialize() itself, which loads NetShiftPrefabDatabase from
            // Resources. One registry per peer: the pool is per-peer state, and a shared one would
            // hand the client an instance the server already considers live.
            _server.Prefabs = new NetShiftPrefabRegistry();
            _server.Initialize(transport, new NetShiftServerConfig
            {
                MaxConnections = 8,
                SnapshotRate = 20,
                WorldBoundsMin = new Vector3(-500f, -100f, -500f),
                WorldBoundsMax = new Vector3(500f, 100f, 500f),
            });
            _server.StartServer();

            _server.Players.OnPlayerAuthenticated += (connectionId, auth) =>
            {
                var character = NetShiftEntity.Instantiate(
                    _playerPrefab, Vector3.zero, Quaternion.identity,
                    ownerId: 0, controllerId: auth.PlayerId);

                if (character != null)
                {
                    _server.GrantControl(character, auth.PlayerId);
                }
            };
        }

        private void StartClient(ITransport transport)
        {
            _client = gameObject.AddComponent<NetShiftClient>();
            _client.Prefabs = new NetShiftPrefabRegistry();
            _client.Initialize(transport, new NetShiftClientConfig { PlayerId = 1 });

            _client.OnConnectedToServer += () => _client.Authenticate(_client.ServerConnectionId, null);
            _client.OnProvideInput += PollInput;
            _client.ConnectToServer();
        }

        /// <summary>
        /// Fires once per client tick. Whatever is added here is what gets predicted locally and
        /// sent to the server for authoritative execution - the same struct, the same code path.
        /// </summary>
        private void PollInput(NetShiftInputBuilder builder)
        {
            foreach (var entity in _client.NetShiftEntities.All)
            {
                if (!entity.IsController) continue;

                builder.AddInput(entity.NetShiftEntityId, new MoveInput
                {
                    Horizontal = Input.GetAxisRaw("Horizontal"),
                    Vertical = Input.GetAxisRaw("Vertical"),
                    Jump = Input.GetButton("Jump"),
                });
            }
        }

        private void OnDestroy()
        {
            if (_client != null) _client.Shutdown();
            if (_server != null) _server.Shutdown();
        }
    }
}
