using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;

namespace BATTLEOVERRIDE.NetShift.PerformanceTests
{
    /// <summary>
    /// Input for a benchmark entity. Nothing drives it — it exists because
    /// <see cref="NetShiftPredictedBehaviour{TInput,TState}"/> is generic over one, and because
    /// the source generator only emits a codec for a state struct whose owning assembly also
    /// compiles the behaviour that carries it.
    /// </summary>
    public struct BenchmarkInput : IInputData
    {
        public uint Tick { get; set; }

        [field: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        public bool IsExtrapolated { get; set; }
    }

    /// <summary>
    /// What a benchmark entity replicates: a quantized position and a smallest-three rotation.
    ///
    /// This is the whole point of the fixture. Before it existed the harness attached no
    /// <see cref="NetShiftPredictedBehaviour{TInput,TState}"/> to anything, so every entity's
    /// <c>NetShiftEntity.EntityPrediction</c> was null, the broadcaster registered each entity with a
    /// NULL serializer function pointer, and the suite measured an empty tick — 29 bytes over 3600
    /// ticks. The wire cost of a replicated entity IS the measurement, so the struct has to carry
    /// the fields a real one carries.
    ///
    /// Position and Rotation are the two encodings a moving entity actually pays for, and both are
    /// compressed rather than raw so the numbers describe the shipping wire format:
    ///   - <c>[NetShiftPosition]</c> quantizes each axis over the benchmark world's extents.
    ///   - <c>[NetShiftRotation]</c> is the smallest-three quaternion codec (2 + 3x10 bits).
    ///
    /// <c>Health</c> is deliberately constant. It is what proves the delta path is doing its job:
    /// an unchanged field must cost a dirty-mask bit and nothing else, so if per-entity bytes ever
    /// grow by four, the delta encoder has stopped eliding it.
    ///
    /// Size matters here in a way it does not for a scenario test. Every attached behaviour
    /// allocates four persistent 1024-entry ring buffers (input, predicted state, server state, tick
    /// tags), so each field added to this struct costs 2 KB of native memory PER ENTITY — 20 MB
    /// across the 10,000-entity scalability scenario. Add fields only if they buy a measurement.
    /// </summary>
    public struct BenchmarkState : IStateData
    {
        public uint Tick { get; set; }

        // Bounds cover the harness's default 250^3 world with an order of magnitude of headroom,
        // so an entity that escapes its bounce box still encodes rather than clamping silently.
        [NetShiftPosition(-2000f, 2000f, 0.01f)]
        [NetShiftInterpolate]
        public Vector3 Position;

        [NetShiftRotation]
        public Quaternion Rotation;

        // Never written after spawn - see the class remarks.
        public float Health;
    }

    /// <summary>
    /// The replicated behaviour every benchmark entity carries.
    ///
    /// <b>Attach order is load-bearing.</b> <see cref="NetShiftPredictedBehaviour{TInput,TState}"/>'s
    /// Awake resolves <c>Identity</c> from the <c>NetShiftEntity</c> on its own GameObject, and
    /// <c>AddComponent</c> runs Awake synchronously — so the entity component must already be there.
    /// Attaching this first leaves it with a null Identity and no state buffer, and
    /// <c>GetStateHistoryInfo</c> then hands the broadcaster nothing to serialize. That cost a day
    /// during GATE 3 Phase D; <c>ReplicatedScenarioTests</c> carries the same note.
    ///
    /// <see cref="CaptureState"/> reads the transform directly rather than a shadow field, because
    /// the harness moves transforms and the benchmark should pay the same read a real game pays.
    /// </summary>
    public sealed class BenchmarkReplicatedBehaviour : NetShiftPredictedBehaviour<BenchmarkInput, BenchmarkState>
    {
        /// <summary>Constant across a run; see <see cref="BenchmarkState.Health"/>.</summary>
        public const float ConstantHealth = 100f;

        public override void ExecuteInput(BenchmarkInput input, bool isResimulation) { }

        public override BenchmarkState CaptureState()
        {
            var t = transform;
            return new BenchmarkState
            {
                Tick = Identity != null && Identity.Peer != null ? Identity.Peer.Tick.CurrentTick : 0u,
                Position = t.position,
                Rotation = t.rotation,
                Health = ConstantHealth
            };
        }

        public override void RestoreState(BenchmarkState state)
        {
            var t = transform;
            t.position = state.Position;
            t.rotation = state.Rotation;
        }
    }
}
