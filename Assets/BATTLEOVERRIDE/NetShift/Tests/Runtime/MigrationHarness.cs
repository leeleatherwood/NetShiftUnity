// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// A real host and N real clients, wired through <see cref="MemoryTransport"/> under
    /// <see cref="NetworkConditionSimulatorTransport"/>, with a host that can actually be killed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Built because migration cannot be tested with synthetic datagrams the way the fence and the
    /// transfer primitive could. The questions from here on — does a client notice the host is gone,
    /// does it reach the successor, is there a visible gap — are about two peers interacting over
    /// time under adverse conditions, and a harness is the only honest way to ask them.
    /// </para>
    /// <para>
    /// <b>The kill has to be real.</b> A test that "kills" a host which was never alive, or whose
    /// kill silently no-ops, passes exactly like one that works — see
    /// <c>MigrationHarnessGuardTests.TheHarnessCanActuallyKillAHost</c>, which exists solely to
    /// prove this class does what it claims before anything relies on it.
    /// </para>
    /// </remarks>
    internal sealed class MigrationHarness : IDisposable
    {
        /// <summary>60 Hz, matching the simulator fixtures elsewhere in this assembly.</summary>
        public const float TickSeconds = 1f / 60f;

        private readonly List<GameObject> _owned = new List<GameObject>();
        private readonly List<MemoryTransport> _memoryTransports = new List<MemoryTransport>();
        private float _now;

        public NetShiftServer Host { get; private set; }
        public MemoryTransport HostInner { get; private set; }

        /// <summary>Every client, in the order they were added.</summary>
        public List<NetShiftClient> Clients { get; } = new List<NetShiftClient>();

        /// <summary>
        /// Shared network conditions. Off by default so a scenario that forgets to configure it runs
        /// clean rather than mysteriously flaky.
        /// </summary>
        public NetworkConditionSimulator Conditions { get; private set; }

        /// <summary>False once <see cref="KillHost"/> has run.</summary>
        public bool HostIsAlive { get; private set; } = true;

        public MigrationHarness(float latencyMs = 0f, float lossPercent = 0f, float jitterMs = 0f, int seed = 1)
        {
            var simulatorGo = NewGameObject("MigrationSimulator");
            Conditions = simulatorGo.AddComponent<NetworkConditionSimulator>();
            Conditions.IsEnabled = latencyMs > 0f || lossPercent > 0f || jitterMs > 0f;
            Conditions.LatencyMs = latencyMs;
            Conditions.PacketLossPercent = lossPercent;
            Conditions.JitterMs = jitterMs;

            // Applied once per packet on send, matching NetworkConditionScenarioTests: wrapping both
            // peers and applying inbound as well would roll loss twice and double the latency, and
            // an inbound TransportEvent carries no SendMode so it cannot tell reliable from
            // unreliable and would drop traffic that would really have been retransmitted.
            Conditions.ApplyOutbound = true;
            Conditions.ApplyInbound = false;

            _seed = seed;
            _latencyMs = latencyMs;
        }

        private readonly int _seed;
        private readonly float _latencyMs;
        private int _clientSeedOffset;

        /// <summary>Starts the host. Call before <see cref="AddClient"/>.</summary>
        /// <param name="heartbeatTicks">
        /// Authority heartbeat cadence. Off by default in production; a scenario exercising
        /// <i>silence-based</i> host-loss detection must enable it, because MemoryTransport reports
        /// no timeout of its own and a settled world is otherwise legitimately silent.
        /// </param>
        public NetShiftServer StartHost(NetShiftServerConfig config = null, int heartbeatTicks = 0)
        {
            config ??= new NetShiftServerConfig { EdgeFilter = null };
            config.AuthorityHeartbeatTicks = heartbeatTicks;
            var go = NewGameObject("MigrationHost");
            Host = go.AddComponent<NetShiftServer>();

            HostInner = NewMemoryTransport("HostTransport", isServer: true);
            HostInner.SimulatedRoundTripTime = (_latencyMs * 2f) / 1000f;

            var transport = new NetworkConditionSimulatorTransport(
                HostInner, Conditions, () => _now, new System.Random(_seed));

            Host.Initialize(transport, config);
            Host.StartServer();
            return Host;
        }

        /// <summary>Connects and authenticates one client, failing the test if it never arrives.</summary>
        public NetShiftClient AddClient(ulong playerId)
        {
            Assert.IsNotNull(Host, "StartHost must run before AddClient.");

            var go = NewGameObject($"MigrationClient{playerId}");
            var client = go.AddComponent<NetShiftClient>();

            var inner = NewMemoryTransport($"ClientTransport{playerId}", isServer: false);
            inner.SetRemote(HostInner);
            inner.SimulatedRoundTripTime = (_latencyMs * 2f) / 1000f;

            // A distinct RNG stream per client, so loss on one connection does not shift which
            // packets survive on another - otherwise adding a client silently changes an existing
            // client's scenario.
            var transport = new NetworkConditionSimulatorTransport(
                inner, Conditions, () => _now, new System.Random(_seed + 7919 * (++_clientSeedOffset)));

            client.Initialize(transport, new NetShiftClientConfig { EdgeFilter = null, PlayerId = playerId });
            client.ConnectToServer();
            Clients.Add(client);

            Pump(60);
            Assert.IsTrue(client.IsAuthenticated,
                $"client {playerId} never authenticated - the scenario never started, so anything " +
                "it goes on to assert would be vacuous");
            return client;
        }

        /// <summary>
        /// Connects a client whose transport is a <see cref="MultiplexTransport"/> over the host,
        /// so it can hold a second authority during a handoff.
        /// </summary>
        /// <remarks>
        /// The plain <see cref="AddClient"/> path uses a bare transport, which is what an ordinary
        /// client has and is enough for everything that does not migrate. Holding two authorities at
        /// once needs the multiplexer, because its connection ids carry the backend index — the only
        /// thing that distinguishes the old authority's traffic from the new one's.
        /// <para>
        /// Network conditions are deliberately NOT applied to this client: the simulator wraps a
        /// single inner transport, and a multiplex client acquires further backends during the
        /// handoff that it could not have wrapped in advance. A conditioned migration scenario would
        /// need per-backend simulators, which is a harness change worth making when a test actually
        /// needs it rather than speculatively.
        /// </para>
        /// </remarks>
        public NetShiftClient AddClientThroughMultiplex(ulong playerId, MultiplexTransport multiplex)
        {
            Assert.IsNotNull(Host, "StartHost must run before AddClientThroughMultiplex.");

            var go = NewGameObject($"MigrationMultiplexClient{playerId}");
            var client = go.AddComponent<NetShiftClient>();

            var inner = NewMemoryTransport($"ClientTransport{playerId}", isServer: false);
            inner.SetRemote(HostInner);
            inner.SimulatedRoundTripTime = (_latencyMs * 2f) / 1000f;

            multiplex.SetConfigs(new[] { new MultiplexedTransportConfig { Transport = inner } });

            client.Initialize(multiplex, new NetShiftClientConfig { EdgeFilter = null, PlayerId = playerId });

            // ConnectToServer, not multiplex.ConnectClient(0) directly: the client's own connect
            // path wires its frame handler and starts it running, and reaching past it leaves a
            // transport that is connected to a client that never began. With exactly one backend
            // configured at this point, the parameterless overload resolves to index 0 anyway.
            client.ConnectToServer();
            Clients.Add(client);

            Pump(60);
            Assert.IsTrue(client.IsAuthenticated,
                $"multiplex client {playerId} never authenticated - the scenario never started");
            return client;
        }

        /// <summary>Advances the host, every client, and the simulated clock.</summary>
        public void Pump(int ticks)
        {
            for (int i = 0; i < ticks; i++)
            {
                _now += TickSeconds;
                if (HostIsAlive && Host != null) Host.PlaybackTick();
                for (int c = 0; c < Clients.Count; c++)
                {
                    if (Clients[c] != null) Clients[c].PlaybackTick();
                }
            }
        }

        /// <summary>
        /// Kills the host the way a crash or an unplugged cable does: it stops ticking and its
        /// transport stops carrying traffic in either direction.
        /// </summary>
        /// <remarks>
        /// Deliberately not <c>Host.Shutdown()</c>. A graceful shutdown is a different scenario -
        /// it is the authority saying goodbye, which is the graceful-migration trigger and would let
        /// it send a Handoff on the way out. A death is exactly the case where nothing is said,
        /// which is why clients must already hold the succession list.
        /// </remarks>
        public void KillHost()
        {
            Assert.IsTrue(HostIsAlive, "the host was already dead - killing it twice proves nothing");
            HostIsAlive = false;
            HostInner.Shutdown();
        }

        /// <summary>
        /// Total bytes the host has received from its clients. The primary witness that a session is
        /// genuinely live.
        /// </summary>
        /// <remarks>
        /// <b>Client-to-host, not the reverse, and that is not arbitrary.</b> An idle world produces
        /// no host-to-client traffic at all — the broadcaster skips snapshots with no records, so a
        /// session with no entities is legitimately silent in that direction and measuring it would
        /// report a healthy session as dead. Clients, by contrast, ack and ping every tick while
        /// authenticated, so this direction carries traffic whenever the session is alive
        /// regardless of what the world is doing.
        /// </remarks>
        public long HostBytesReceived() => Host != null ? Host.Stats.TotalBytesReceived : 0;

        /// <summary>Total bytes every client has received. Only meaningful once the world is non-empty.</summary>
        public long TotalClientBytesReceived()
        {
            long total = 0;
            foreach (var client in Clients)
            {
                if (client != null) total += client.Stats.TotalBytesReceived;
            }
            return total;
        }

        private GameObject NewGameObject(string name)
        {
            var go = new GameObject(name);
            _owned.Add(go);
            return go;
        }

        private MemoryTransport NewMemoryTransport(string name, bool isServer)
        {
            var go = NewGameObject(name);
            var transport = go.AddComponent<MemoryTransport>();
            if (isServer) transport.StartServer();
            _memoryTransports.Add(transport);
            return transport;
        }

        public void Dispose()
        {
            foreach (var client in Clients)
            {
                if (client != null) client.Shutdown();
            }
            if (Host != null) Host.Shutdown();

            for (int i = _owned.Count - 1; i >= 0; i--)
            {
                if (_owned[i] != null) GameObject.DestroyImmediate(_owned[i]);
            }
            _owned.Clear();
        }
    }
}
