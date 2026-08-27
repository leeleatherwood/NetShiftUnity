// [NetShift LLAPI]
namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    /// <summary>
    /// The client half of the prediction contract, and the sibling of <see cref="IStateData"/>:
    /// an input is what the client sends and predicts with, a state is what the server sends back
    /// to correct it. Both live in LLAPI because a game that never touches HLAPI still has to be
    /// able to define its own input type - that is the whole of client-side prediction.
    ///
    /// Implementations must be unmanaged POD. That is what lets the generated codec bit-pack the
    /// type and the prediction ring index it by <c>tick % capacity</c> without knowing anything
    /// about it.
    /// </summary>
    public interface IInputData
    {
        uint Tick { get; set; }

        /// <summary>
        /// Set by the server when it had to invent this input because the real one never arrived.
        /// A client that sets it itself is tampering, and is kicked - see the input path in the
        /// predicted behaviour.
        /// </summary>
        bool IsExtrapolated { get; set; }
    }
}
