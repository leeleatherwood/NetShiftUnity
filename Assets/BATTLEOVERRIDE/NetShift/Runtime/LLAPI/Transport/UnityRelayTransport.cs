// [NetShift LLAPI]

#if UNITY_TRANSPORT
using BATTLEOVERRIDE;
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Networking.Transport;
using Unity.Networking.Transport.Relay;
using Unity.Networking.Transport.Utilities;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System.Buffers;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Transport
{
    /// <summary>
    /// A Zero-Allocation Transport implementation utilizing Unity's official Transport Package (UTP) and Unity Relay.
    /// </summary>
    public class UnityRelayTransport : NetShiftTransport, IAddressableTransport
    {
        private NetworkDriver m_Driver;
        private NativeList<NetworkConnection> m_Connections;
        private object[] m_ConnectionTokens;

        // NetShift's own wire-visible connection ids, parallel to m_Connections/m_ConnectionTokens
        // by index - see the comment in InitializeDriver for why this exists instead of reading
        // NetworkConnection.InternalId.
        private uint[] m_ConnectionIds;
        private uint m_NextConnectionId = 1;

        // Track indices of disconnected connections for O(1) cleanup
        private NativeList<int> m_StaleConnections;

        /// <summary>
        /// Self-contained RTT tracker for this transport's own ping/pong (header bytes 1/2 in
        /// Poll()). The shared managed RttMonitor this file used to depend on was deleted when RTT
        /// tracking for the other transports moved into the Rust core (NetShiftCore/src/timing) -
        /// nothing else needed it afterwards, so it lives here now rather than being resurrected as
        /// a shared internal type.
        ///
        /// Sequence-gated the same way the deleted class was: a Pong is only accepted as an RTT
        /// sample if its sequence matches the single outstanding Ping this tracker sent, which is
        /// what makes an unsolicited or replayed Pong unable to inject an arbitrary RTT sample.
        /// </summary>
        private sealed class ConnectionRttTracker
        {
            private readonly Dictionary<int, float> m_RoundTripTimes = new Dictionary<int, float>();
            private readonly Dictionary<int, float> m_LastPingTimes = new Dictionary<int, float>();
            private readonly Dictionary<int, (uint Sequence, float SentAt)> m_Outstanding = new Dictionary<int, (uint, float)>();
            private uint m_NextSequence = 1;

            private const float PingIntervalSeconds = 1.0f;
            private const float MinSampleSeconds = 0.001f;
            private const float MaxSampleSeconds = 5.0f;

            public void Clear()
            {
                m_RoundTripTimes.Clear();
                m_LastPingTimes.Clear();
                m_Outstanding.Clear();
            }

            public void RemoveConnection(int connectionId)
            {
                m_RoundTripTimes.Remove(connectionId);
                m_LastPingTimes.Remove(connectionId);
                m_Outstanding.Remove(connectionId);
            }

            public void SetDefaultRtt(int connectionId)
            {
                m_RoundTripTimes[connectionId] = 0.05f;
            }

            public float GetRoundTripTime(uint connectionId)
            {
                return m_RoundTripTimes.TryGetValue((int)connectionId, out float rtt) ? rtt : 0.1f;
            }

            public bool ShouldSendPing(int connectionId, float currentTime)
            {
                return !m_LastPingTimes.TryGetValue(connectionId, out float lastPing) || currentTime - lastPing > PingIntervalSeconds;
            }

            /// <summary>Allocates and records the one outstanding ping sequence this connection may answer with.</summary>
            public uint RecordPingSent(int connectionId, float currentTime)
            {
                m_LastPingTimes[connectionId] = currentTime;
                uint sequence = m_NextSequence++;
                m_Outstanding[connectionId] = (sequence, currentTime);
                return sequence;
            }

            /// <summary>
            /// Records an RTT sample from a received Pong, but only if its sequence matches the
            /// single outstanding Ping - otherwise a forged or replayed Pong is silently ignored.
            /// </summary>
            public void RecordPongReceived(int connectionId, uint sequence, float currentTime)
            {
                if (!m_Outstanding.TryGetValue(connectionId, out var outstanding) || outstanding.Sequence != sequence)
                {
                    return;
                }
                m_Outstanding.Remove(connectionId);

                float sample = Mathf.Clamp(currentTime - outstanding.SentAt, MinSampleSeconds, MaxSampleSeconds);
                m_RoundTripTimes[connectionId] = m_RoundTripTimes.TryGetValue(connectionId, out float existing) && existing > 0f
                    ? Mathf.Lerp(existing, sample, 0.25f)
                    : sample;
            }
        }

        private readonly ConnectionRttTracker m_RttMonitor = new ConnectionRttTracker();

        // --- Magic Numbers ---
        // 1000: Chosen to safely avoid typical 1400 byte UDP MTU limits. 
        // This accounts for UTP headers, Relay wrapper headers, and IPv6 overhead,
        // preventing large Unreliable packets (like State Snapshots) from being silently dropped.
        private const int MTU_SAFE_THRESHOLD = 1000;
        private long sendAttempts, sendBytes, sendBeginFailures, sendEndFailures, largeUnreliable;
        private int lastSendFailure;
        private long reliableDeferred, reliableRetried, reliableClosedDiscards, reliableHardFailures;
        private int reliablePeakPending;
        public string DescribeSendResults() => $"attempts={sendAttempts} bytes={sendBytes} beginFailures={sendBeginFailures} endFailures={sendEndFailures} lastError={lastSendFailure} largeUnreliable={largeUnreliable} reliableDeferred={reliableDeferred} reliableRetried={reliableRetried} reliablePeakPending={reliablePeakPending} reliableClosedDiscards={reliableClosedDiscards} reliableHardFailures={reliableHardFailures} clientAcceptRecoveries={m_ClientAcceptRecoveries} clientInboundRejected={m_ClientInboundRejected}";

        // Reliable backpressure. UTP refuses a reliable payload with NetworkSendQueueFull (-5) when its driver send
        // queue (BeginSend) or the ReliableSequenced window (EndSend; default 32 packets) is full. That payload is not
        // lost to the caller: a pooled copy waits here, per connection, and every later reliable send to that connection
        // queues behind it so the reliable order is the call order. Poll retries after the driver update has processed
        // acknowledgements. Once UTP accepts a payload, its own reliable stage owns resending; the copy is released
        // at once. A fragmented payload refused part-way is retried whole: the receiver's fragmentation stage drops
        // the incomplete prefix when the retried First fragment arrives.
        // The backlog is bounded by an explicit hard failure (the connection is closed and reported Disconnected),
        // never by evicting or skipping a payload. Any other send error on a connected handle fails the same way.
        private const int MaxPendingReliableMessages = 4096;
        private const long MaxPendingReliableBytes = 8L * 1024 * 1024;
        private const int SendQueueFull = -5; // Error.StatusCode.NetworkSendQueueFull
        private sealed class PendingReliable
        {
            internal readonly Queue<(byte[] Buffer, int Count)> Payloads = new Queue<(byte[] Buffer, int Count)>();
            internal long Bytes;
        }
        private readonly Dictionary<uint, PendingReliable> m_PendingReliable = new Dictionary<uint, PendingReliable>();
        private enum ReliableAttempt { Accepted, Wait, Closed, Failed }

        private void ObserveLargeUnreliable(int count)
        {
            if (count <= MTU_SAFE_THRESHOLD) return;
            if (++largeUnreliable == 1)
                LogShift.LogWarning($"[UnityRelayTransport] Unreliable packet exceeds advisory {MTU_SAFE_THRESHOLD}-byte threshold ({count} bytes). This does not establish a dropped packet; send results and cumulative count are in NetShiftTiming diagnostics.");
        }
        


        private NetworkPipeline m_ReliablePipeline;
        private NetworkPipeline m_UnreliablePipeline;

        private RelayServerData m_RelayServerData;
        private bool m_HasRelayData = false;

        private bool m_ClientConnected;
        private int m_ClientAcceptRecoveries, m_ClientInboundRejected;
        private bool m_IsServer;
        private bool m_IsActive;

        [Header("Direct Connection Fallback")]
        public string Address = "127.0.0.1";
        public ushort Port = 7777;

        private readonly List<TransportEvent> pendingEvents = new List<TransportEvent>();

        // Set once Poll observes Relay's terminal AllocationInvalid status. The allocation is gone
        // service-side, so nothing may update or send through this driver again before Shutdown.
        private bool m_AllocationInvalid;

        // Test seam, assigned by reflection: replaces the driver's Relay status so a loopback fixture
        // can drive Poll's terminal branch without a live allocation. Shutdown clears it.
        private Func<RelayConnectionStatus> m_RelayStatusOverride;

        public override bool IsActive => m_IsActive;
        // A listening host may lose its allocation before accepting any handle, so no
        // Disconnected event exists to notify the session. Read this after Poll returns.
        public bool AllocationInvalid => m_AllocationInvalid;
        public override string TransportName => m_HasRelayData ? "Unity Relay (UTP)" : "Unity Transport (UTP)";

        public void SetRelayServerData(RelayServerData relayData)
        {
            m_RelayServerData = relayData;
            m_HasRelayData = true;
        }

        public override void StartServer()
        {
            if (m_IsActive) return;

            InitializeDriver();

            if (m_HasRelayData)
            {
                if (m_Driver.Bind(NetworkEndpoint.AnyIpv4) != 0)
                    LogShift.LogError("Failed to bind UTP Driver for Relay.");
                else if (m_Driver.Listen() != 0)
                    LogShift.LogError("Failed to listen on UTP Driver for Relay.");
                else
                    m_IsActive = true;
            }
            else
            {
                var endpoint = NetworkEndpoint.AnyIpv4.WithPort(Port);
                if (m_Driver.Bind(endpoint) != 0)
                    LogShift.LogError($"Failed to bind UTP Driver to port {Port}.");
                else if (m_Driver.Listen() != 0)
                    LogShift.LogError($"Failed to listen on UTP Driver on port {Port}.");
                else
                    m_IsActive = true;
            }

            m_IsServer = true;
        }

        public override void ConnectClient()
        {
            if (m_IsActive) return;

            InitializeDriver();

            if (m_HasRelayData)
            {
                if (m_Driver.Bind(NetworkEndpoint.AnyIpv4) != 0)
                    LogShift.LogError("Failed to bind UTP Client Driver for Relay.");
                else if (m_Driver.Listen() != 0)
                    LogShift.LogError("Failed to initialize UTP client connection acceptance.");
                else
                {
                    var conn = m_Driver.Connect();
                    if (conn.IsCreated)
                    {
                        AddConnection(conn, isClientLink: true);
                    }
                    m_IsActive = true;
                }
            }
            else
            {
                var endpoint = NetworkEndpoint.Parse(Address, Port);
                if (m_Driver.Bind(NetworkEndpoint.AnyIpv4) != 0)
                    LogShift.LogError("Failed to bind UTP Client Driver.");
                else if (m_Driver.Listen() != 0)
                    LogShift.LogError("Failed to initialize UTP client connection acceptance.");
                else
                {
                    var conn = m_Driver.Connect(endpoint);
                    if (conn.IsCreated)
                    {
                        AddConnection(conn, isClientLink: true);
                    }
                    m_IsActive = true;
                }
            }

            m_IsServer = false;
        }

        private void InitializeDriver()
        {
            m_ClientConnected = false;
            m_ClientAcceptRecoveries = m_ClientInboundRejected = 0;
            var settings = new NetworkSettings();
            try
            {
                // Reliable general messages can exceed UTP's default 4 KiB. Cover NetShift's
                // 16 KiB general-message limit plus the datagram envelope.
                settings.WithFragmentationStageParameters(payloadCapacity: 32 * 1024);
                // A joiner loading a large map can stall its main thread past UTP's default 30 s silence
                // limit, which dropped it mid-load. NetShift's own silence limits still bound a genuinely
                // dead peer: TimeoutTicks on the server, AuthorityTimeoutTicks on the client.
                settings.WithNetworkConfigParameters(disconnectTimeoutMS: 90000);
                if (m_HasRelayData) settings.WithRelayParameters(ref m_RelayServerData);
                m_Driver = NetworkDriver.Create(settings);
            }
            finally { settings.Dispose(); }

            m_ReliablePipeline = m_Driver.CreatePipeline(typeof(FragmentationPipelineStage), typeof(ReliableSequencedPipelineStage));
            m_UnreliablePipeline = NetworkPipeline.Null;

            m_Connections = new NativeList<NetworkConnection>(16, Allocator.Persistent);
            m_ConnectionTokens = new object[16];
            // Own connection-id source: NetworkConnection.InternalId is `internal` to
            // Unity.Networking.Transport in this UTP version, not public, so this transport can no
            // longer read UTP's own slot index as the wire-visible connectionId. Parallel array to
            // m_ConnectionTokens/m_Connections, same swap-back convention in CleanUpStaleConnections.
            m_ConnectionIds = new uint[16];
            m_StaleConnections = new NativeList<int>(16, Allocator.Persistent);
        }

        public override void Shutdown()
        {
            m_IsActive = false;
            // A failed Bind/Listen still owns a driver and persistent lists.
            // Also flush disconnects before disposing a healthy session, so a
            // remote client need not wait for the transport's timeout on rehost.
            if (m_Driver.IsCreated)
            {
                // An invalid Relay allocation has no remote left to flush disconnects to.
                if (!m_AllocationInvalid)
                {
                    if (m_Connections.IsCreated)
                        for (int i = 0; i < m_Connections.Length; i++)
                            if (m_Connections[i].IsCreated) m_Driver.Disconnect(m_Connections[i]);
                    m_Driver.ScheduleUpdate().Complete();
                }
                m_Driver.Dispose();
            }
            
            if (m_Connections.IsCreated) m_Connections.Dispose();
            if (m_StaleConnections.IsCreated) m_StaleConnections.Dispose();
                
            for (int i = 0; i < pendingEvents.Count; i++)
            {
                pendingEvents[i].Dispose();
            }
            pendingEvents.Clear();
            ReleaseAllPendingReliable();
            m_RttMonitor.Clear();
            m_ConnectionTokens = null;
            m_ConnectionIds = null;
            m_NextConnectionId = 1;
            m_HasRelayData = false;
            m_AllocationInvalid = false;
            m_RelayStatusOverride = null;
        }

        public override void Poll(List<TransportEvent> events)
        {
            events.Clear();
            if (!m_IsActive) return;

            m_Driver.ScheduleUpdate().Complete();

            // Relay reports a timed-out or missing allocation as AllocationInvalid. UTP raised no
            // Disconnect for over a minute afterwards while the server re-kicked the same connection every tick.
            // NotEstablished (still binding) is not terminal and stays on the ordinary path.
            if (IsRelayAllocationInvalid())
            {
                EndInvalidAllocation(events);
                return;
            }

            // Each endpoint measures its own RTT. Server snapshot retries must
            // not use the initial 50ms default forever on a real Relay link.
            for (int i = 0; i < m_Connections.Length; i++)
            {
                if (!m_Connections[i].IsCreated) continue;
                int connectionId = (int)m_ConnectionIds[i];
                float time = Time.realtimeSinceStartup;
                if (m_RttMonitor.ShouldSendPing(connectionId, time))
                {
                    uint sequence = m_RttMonitor.RecordPingSent(connectionId, time);
                    if (m_Driver.BeginSend(m_UnreliablePipeline, m_Connections[i], out var writer) == 0)
                    {
                        writer.WriteByte(1); // 1 = Ping Request
                        writer.WriteUInt(sequence);
                        m_Driver.EndSend(writer);
                    }
                }
            }

            // UTP 2.6 can finish our outgoing handle as "incoming" when MTU/data
            // overtakes ConnectionAccept: SimpleConnectionLayer has not set IsLocal.
            // Client Listen prevents the driver's pre-Poll auto-disconnect; drain
            // that exact handle here, before data and before another driver update
            // can reinitialize its reliable pipeline. No new inbound peer is admitted.
            NetworkConnection accepted;
            while ((accepted = m_Driver.Accept()) != default)
            {
                if (m_IsServer)
                {
                    uint newId = AddConnection(accepted);
                    pendingEvents.Add(TransportEvent.Connected(newId));
                }
                else if (m_Connections.Length == 1 && accepted == m_Connections[0] &&
                    (m_HasRelayData || m_Driver.GetRemoteEndpoint(accepted) == NetworkEndpoint.Parse(Address, Port)))
                {
                    if (!m_ClientConnected)
                    {
                        m_ClientAcceptRecoveries++;
                        m_ClientConnected = true;
                        pendingEvents.Add(TransportEvent.Connected(m_ConnectionIds[0], m_ConnectionTokens[0]));
                    }
                }
                else
                {
                    m_ClientInboundRejected++;
                    m_Driver.Disconnect(accepted);
                }
            }

            for (int i = 0; i < m_Connections.Length; i++)
            {
                if (!m_Connections[i].IsCreated) continue;

                NetworkEvent.Type cmd;
                while ((cmd = m_Driver.PopEventForConnection(m_Connections[i], out DataStreamReader stream)) != NetworkEvent.Type.Empty)
                {
                    uint connId = m_ConnectionIds[i];

                    if (cmd == NetworkEvent.Type.Connect)
                    {
                        if (!m_IsServer)
                        {
                            if (m_ClientConnected) continue;
                            m_ClientConnected = true;
                        }
                        m_RttMonitor.SetDefaultRtt((int)connId);
                        pendingEvents.Add(TransportEvent.Connected(connId, m_ConnectionTokens[i]));
                    }
                    else if (cmd == NetworkEvent.Type.Data)
                    {
                        byte header = stream.ReadByte();

                        if (header == 0) // 0 = User Data
                        {
                            int size = stream.Length - 1; 
                            byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
                            
                            unsafe
                            {
                                fixed (byte* ptr = buffer)
                                {
                                    stream.ReadBytes(new Span<byte>(ptr, size));
                                }
                            }

                            pendingEvents.Add(TransportEvent.DataReceived(connId, new ArraySegment<byte>(buffer, 0, size), m_ConnectionTokens[i]));
                        }
                        else if (header == 1) // 1 = Ping Request
                        {
                            uint sequence = stream.ReadUInt();

                            if (m_Driver.BeginSend(m_UnreliablePipeline, m_Connections[i], out var writer) == 0)
                            {
                                writer.WriteByte(2); // 2 = Pong Response
                                writer.WriteUInt(sequence);
                                m_Driver.EndSend(writer);
                            }
                        }
                        else if (header == 2) // 2 = Pong Response
                        {
                            uint sequence = stream.ReadUInt();
                            m_RttMonitor.RecordPongReceived((int)connId, sequence, Time.realtimeSinceStartup);
                        }
                    }
                    else if (cmd == NetworkEvent.Type.Disconnect)
                    {
                        ReleasePendingReliable(connId);
                        m_RttMonitor.RemoveConnection((int)connId);
                        pendingEvents.Add(TransportEvent.Disconnected(connId, m_ConnectionTokens[i]));
                        m_StaleConnections.Add(i); 
                        m_Connections[i] = default; 
                        m_ConnectionTokens[i] = null;
                        break;
                    }
                }
            }

            // This update processed acknowledgements; resume each connection's deferred reliable payloads in order.
            RetryPendingReliable();

            CleanUpStaleConnections();

            events.AddRange(pendingEvents);
            pendingEvents.Clear();
        }

        private bool IsRelayAllocationInvalid()
        {
            if (m_RelayStatusOverride != null) return m_RelayStatusOverride() == RelayConnectionStatus.AllocationInvalid;
            // A direct driver has no Relay layer to ask.
            return m_HasRelayData && m_Driver.GetRelayConnectionStatus() == RelayConnectionStatus.AllocationInvalid;
        }

        /// <summary>
        /// Surfaces a terminal Relay allocation loss exactly once: every live handle is reported through
        /// the ordinary Disconnected event with its own id and token, as the Disconnect branch in Poll
        /// does, and the transport goes inactive so later Poll/Send/Broadcast/Disconnect calls never touch
        /// the invalid driver. Undelivered driver events (including data) are discarded with the driver;
        /// no pooled payload is rented for them. The driver and lists remain owned by Shutdown.
        /// </summary>
        private void EndInvalidAllocation(List<TransportEvent> events)
        {
            m_IsActive = false;
            m_AllocationInvalid = true;
            // Retained events have not transferred to a caller. Release any pooled
            // payload and discard stale gameplay before publishing terminal notices.
            int reported = 0;
            for (int i = 0; i < pendingEvents.Count; i++)
            {
                if (pendingEvents[i].Type == TransportEventType.Disconnected)
                { events.Add(pendingEvents[i]); reported++; }
                else pendingEvents[i].Dispose();
            }
            pendingEvents.Clear();
            ReleaseAllPendingReliable();
            for (int i = 0; i < m_Connections.Length; i++)
            {
                if (!m_Connections[i].IsCreated) continue;
                uint connId = m_ConnectionIds[i];
                m_RttMonitor.RemoveConnection((int)connId);
                pendingEvents.Add(TransportEvent.Disconnected(connId, m_ConnectionTokens[i]));
                m_StaleConnections.Add(i);
                m_Connections[i] = default;
                m_ConnectionTokens[i] = null;
                reported++;
            }

            CleanUpStaleConnections();
            LogShift.LogWarning($"[UnityRelayTransport] Relay allocation is invalid; {(m_IsServer ? "host" : "client")} transport stopped and reported {reported} connection(s) disconnected. Start a new session to continue.");

            events.AddRange(pendingEvents);
            pendingEvents.Clear();
        }

        /// <summary>
        /// Adds a newly-created/accepted NetworkConnection, resizing the parallel token/id arrays if
        /// needed, mints this connection's NetShift-visible connectionId, and returns it.
        /// </summary>
        /// <param name="isClientLink">
        /// True only for the single connection a client-mode transport opens to its server. A client
        /// never has more than one connection, and NetShiftClient.ServerConnectionId hardcodes 0 as
        /// its address across every ITransport implementation - so this connection must be id 0
        /// rather than drawn from the counter used for server-accepted connections.
        /// </param>
        private uint AddConnection(NetworkConnection conn, bool isClientLink = false)
        {
            if (m_Connections.Length >= m_ConnectionTokens.Length)
            {
                Array.Resize(ref m_ConnectionTokens, m_ConnectionTokens.Length * 2);
                Array.Resize(ref m_ConnectionIds, m_ConnectionIds.Length * 2);
            }
            m_Connections.Add(conn);
            uint id = isClientLink ? 0u : m_NextConnectionId++;
            m_ConnectionTokens[m_Connections.Length - 1] = null;
            m_ConnectionIds[m_Connections.Length - 1] = id;
            m_RttMonitor.SetDefaultRtt((int)id);
            return id;
        }

        private void CleanUpStaleConnections()
        {
            if (m_StaleConnections.Length == 0) return;

            // Extract native array and sort in ascending order
            var staleArray = m_StaleConnections.AsArray();
            staleArray.Sort();

            // Iterate backwards (descending order) to safely RemoveAtSwapBack
            // Removing from the highest index first guarantees we don't mess up the indices
            // of the other stale connections waiting to be removed!
            for (int i = staleArray.Length - 1; i >= 0; i--)
            {
                int index = staleArray[i];
                if (index < m_Connections.Length)
                {
                    m_Connections.RemoveAtSwapBack(index);
                    // Also swap back the token and id arrays
                    m_ConnectionTokens[index] = m_ConnectionTokens[m_Connections.Length];
                    m_ConnectionTokens[m_Connections.Length] = null;
                    m_ConnectionIds[index] = m_ConnectionIds[m_Connections.Length];
                    m_ConnectionIds[m_Connections.Length] = 0;
                }
            }

            m_StaleConnections.Clear();
        }

        public override void Send(uint connectionId, ArraySegment<byte> data, SendMode mode)
        {
            if (!m_IsActive) return;

            var pipeline = (mode & SendMode.Reliable) != 0 ? m_ReliablePipeline : m_UnreliablePipeline;

            if (pipeline == m_UnreliablePipeline) ObserveLargeUnreliable(data.Count);

            for (int i = 0; i < m_Connections.Length; i++)
            {
                if (m_ConnectionIds[i] == connectionId)
                {
                    if (pipeline == m_ReliablePipeline)
                    {
                        // A handle this transport already closed (hard failure) awaits its stale cleanup in Poll.
                        if (m_Connections[i].IsCreated && SendReliable(i, data.Array, data.Offset, data.Count))
                            m_Driver.ScheduleFlushSend(default).Complete();
                        break;
                    }
                    unsafe
                    {
                        sendAttempts++; sendBytes += data.Count;
                        int begin = m_Driver.BeginSend(pipeline, m_Connections[i], out var writer);
                        if (begin == 0)
                        {
                            writer.WriteByte(0); // 0 = User Data
                            fixed (byte* ptr = data.Array)
                            {
                                writer.WriteBytes(new Span<byte>(ptr + data.Offset, data.Count));
                            }
                            int end = m_Driver.EndSend(writer);
                            if (end < 0) { sendEndFailures++; lastSendFailure = end; }
                            // UTP writes the socket only inside ScheduleUpdate/ScheduleFlushSend, and a peer
                            // may poll only once per tick; flush now so a sent datagram does not wait up to a tick to leave.
                            else m_Driver.ScheduleFlushSend(default).Complete();
                        }
                        else { sendBeginFailures++; lastSendFailure = begin; }
                    }
                    break;
                }
            }
        }

        public override void Broadcast(ArraySegment<byte> data, SendMode mode)
        {
            if (!m_IsActive) return;

            var pipeline = (mode & SendMode.Reliable) != 0 ? m_ReliablePipeline : m_UnreliablePipeline;

            if (pipeline == m_UnreliablePipeline) ObserveLargeUnreliable(data.Count);
            else
            {
                // Each connection keeps its own reliable order and backlog.
                for (int i = 0; i < m_Connections.Length; i++)
                    if (m_Connections[i].IsCreated) SendReliable(i, data.Array, data.Offset, data.Count);
                return;
            }

            unsafe
            {
                fixed (byte* ptr = data.Array)
                {
                    for (int i = 0; i < m_Connections.Length; i++)
                    {
                        if (m_Connections[i].IsCreated)
                        {
                            sendAttempts++; sendBytes += data.Count;
                            int begin = m_Driver.BeginSend(pipeline, m_Connections[i], out var writer);
                            if (begin == 0)
                            {
                                writer.WriteByte(0); // 0 = User Data
                                writer.WriteBytes(new Span<byte>(ptr + data.Offset, data.Count));
                                int end = m_Driver.EndSend(writer);
                                if (end < 0) { sendEndFailures++; lastSendFailure = end; }
                            }
                            else { sendBeginFailures++; lastSendFailure = begin; }
                        }
                    }
                }
            }
        }

        public override void Disconnect(uint connectionId)
        {
            if (!m_IsActive) return;

            for (int i = 0; i < m_Connections.Length; i++)
            {
                if (m_Connections[i].IsCreated && m_ConnectionIds[i] == connectionId)
                {
                    // Nothing more is delivered on a closing handle; release its owned retry copies now.
                    ReleasePendingReliable(connectionId);
                    m_Driver.Disconnect(m_Connections[i]);
                    // UTP raises no Disconnect event for a handle closed locally, so report it here, as
                    // FailReliableConnection does. Waiting for UTP left a timed-out peer connected for
                    // good: the server kicked it again every tick.
                    m_RttMonitor.RemoveConnection((int)connectionId);
                    pendingEvents.Add(TransportEvent.Disconnected(connectionId, m_ConnectionTokens[i]));
                    m_StaleConnections.Add(i);
                    m_Connections[i] = default;
                    m_ConnectionTokens[i] = null;
                    break;
                }
            }
        }

        /// <summary>
        /// One reliable payload to connection index i, in call order. Returns true if UTP accepted it now (the
        /// caller flushes). Behind an existing backlog, on NetworkSendQueueFull, or while still Connecting, a pooled copy is deferred.
        /// </summary>
        private bool SendReliable(int i, byte[] array, int offset, int count)
        {
            uint id = m_ConnectionIds[i];
            if (m_PendingReliable.TryGetValue(id, out var backlog) && backlog.Payloads.Count > 0)
            {
                DeferReliable(i, array, offset, count);
                return false;
            }
            var attempt = TryReliable(i, array, offset, count, out int status);
            if (attempt == ReliableAttempt.Accepted) return true;
            if (attempt == ReliableAttempt.Wait) DeferReliable(i, array, offset, count);
            else if (attempt == ReliableAttempt.Closed) reliableClosedDiscards++;
            else FailReliableConnection(i, status, "UTP refused a reliable send");
            return false;
        }

        // Connecting: wait for Connected. Disconnected (including Disconnecting): UTP reports the Disconnect at Poll,
        // where the backlog is released. Connected: -5 is backpressure; every other status is a hard failure.
        private ReliableAttempt TryReliable(int i, byte[] array, int offset, int count, out int status)
        {
            status = 0;
            var state = m_Driver.GetConnectionState(m_Connections[i]);
            if (state == NetworkConnection.State.Connecting) return ReliableAttempt.Wait;
            if (state != NetworkConnection.State.Connected) return ReliableAttempt.Closed;
            sendAttempts++; sendBytes += count;
            status = m_Driver.BeginSend(m_ReliablePipeline, m_Connections[i], out var writer);
            if (status != 0)
            {
                sendBeginFailures++; lastSendFailure = status;
                return status == SendQueueFull ? ReliableAttempt.Wait : ReliableAttempt.Failed;
            }
            writer.WriteByte(0); // 0 = User Data
            writer.WriteBytes(new Span<byte>(array, offset, count));
            status = m_Driver.EndSend(writer);
            if (status >= 0) { status = 0; return ReliableAttempt.Accepted; }
            sendEndFailures++; lastSendFailure = status;
            return status == SendQueueFull ? ReliableAttempt.Wait : ReliableAttempt.Failed;
        }

        /// <summary>
        /// True while reliable payloads to this connection wait behind a full UTP window. A sender of
        /// superseding state should hold its next send while this is true rather than extend the backlog.
        /// </summary>
        public bool HasDeferredReliable(uint connectionId) =>
            m_PendingReliable.TryGetValue(connectionId, out var backlog) && backlog.Payloads.Count > 0;

        private void DeferReliable(int i, byte[] array, int offset, int count)
        {
            uint id = m_ConnectionIds[i];
            if (!m_PendingReliable.TryGetValue(id, out var backlog)) m_PendingReliable.Add(id, backlog = new PendingReliable());
            if (backlog.Payloads.Count >= MaxPendingReliableMessages || backlog.Bytes + count > MaxPendingReliableBytes)
            {
                FailReliableConnection(i, SendQueueFull, $"reliable backlog would exceed {MaxPendingReliableMessages} payloads or {MaxPendingReliableBytes} bytes");
                return;
            }
            byte[] copy = ArrayPool<byte>.Shared.Rent(Math.Max(count, 1));
            Buffer.BlockCopy(array, offset, copy, 0, count);
            backlog.Payloads.Enqueue((copy, count)); backlog.Bytes += count;
            reliableDeferred++;
            reliablePeakPending = Math.Max(reliablePeakPending, backlog.Payloads.Count);
        }

        private void RetryPendingReliable()
        {
            if (m_PendingReliable.Count == 0) return;
            bool accepted = false;
            for (int i = 0; i < m_Connections.Length; i++)
            {
                if (!m_Connections[i].IsCreated || !m_PendingReliable.TryGetValue(m_ConnectionIds[i], out var backlog)) continue;
                while (backlog.Payloads.Count > 0)
                {
                    var (buffer, count) = backlog.Payloads.Peek();
                    var attempt = TryReliable(i, buffer, 0, count, out int status);
                    if (attempt == ReliableAttempt.Wait) break;
                    if (attempt == ReliableAttempt.Closed) { reliableClosedDiscards += backlog.Payloads.Count; ReleasePendingReliable(m_ConnectionIds[i]); break; }
                    if (attempt == ReliableAttempt.Failed) { FailReliableConnection(i, status, "UTP refused a deferred reliable send"); break; }
                    backlog.Payloads.Dequeue(); backlog.Bytes -= count;
                    ArrayPool<byte>.Shared.Return(buffer); // UTP's reliable stage now owns its copy.
                    reliableRetried++; accepted = true;
                }
                if (backlog.Payloads.Count == 0) m_PendingReliable.Remove(m_ConnectionIds[i]);
            }
            if (accepted) m_Driver.ScheduleFlushSend(default).Complete();
        }

        private void ReleasePendingReliable(uint connectionId)
        {
            if (!m_PendingReliable.TryGetValue(connectionId, out var backlog)) return;
            while (backlog.Payloads.Count > 0) ArrayPool<byte>.Shared.Return(backlog.Payloads.Dequeue().Buffer);
            m_PendingReliable.Remove(connectionId);
        }

        private void ReleaseAllPendingReliable()
        {
            foreach (var backlog in m_PendingReliable.Values)
                while (backlog.Payloads.Count > 0) ArrayPool<byte>.Shared.Return(backlog.Payloads.Dequeue().Buffer);
            m_PendingReliable.Clear();
        }

        /// <summary>
        /// A reliable payload that can never be delivered in order closes its connection rather than vanish: the handle
        /// is disconnected and reported through the ordinary Disconnected event at the next Poll, as the Disconnect
        /// branch there does. The handle is cleared here so UTP's own later Disconnect for it is never popped twice.
        /// </summary>
        private void FailReliableConnection(int i, int status, string reason)
        {
            uint id = m_ConnectionIds[i];
            reliableHardFailures++; lastSendFailure = status;
            ReleasePendingReliable(id);
            LogShift.LogError($"[UnityRelayTransport] Reliable delivery to connection {id} failed: {reason} (status {status}). The connection is closed instead of dropping ordered reliable data.");
            m_Driver.Disconnect(m_Connections[i]);
            m_RttMonitor.RemoveConnection((int)id);
            pendingEvents.Add(TransportEvent.Disconnected(id, m_ConnectionTokens[i]));
            m_StaleConnections.Add(i);
            m_Connections[i] = default;
            m_ConnectionTokens[i] = null;
        }

        /// <summary>
        /// The peer's IP address, without the port, on a direct connection. Null over Relay, where the
        /// endpoint is the Relay server's and never the peer's.
        /// </summary>
        public string GetRemoteAddress(uint connectionId)
        {
            if (!m_IsActive || m_HasRelayData) return null;
            for (int i = 0; i < m_Connections.Length; i++)
                if (m_Connections[i].IsCreated && m_ConnectionIds[i] == connectionId)
                    return m_Driver.GetRemoteEndpoint(m_Connections[i]).ToFixedStringNoPort().ToString();
            return null;
        }

        public override float GetRoundTripTime(uint connectionId)
        {
            return m_RttMonitor.GetRoundTripTime(connectionId);
        }

        public override float GetPacketLoss(uint connectionId)
        {
            return 0f; // UTP handles packet loss internally via pipelines
        }

        public override void SetConnectionToken(uint connectionId, object token)
        {
            for (int i = 0; i < m_Connections.Length; i++)
            {
                if (m_Connections[i].IsCreated && m_ConnectionIds[i] == connectionId)
                {
                    m_ConnectionTokens[i] = token;
                    break;
                }
            }
        }

        public override object GetConnectionToken(uint connectionId)
        {
            for (int i = 0; i < m_Connections.Length; i++)
            {
                if (m_Connections[i].IsCreated && m_ConnectionIds[i] == connectionId)
                {
                    return m_ConnectionTokens[i];
                }
            }
            return null;
        }

        public override void Dispose()
        {
            Shutdown();
        }
    }
}
#endif
