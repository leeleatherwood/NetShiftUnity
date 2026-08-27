// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    using Unity.Collections;
    using Unity.Burst;

    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
    public unsafe delegate void SerializeKeyframeRawDelegate(byte* bufferPtr, int bufferCapacity, int* bytesWritten, void* statePtr, uint targetConnectionId, ulong controllerId);

    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
    public unsafe delegate void SerializeDeltaRawDelegate(byte* bufferPtr, int bufferCapacity, int* bytesWritten, void* currentPtr, void* baselinePtr, uint targetConnectionId, ulong controllerId);

    public unsafe struct EntityStateHistoryInfo
    {
        public uint EntityId;
        public void* StateBufferPtr;
        public int Capacity;
        public int Stride;
        public uint PrefabId;
        public ulong OwnerId;
        public ulong ControllerId;
        public Unity.Burst.FunctionPointer<SerializeKeyframeRawDelegate> SerializeKeyframeRaw;
        public Unity.Burst.FunctionPointer<SerializeDeltaRawDelegate> SerializeDeltaRaw;
        /// <summary>
        /// Newest tick at which this entity's captured state actually DIFFERED from the capture
        /// before it. 0 = unknown, which the packer reads as "always send".
        ///
        /// <para>The dormancy signal. Costed once per entity per tick — not once per (peer, entity)
        /// pair — and it is what lets the native packer skip a pair with no codec call at all when
        /// the state that peer already holds is the current state.</para>
        /// </summary>
        public uint LastChangeTick;
    }

    public interface INetShiftEntityPrediction
    {
        void ServerExecuteInput(System.ArraySegment<byte> payload, uint tick, bool isExtrapolated = false);
        
        // Bit-packed, like every other state codec. These carry ONLY the state payload - the
        // caller owns any framing around it. They used to also write the spawn header
        // (PrefabId/OwnerId/ControllerId), which nothing read back: the client snapshot path gets
        // that header from native code out of EntityStateHistoryInfo, and the shard path's reader
        // (ApplyShardState) goes straight to DeserializeKeyframe. It was vestigial from before the
        // native broadcaster and left the shard stream three fields out of step with its reader.
        void ServerCaptureKeyframe(ref BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftBitWriter writer, uint serverTick);
        void ServerCaptureDelta(ref BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftBitWriter writer, uint serverTick, uint baselineTick);
        void ServerCaptureState(uint tick);
        
        EntityStateHistoryInfo GetStateHistoryInfo();
        bool IsHistoryBufferValid { get; }
        bool TryGetHistoricalTransform(uint tick, out UnityEngine.Vector3 position, out UnityEngine.Quaternion rotation);
        
        void ClientPredictInput(System.ArraySegment<byte> payload, uint tick);
        
        // The reader handed in is windowed to this entity's payload, so a codec that over-reads
        // hits the end of its own record rather than the next entity's header.
        void ClientReconcileKeyframe(ref BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftBitReader reader, uint serverTick, uint ackTick, uint currentTick);
        /// <summary>
        /// Decodes one delta record against this entity's own state at <paramref name="baselineTick"/>.
        ///
        /// <para>Returns false, having decoded nothing, when this client does not hold that tick.
        /// The caller asks for keyframes on a false; it must not treat the entity as updated.</para>
        /// </summary>
        bool ClientReconcileDelta(ref BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftBitReader reader, uint baselineTick, uint serverTick, uint ackTick, uint currentTick);

        /// <summary>
        /// Applies authoritative state received from a shard into the server's state ring buffer.
        /// </summary>
        void ApplyShardState(byte[] data, int offset, int length, uint tick);
    }
}
