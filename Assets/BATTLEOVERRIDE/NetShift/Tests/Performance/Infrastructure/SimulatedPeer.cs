using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using Debug = UnityEngine.Debug;

namespace BATTLEOVERRIDE.NetShift.PerformanceTests
{
    /// <summary>
    /// Lightweight simulated network peer. No MonoBehaviour — benchmark NetShift, not Unity.
    /// Wraps a MemoryTransport client-side endpoint and handles send/receive at the transport level.
    /// Supports sending input data for future input-based benchmarks.
    /// </summary>
    public class SimulatedPeer : IDisposable
    {
        public uint ConnectionId { get; internal set; }
        public MemoryTransport Transport { get; private set; }
        public bool IsConnected { get; private set; }

        private readonly List<TransportEvent> _eventBuffer = new List<TransportEvent>(64);
        private bool _disposed;

        /// <summary>
        /// Bytes received since the last call to Poll().
        /// </summary>
        public long BytesReceivedLastPoll { get; private set; }

        /// <summary>
        /// Message count received since the last call to Poll().
        /// </summary>
        public int MessagesReceivedLastPoll { get; private set; }

        /// <summary>
        /// Total bytes received across all Polls.
        /// </summary>
        public long TotalBytesReceived { get; private set; }

        /// <summary>
        /// Total messages received across all Polls.
        /// </summary>
        public int TotalMessagesReceived { get; private set; }

        /// <summary>
        /// Bytes this peer sent since the last call to Poll(). The harness polls and then acks
        /// within a single tick, so sampling this after the tick gives that tick's upstream cost.
        /// </summary>
        public long BytesSentLastPoll { get; private set; }

        /// <summary>
        /// Total bytes sent.
        /// </summary>
        public long TotalBytesSent { get; private set; }

        /// <summary>
        /// Total messages sent.
        /// </summary>
        public int TotalMessagesSent { get; private set; }

        internal SimulatedPeer(MemoryTransport clientTransport)
        {
            Transport = clientTransport;
        }

        /// <summary>
        /// Polls the transport for incoming data and connection events.
        /// Drains all received data (simulating a client reading snapshots).
        /// </summary>
        public void Poll()
        {
            if (_disposed) return;

            BytesReceivedLastPoll = 0;
            MessagesReceivedLastPoll = 0;
            BytesSentLastPoll = 0;

            Transport.Poll(_eventBuffer);
            for (int i = 0; i < _eventBuffer.Count; i++)
            {
                var evt = _eventBuffer[i];
                switch (evt.Type)
                {
                    case TransportEventType.Connected:
                        IsConnected = true;
                        break;
                    case TransportEventType.Disconnected:
                        IsConnected = false;
                        break;
                    case TransportEventType.DataReceived:
                        if (evt.Data.Array != null)
                        {
                            BytesReceivedLastPoll += evt.Data.Count;
                            MessagesReceivedLastPoll++;
                        }
                        evt.Dispose();
                        break;
                }
            }

            TotalBytesReceived += BytesReceivedLastPoll;
            TotalMessagesReceived += MessagesReceivedLastPoll;
        }

        /// <summary>
        /// Snapshot tick this peer last acknowledged, or 0 if it never has.
        /// </summary>
        public uint LastAckedSnapshotTick { get; private set; }

        // A bare Ack has no payload; it carries its information in the envelope's ack frame, which
        // is what NetShiftServer.HandleAck reads. 16 bytes is comfortably above the 8-byte envelope
        // plus the two varints of the sub-message header.
        private readonly byte[] _ackBuffer = new byte[16];

        /// <summary>
        /// Acknowledges <paramref name="snapshotTick"/>, exactly as an idle NetShiftClient does —
        /// it sends a bare <c>MessageType.Ack</c> on every tick it has no input, specifically so
        /// acknowledgement keeps flowing.
        ///
        /// This is what gives the server a delta baseline. Without it every peer's
        /// <c>LastAcknowledgedSnapshotTick</c> stays 0, <c>peer.base_tick</c> stays 0, and every
        /// snapshot the peer receives is a full keyframe — so a benchmark named for the delta path
        /// would be measuring keyframes end to end.
        /// </summary>
        public void SendSnapshotAck(uint snapshotTick)
        {
            if (_disposed || !IsConnected) return;

            int written = MessageHeader.Write(
                _ackBuffer, 0, MessageType.Ack,
                frame: snapshotTick,
                ackFrame: snapshotTick,
                authorityGeneration: 0,
                payload: default);

            Transport.Send(0, new ArraySegment<byte>(_ackBuffer, 0, written), SendMode.Unreliable);
            BytesSentLastPoll += written;
            TotalBytesSent += written;
            TotalMessagesSent++;
            LastAckedSnapshotTick = snapshotTick;
        }

        /// <summary>
        /// Send raw bytes to the server. Used for input, ACKs, or custom messages.
        /// </summary>
        public void Send(ArraySegment<byte> data, SendMode mode = SendMode.Unreliable)
        {
            if (_disposed || !IsConnected) return;

            Transport.Send(0, data, mode);
            BytesSentLastPoll += data.Count;
            TotalBytesSent += data.Count;
            TotalMessagesSent++;
        }

        /// <summary>
        /// Send a serialized message to the server (convenience wrapper).
        /// </summary>
        public void Send(byte[] data, SendMode mode = SendMode.Unreliable)
        {
            Send(new ArraySegment<byte>(data), mode);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (Transport != null && Transport.gameObject != null)
            {
                UnityEngine.Object.DestroyImmediate(Transport.gameObject);
            }

            Transport = null;
        }
    }
}
