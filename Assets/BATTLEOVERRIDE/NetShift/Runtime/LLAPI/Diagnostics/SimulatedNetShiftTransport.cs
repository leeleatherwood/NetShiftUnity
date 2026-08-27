// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics
{
    /// <summary>
    /// A <see cref="NetShiftTransport"/> that applies <see cref="NetworkConditionSimulator"/>
    /// conditions to another one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="NetworkConditionSimulatorTransport"/> already does the simulating and this adds
    /// none of its own — every method here forwards. What it adds is a <i>type</i>: the simulator is
    /// a plain <see cref="ITransport"/>, and several places in the library require a
    /// <see cref="NetShiftTransport"/> specifically, because they are populated from the Inspector
    /// and Unity can only serialize a reference to a <see cref="MonoBehaviour"/>. So a transport
    /// could be simulated, or it could be a multiplex backend, but not both.
    /// </para>
    /// <para>
    /// That gap is exactly where migration needs to be measured. A handoff backend is acquired at
    /// runtime through <c>IHandoffTransportFactory</c> and attached with
    /// <c>MultiplexTransport.AddBackend</c>, both of which take a <see cref="NetShiftTransport"/> —
    /// so before this existed, the one link whose latency and loss decide whether a migration is
    /// seamless was the one link that could not be given any. A handoff verified only over a
    /// zero-latency loopback is not verified.
    /// </para>
    /// <para>
    /// Useful outside the library's own tests for the same reason: a game that wants to see its
    /// migration at 200 ms and 30% loss before shipping needs precisely this.
    /// </para>
    /// </remarks>
    public sealed class SimulatedNetShiftTransport : NetShiftTransport
    {
        private NetworkConditionSimulatorTransport _simulated;
        private NetShiftTransport _inner;

        /// <summary>The wrapped transport, for callers that need to configure it directly.</summary>
        public NetShiftTransport Inner => _inner;

        /// <summary>Packets this link has discarded. 0 after a run means the run met no loss.</summary>
        public int DroppedPacketCount => _simulated?.DroppedPacketCount ?? 0;

        /// <summary>Reliable packets charged a retransmit delay instead of being dropped.</summary>
        public int RetransmittedPacketCount => _simulated?.RetransmittedPacketCount ?? 0;

        /// <summary>
        /// Binds this to the transport it simulates. Must run before any traffic.
        /// </summary>
        /// <param name="inner">The real transport. Not owned — the caller still disposes it.</param>
        /// <param name="conditions">Latency, jitter and loss. Shared instances are fine.</param>
        /// <param name="now">
        /// Clock in seconds, or null for wall-clock. A test driving peers with <c>PlaybackTick</c>
        /// must supply one: hundreds of ticks pass in a few milliseconds of real time, so against a
        /// wall clock a 100 ms latency never elapses and delayed packets sit in the queue forever.
        /// </param>
        /// <param name="rng">
        /// Loss and jitter source, or null for a time-seeded one. Give separate connections separate
        /// streams, so that adding one does not shift which packets survive on another.
        /// </param>
        public void Initialize(
            NetShiftTransport inner,
            NetworkConditionSimulator conditions,
            Func<float> now = null,
            System.Random rng = null)
        {
            if (inner == null) throw new ArgumentNullException(nameof(inner));
            if (inner == this)
            {
                throw new InvalidOperationException(
                    "[SimulatedNetShiftTransport] Cannot simulate itself.");
            }
            _inner = inner;
            _simulated = new NetworkConditionSimulatorTransport(inner, conditions, now, rng);
        }

        private NetworkConditionSimulatorTransport Sim =>
            _simulated ?? throw new InvalidOperationException(
                "[SimulatedNetShiftTransport] Initialize has not been called, so there is nothing to " +
                "simulate. A silently-unsimulated transport would report clean results for a run that " +
                "never applied any conditions.");

        public override bool IsActive => _simulated != null && Sim.IsActive;
        public override string TransportName => _simulated == null ? "Simulated (unbound)" : Sim.TransportName;

        // IsReady is NetShiftTransport's own, so it is asked of the inner transport rather than of
        // the simulator - which does not have the concept.
        public override bool IsReady => _inner == null || _inner.IsReady;

        public override void StartServer() => Sim.StartServer();
        public override void ConnectClient() => Sim.ConnectClient();
        public override void Shutdown() => Sim.Shutdown();
        public override void Poll(List<TransportEvent> events) => Sim.Poll(events);

        public override void Send(uint connectionId, ArraySegment<byte> data, SendMode mode) =>
            Sim.Send(connectionId, data, mode);

        public override void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode) =>
            Sim.SendOwned(connectionId, ownedBuffer, length, mode);

        public override void Broadcast(ArraySegment<byte> data, SendMode mode) => Sim.Broadcast(data, mode);
        public override void Disconnect(uint connectionId) => Sim.Disconnect(connectionId);

        public override float GetRoundTripTime(uint connectionId) => Sim.GetRoundTripTime(connectionId);
        public override float GetPacketLoss(uint connectionId) => Sim.GetPacketLoss(connectionId);

        public override void SetConnectionToken(uint connectionId, object token) =>
            Sim.SetConnectionToken(connectionId, token);

        public override object GetConnectionToken(uint connectionId) => Sim.GetConnectionToken(connectionId);

        public override AssertedIdentity? GetAssertedIdentity(uint connectionId) =>
            Sim.GetAssertedIdentity(connectionId);

        // Forwarded to the INNER transport, not the simulator: the simulator has no native context,
        // and the transport that actually talks to the core is the one underneath.
        public override void BindNativeContext(ulong nativeContext) => _inner?.BindNativeContext(nativeContext);

        public override void Dispose()
        {
            // Disposing a wrapper disposes what it wraps, which is NetworkConditionSimulatorTransport's
            // existing contract rather than a choice made here.
            //
            // Deliberately NOT base.Dispose(): that calls Shutdown(), which forwards to a simulator
            // this has just released. Cleared first so a second Dispose is a no-op instead of a throw
            // out of the Sim accessor.
            var simulated = _simulated;
            _simulated = null;
            _inner = null;
            simulated?.Dispose();
        }
    }
}
