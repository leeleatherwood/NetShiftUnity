// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI;
using System;
using Unity.Collections;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    public enum NetShiftPredictionMode
    {
        Disabled = 0,
        Enabled = 1
    }

    public interface INativePredictableEntity
    {
        uint EntityId { get; }
        bool IsController { get; }
        NetShiftPeer Peer { get; }
        
        NetShiftPredictionMode PredictionMode { get; }
        bool HasNewServerState(uint tick);

        /// <summary>
        /// Gets the pointer to the state history buffer for Burst diffing.
        /// </summary>
        unsafe void* GetStateBufferPtr();

        /// <summary>
        /// Gets the pointer to the server state history buffer for Burst diffing.
        /// </summary>
        unsafe void* GetServerStateBufferPtr();

        int StateStride { get; }
        int BufferSize { get; }

        bool NeedsReconciliation(uint serverTick, uint ackTick);
        
        void RestoreStateFromBuffer(uint tick);
        void ExecuteInputFromBuffer(uint tick, bool isResimulation);
        void CaptureStateToBuffer(uint tick);
    }

    public static class NativePredictableEntityRegistry
    {
        public static readonly System.Collections.Generic.HashSet<INativePredictableEntity> ActiveEntities = 
            new System.Collections.Generic.HashSet<INativePredictableEntity>();

        public static readonly System.Collections.Generic.HashSet<INativePredictableEntity> ActiveControllers = 
            new System.Collections.Generic.HashSet<INativePredictableEntity>();
    }
}
