// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    public class NetShiftInputBuilder
    {
        private NetDataWriter _writer;

        // One input struct's bit-packed bytes, so its length is known before the batch record is
        // written. Sized well past MaxInputPayloadBytes; an input struct that does not fit is a
        // design error, not a runtime condition.
        private readonly byte[] _scratch = new byte[1024];

        private NetShiftClient _client;
        private uint _tick;

        internal void Reset(NetShiftClient client, NetDataWriter writer, uint tick)
        {
            _client = client;
            _writer = writer;
            _tick = tick;
        }

        public unsafe void AddInput<T>(uint entityId, T input) where T : new()
        {
            if (_client == null || _writer == null) return;

            var codec = NetShiftInputCodec<T>.Serialize;
            if (codec == null)
            {
                LogShift.LogError(
                    $"[NetShift] No generated input codec for {typeof(T)}. Input structs must implement " +
                    "IInputData so the source generator emits and registers one; nothing was sent for this input.");
                return;
            }

            // 1. Serialize to scratch to get length. Bit-packed, so the payload ends mid-byte and
            //    the trailing 0-7 bits are padding no reader consumes - the length prefix below is
            //    what bounds it, exactly as the per-entity payload length does on the state side.
            int length;
            fixed (byte* scratchPtr = _scratch)
            {
                var bits = new NetShiftBitWriter(scratchPtr, _scratch.Length);
                codec(ref bits, input);
                bits.Flush();
                if (bits.IsFailed)
                {
                    LogShift.LogError(
                        $"[NetShift] Input struct {typeof(T)} overflowed the {_scratch.Length}-byte input scratch buffer; input dropped.");
                    return;
                }
                length = bits.BytesWritten;
            }

            // 2. Write to main batch payload: [EntityId (4)] [Length (2)] [Payload (length)]
            _writer.Put(entityId);
            _writer.Put((ushort)length);
            _writer.Put(_scratch, 0, length);

            // 3. Client-Side Prediction: Route locally
            if (_client.NetShiftEntities.TryGet(entityId, out var entity))
            {
                // Cached accessor, not GetComponent: this runs per controlled entity per tick.
                var prediction = entity.EntityPrediction;
                if (prediction != null)
                {
                    var payload = new System.ArraySegment<byte>(_scratch, 0, length);
                    prediction.ClientPredictInput(payload, _tick);
                }
            }
        }
    }
}
