// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Transport
{

    public class MemoryTransport : NetShiftTransport
    {
        private MemoryTransport remote;
        private bool isServer;
        private bool isActive;
        private uint nextConnectionId = 1;

        private readonly Queue<TransportEvent> pendingEvents = new Queue<TransportEvent>();
        private readonly Dictionary<uint, MemoryTransport> connections = new Dictionary<uint, MemoryTransport>();
        private readonly Dictionary<uint, object> connectionTokens = new Dictionary<uint, object>();

        private uint remoteConnectionId;

        public override bool IsActive => isActive;
        public override string TransportName => "Memory (Loopback)";

        public static (MemoryTransport server, MemoryTransport client) CreatePair()
        {
            var serverGo = new UnityEngine.GameObject("MemoryTransport_Server");
            var server = serverGo.AddComponent<MemoryTransport>();
            server.isServer = true;

            var clientGo = new UnityEngine.GameObject("MemoryTransport_Client");
            var client = clientGo.AddComponent<MemoryTransport>();
            client.isServer = false;

            return (server, client);
        }

        public override void StartServer()
        {
            isServer = true;
            isActive = true;
        }

        public override void ConnectClient()
        {
            if (remote == null)
                throw new InvalidOperationException("MemoryTransport: call CreatePair() and assign the remote before connecting.");

            isActive = true;

            var clientConnId = remote.AcceptConnection(this);
            remoteConnectionId = clientConnId;

            pendingEvents.Enqueue(TransportEvent.Connected(0));
        }

        private uint AcceptConnection(MemoryTransport clientTransport)
        {
            var connId = nextConnectionId++;
            connections[connId] = clientTransport;
            clientTransport.remote = this;
            pendingEvents.Enqueue(TransportEvent.Connected(connId));
            return connId;
        }

        public void SetRemote(MemoryTransport remoteTransport)
        {
            remote = remoteTransport;
        }

        public override void Poll(List<TransportEvent> events)
        {
            events.Clear();
            while (pendingEvents.Count > 0)
            {
                events.Add(pendingEvents.Dequeue());
            }
        }

        public override void Send(uint connectionId, ArraySegment<byte> data, SendMode mode)
        {
            if (!isActive) return;

            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(data.Count);
            unsafe
            {
                fixed (byte* src = &data.Array[data.Offset])
                fixed (byte* dst = buffer)
                {
                    System.Buffer.MemoryCopy(src, dst, buffer.Length, data.Count);
                }
            }
            var segment = new ArraySegment<byte>(buffer, 0, data.Count);

            if (isServer)
            {
                if (connections.TryGetValue(connectionId, out var target))
                {
                    target.pendingEvents.Enqueue(TransportEvent.DataReceived(0, segment, null));
                }
            }
            else
            {
                remote.pendingEvents.Enqueue(TransportEvent.DataReceived(remoteConnectionId, segment, null));
            }
        }

        public override void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
        {
            if (!isActive)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
                return;
            }

            // Zero-copy: the caller rented from ArrayPool, and the receiver's
            // TransportEvent.Dispose() will return it. No copy needed.
            var segment = new ArraySegment<byte>(ownedBuffer, 0, length);

            if (isServer)
            {
                if (connections.TryGetValue(connectionId, out var target))
                {
                    target.pendingEvents.Enqueue(TransportEvent.DataReceived(0, segment, null));
                }
                else
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
                }
            }
            else
            {
                remote.pendingEvents.Enqueue(TransportEvent.DataReceived(remoteConnectionId, segment, null));
            }
        }

        public override void Broadcast(ArraySegment<byte> data, SendMode mode)
        {
            if (!isActive || connections.Count == 0) return;

            foreach (var connId in connections.Keys)
            {
                Send(connId, data, mode);
            }
        }

        public override void Disconnect(uint connectionId)
        {
            if (connections.TryGetValue(connectionId, out var target))
            {
                connections.Remove(connectionId);
                connectionTokens.TryGetValue(connectionId, out object token);
                connectionTokens.Remove(connectionId);
                target.pendingEvents.Enqueue(TransportEvent.Disconnected(0));
                pendingEvents.Enqueue(TransportEvent.Disconnected(connectionId, token));
            }
        }

        /// <summary>
        /// Test-only hook: MemoryTransport is a loopback with no real network delay, so
        /// GetRoundTripTime always returns this value (default 0, in SECONDS per the
        /// ITransport contract) rather than measuring anything. Tests that need to
        /// exercise RTT-dependent server logic (e.g. the anti-lag-switch rewind clamp)
        /// set this directly, since there is no real transport delay to derive it from.
        /// </summary>
        public float SimulatedRoundTripTime = 0f;

        public override float GetRoundTripTime(uint connectionId) => SimulatedRoundTripTime;
        public override float GetPacketLoss(uint connectionId) => 0f;

        public override void Shutdown()
        {
            if (!isActive) return;
            isActive = false;

            if (isServer)
            {
                foreach (var kvp in connections)
                {
                    kvp.Value.pendingEvents.Enqueue(TransportEvent.Disconnected(0));
                }
                connections.Clear();
                connectionTokens.Clear();
            }
            else
            {
                remote?.Disconnect(remoteConnectionId);
            }

            while (pendingEvents.Count > 0)
            {
                var evt = pendingEvents.Dequeue();
                evt.Dispose();
            }
        }

        public override void Dispose()
        {
            Shutdown();
        }

        public override void SetConnectionToken(uint connectionId, object token)
        {
            connectionTokens[connectionId] = token;
        }

        public override object GetConnectionToken(uint connectionId)
        {
            connectionTokens.TryGetValue(connectionId, out object token);
            return token;
        }
    }
}
