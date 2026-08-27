// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Transport
{

    public struct TransportEvent : IDisposable
    {
        public TransportEventType Type;
        public uint ConnectionId;
        public ArraySegment<byte> Data;
        public object UserToken;

        public TransportEvent(TransportEventType type, uint connectionId, ArraySegment<byte> data = default, object userToken = null)
        {
            Type = type;
            ConnectionId = connectionId;
            Data = data;
            UserToken = userToken;
        }

        public void Dispose()
        {
            if (Data.Array != null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(Data.Array);
                Data = default;
            }
        }

        public static TransportEvent Connected(uint connectionId, object userToken = null)
            => new TransportEvent(TransportEventType.Connected, connectionId, default, userToken);

        public static TransportEvent Disconnected(uint connectionId, object userToken = null)
            => new TransportEvent(TransportEventType.Disconnected, connectionId, default, userToken);

        public static TransportEvent DataReceived(uint connectionId, ArraySegment<byte> data, object userToken = null)
            => new TransportEvent(TransportEventType.DataReceived, connectionId, data, userToken);
    }

    public enum TransportEventType
    {

        Connected,

        Disconnected,

        DataReceived,
    }
}

