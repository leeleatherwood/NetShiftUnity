// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics
{

    public class NetworkConditionSimulatorTransport : ITransport
    {
        private readonly ITransport _innerTransport;
        private readonly NetworkConditionSimulator _simulator;

        private readonly List<DelayedInboundEvent> _inboundQueue = new List<DelayedInboundEvent>();
        private readonly List<DelayedOutboundPacket> _outboundQueue = new List<DelayedOutboundPacket>();

        private readonly List<TransportEvent> _innerEvents = new List<TransportEvent>();

        private struct DelayedInboundEvent
        {
            public float DeliveryTime;
            public TransportEvent Event;
        }

        private struct DelayedOutboundPacket
        {
            public float DeliveryTime;
            public uint ConnectionId;
            public ArraySegment<byte> Data;
            public SendMode Mode;
            public bool IsBroadcast;
        }

        /// <summary>
        /// Source of "now", in seconds. Defaults to wall-clock, which is what a running game wants.
        ///
        /// Injectable because a test driving the peers with PlaybackTick advances hundreds of ticks
        /// in a few milliseconds of real time: against a wall clock, a 100ms simulated latency never
        /// elapses and every delayed packet sits in the queue forever. Handing in a clock the test
        /// advances by one tick per PlaybackTick makes latency and jitter mean what they say.
        /// </summary>
        private readonly Func<float> _now;

        /// <summary>
        /// Per-instance RNG rather than UnityEngine.Random, whose state is global: seeding it for a
        /// reproducible loss pattern would perturb every other system in the process, and any of
        /// them drawing a number would perturb the loss pattern back.
        /// </summary>
        private readonly System.Random _rng;

        public NetworkConditionSimulatorTransport(ITransport innerTransport, NetworkConditionSimulator simulator)
            : this(innerTransport, simulator, null, null)
        {
        }

        /// <param name="now">Clock in seconds; null uses wall-clock time.</param>
        /// <param name="rng">Loss/jitter source; null uses a time-seeded one.</param>
        public NetworkConditionSimulatorTransport(
            ITransport innerTransport,
            NetworkConditionSimulator simulator,
            Func<float> now,
            System.Random rng)
        {
            _innerTransport = innerTransport ?? throw new ArgumentNullException(nameof(innerTransport));
            _simulator = simulator ?? throw new ArgumentNullException(nameof(simulator));
            _now = now ?? (() => Time.realtimeSinceStartup);
            _rng = rng ?? new System.Random();
        }

        /// <summary>Packets discarded outright, and reliable ones charged a retransmit instead.</summary>
        /// <remarks>
        /// Exposed so a test can prove its own conditions were live. A loss scenario is the easiest
        /// thing in this suite to make vacuous: only unreliable traffic is droppable, so a run that
        /// exercises mostly reliable traffic behaves identically at 30% and at 0% and passes either
        /// way. Asserting a non-zero count here is the difference between "survived loss" and
        /// "never met any".
        /// </remarks>
        public int DroppedPacketCount { get; private set; }

        /// <summary>Reliable packets that lost a drop roll and were delayed by a retransmit instead.</summary>
        public int RetransmittedPacketCount { get; private set; }

        /// <summary>Rolls a drop against PacketLossPercent.</summary>
        private bool ShouldDrop() => _rng.NextDouble() * 100.0 < _simulator.PacketLossPercent;

        /// <summary>
        /// Whether a packet that lost its drop roll should be discarded outright.
        ///
        /// Only unreliable traffic is. A SendMode.Reliable packet on the real transport goes out on
        /// a renet reliable channel, which retransmits it - so on the wire it is late, never absent.
        /// Dropping it here modelled a transport NetShift does not have, and it showed up
        /// immediately: the client's Auth is sent exactly once, on a reliable channel, with no
        /// application-level retry, so a simulated drop of that one packet left the handshake unable
        /// to complete at any loss rate above zero. That is a property of this simulator, not of the
        /// library, and asserting on it would have been asserting on a fiction.
        /// </summary>
        private static bool IsDroppable(SendMode mode) => (mode & SendMode.Reliable) == 0;

        /// <summary>
        /// Extra delay standing in for a retransmission round trip, applied to a reliable packet
        /// that lost its drop roll. Approximated as one further latency round trip, which is what a
        /// retransmit costs once the loss is detected.
        /// </summary>
        private float RetransmitDelaySeconds() => (float)((_simulator.LatencyMs * 2.0) / 1000.0);

        /// <summary>Latency plus a jitter draw in [-JitterMs, +JitterMs], never negative.</summary>
        private float NextDelaySeconds()
        {
            double jitter = (_rng.NextDouble() * 2.0 - 1.0) * _simulator.JitterMs;
            float delay = (float)((_simulator.LatencyMs + jitter) / 1000.0);
            return delay < 0f ? 0f : delay;
        }

        public bool IsActive => _innerTransport.IsActive;

        public string TransportName => $"{_innerTransport.TransportName} (Simulated)";

        public void StartServer()
        {
            _innerTransport.StartServer();
        }

        public void ConnectClient()
        {
            _innerTransport.ConnectClient();
        }

        public void Shutdown()
        {
            _inboundQueue.Clear();
            _outboundQueue.Clear();
            _innerTransport.Shutdown();
        }

        public void Disconnect(uint connectionId)
        {
            _innerTransport.Disconnect(connectionId);
        }

        public float GetRoundTripTime(uint connectionId)
        {
            return _innerTransport.GetRoundTripTime(connectionId);
        }

        public float GetPacketLoss(uint connectionId)
        {
            return _innerTransport.GetPacketLoss(connectionId);
        }

        public AssertedIdentity? GetAssertedIdentity(uint connectionId)
        {
            return _innerTransport.GetAssertedIdentity(connectionId);
        }

        public void Poll(List<TransportEvent> events)
        {
            events.Clear();

            float currentTime = _now();
            for (int i = 0; i < _outboundQueue.Count; i++)
            {
                var packet = _outboundQueue[i];
                if (currentTime >= packet.DeliveryTime)
                {
                    if (packet.IsBroadcast)
                    {
                        _innerTransport.Broadcast(packet.Data, packet.Mode);
                    }
                    else
                    {
                        _innerTransport.Send(packet.ConnectionId, packet.Data, packet.Mode);
                    }
                    if (packet.Data.Array != null)
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(packet.Data.Array);
                    }
                    _outboundQueue.RemoveAt(i);
                    i--;
                }
            }

            _innerEvents.Clear();
            _innerTransport.Poll(_innerEvents);

            foreach (var evt in _innerEvents)
            {

                if (evt.Type == TransportEventType.DataReceived && _simulator.ApplyInbound)
                {
                    if (ShouldDrop())
                    {
                        if (evt.Data.Array != null) evt.Dispose();
                        continue;
                    }

                    float delay = NextDelaySeconds();

                    byte[] copiedData = System.Buffers.ArrayPool<byte>.Shared.Rent(evt.Data.Count);
                    Buffer.BlockCopy(evt.Data.Array, evt.Data.Offset, copiedData, 0, evt.Data.Count);
                    int count = evt.Data.Count;
                    
                    if (evt.Data.Array != null) evt.Dispose();

                    _inboundQueue.Add(new DelayedInboundEvent
                    {
                        DeliveryTime = currentTime + delay,
                        Event = TransportEvent.DataReceived(evt.ConnectionId, new ArraySegment<byte>(copiedData, 0, count), evt.UserToken)
                    });
                }
                else
                {

                    events.Add(evt);
                }
            }

            for (int i = 0; i < _inboundQueue.Count; i++)
            {
                var delayedEvt = _inboundQueue[i];
                if (currentTime >= delayedEvt.DeliveryTime)
                {

                    events.Add(delayedEvt.Event);
                    _inboundQueue.RemoveAt(i);
                    i--;
                }
            }
        }
        public void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
        {
            Send(connectionId, new ArraySegment<byte>(ownedBuffer, 0, length), mode);
            System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
        }

        public void Send(uint connectionId, ArraySegment<byte> data, SendMode mode)
        {
            if (!_simulator.ApplyOutbound)
            {
                _innerTransport.Send(connectionId, data, mode);
                return;
            }

            float extraDelay = 0f;
            if (ShouldDrop())
            {
                if (IsDroppable(mode)) { DroppedPacketCount++; return; }
                RetransmittedPacketCount++;
                extraDelay = RetransmitDelaySeconds();
            }

            QueueOutbound(connectionId, data, mode, isBroadcast: false, extraDelay);
        }

        public void Broadcast(ArraySegment<byte> data, SendMode mode)
        {
            if (!_simulator.ApplyOutbound)
            {
                _innerTransport.Broadcast(data, mode);
                return;
            }

            float extraDelay = 0f;
            if (ShouldDrop())
            {
                if (IsDroppable(mode)) { DroppedPacketCount++; return; }
                RetransmittedPacketCount++;
                extraDelay = RetransmitDelaySeconds();
            }

            QueueOutbound(0, data, mode, isBroadcast: true, extraDelay);
        }

        private void QueueOutbound(uint connectionId, ArraySegment<byte> data, SendMode mode, bool isBroadcast, float extraDelay = 0f)
        {
            float delay = NextDelaySeconds() + extraDelay;

            byte[] copiedData = System.Buffers.ArrayPool<byte>.Shared.Rent(data.Count);
            Buffer.BlockCopy(data.Array, data.Offset, copiedData, 0, data.Count);

            _outboundQueue.Add(new DelayedOutboundPacket
            {
                DeliveryTime = _now() + delay,
                ConnectionId = connectionId,
                Data = new ArraySegment<byte>(copiedData, 0, data.Count),
                Mode = mode,
                IsBroadcast = isBroadcast
            });
        }

        public void SetConnectionToken(uint connectionId, object token) => _innerTransport.SetConnectionToken(connectionId, token);
        public object GetConnectionToken(uint connectionId) => _innerTransport.GetConnectionToken(connectionId);

        public void Dispose()
        {
            _innerTransport.Dispose();
        }
    }
}

