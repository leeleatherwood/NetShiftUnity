// [NetShift LLAPI]

#if UNITY_TRANSPORT
using BATTLEOVERRIDE;
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Networking.Transport;
using Unity.Networking.Transport.Relay;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System.Buffers;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Transport
{
    /// <summary>
    /// A Zero-Allocation Transport implementation utilizing Unity's official Transport Package (UTP) and Unity Relay.
    /// </summary>
    public class UnityRelayTransport : NetShiftTransport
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
        


        private NetworkPipeline m_ReliablePipeline;
        private NetworkPipeline m_UnreliablePipeline;

        private RelayServerData m_RelayServerData;
        private bool m_HasRelayData = false;

        private bool m_IsServer;
        private bool m_IsActive;

        [Header("Direct Connection Fallback")]
        public string Address = "127.0.0.1";
        public ushort Port = 7777;

        private readonly List<TransportEvent> pendingEvents = new List<TransportEvent>();

        public override bool IsActive => m_IsActive;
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
            if (m_HasRelayData)
            {
                // NetworkDriver.Create(RelayNetworkParameter) does not exist in the installed UTP
                // version (2.7.3) - relay parameters are attached to NetworkSettings instead.
                var settings = new NetworkSettings();
                settings.WithRelayParameters(ref m_RelayServerData);
                m_Driver = NetworkDriver.Create(settings);
            }
            else
            {
                m_Driver = NetworkDriver.Create();
            }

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
            if (!m_IsActive) return;

            m_IsActive = false;
            m_Driver.Dispose();
            
            if (m_Connections.IsCreated) m_Connections.Dispose();
            if (m_StaleConnections.IsCreated) m_StaleConnections.Dispose();
                
            for (int i = 0; i < pendingEvents.Count; i++)
            {
                pendingEvents[i].Dispose();
            }
            pendingEvents.Clear();
            m_RttMonitor.Clear();
            m_ConnectionTokens = null;
            m_ConnectionIds = null;
            m_NextConnectionId = 1;
            m_HasRelayData = false;
        }

        public override void Poll(List<TransportEvent> events)
        {
            events.Clear();
            if (!m_IsActive) return;

            m_Driver.ScheduleUpdate().Complete();

            // Client-side Ping execution. Connection 0's NetShift id is always 0 too (see
            // AddConnection's isClientLink parameter), so the tracker is keyed the same way.
            if (!m_IsServer && m_Connections.Length > 0 && m_Connections[0].IsCreated)
            {
                float time = Time.realtimeSinceStartup;
                if (m_RttMonitor.ShouldSendPing(0, time))
                {
                    uint sequence = m_RttMonitor.RecordPingSent(0, time);
                    if (m_Driver.BeginSend(m_UnreliablePipeline, m_Connections[0], out var writer) == 0)
                    {
                        writer.WriteByte(1); // 1 = Ping Request
                        writer.WriteUInt(sequence);
                        m_Driver.EndSend(writer);
                    }
                }
            }

            if (m_IsServer)
            {
                NetworkConnection c;
                while ((c = m_Driver.Accept()) != default)
                {
                    uint newId = AddConnection(c);
                    pendingEvents.Add(TransportEvent.Connected(newId));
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
                        else if (header == 1) // 1 = Ping Request (Server receives this)
                        {
                            uint sequence = stream.ReadUInt();

                            if (m_Driver.BeginSend(m_UnreliablePipeline, m_Connections[i], out var writer) == 0)
                            {
                                writer.WriteByte(2); // 2 = Pong Response
                                writer.WriteUInt(sequence);
                                m_Driver.EndSend(writer);
                            }
                        }
                        else if (header == 2) // 2 = Pong Response (Client receives this)
                        {
                            uint sequence = stream.ReadUInt();
                            m_RttMonitor.RecordPongReceived((int)connId, sequence, Time.realtimeSinceStartup);
                        }
                    }
                    else if (cmd == NetworkEvent.Type.Disconnect)
                    {
                        m_RttMonitor.RemoveConnection((int)connId);
                        pendingEvents.Add(TransportEvent.Disconnected(connId, m_ConnectionTokens[i]));
                        m_StaleConnections.Add(i); 
                        m_Connections[i] = default; 
                        m_ConnectionTokens[i] = null;
                        break;
                    }
                }
            }

            CleanUpStaleConnections();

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

            if (pipeline == m_UnreliablePipeline && data.Count > MTU_SAFE_THRESHOLD)
            {
                LogShift.LogWarning($"[UnityRelayTransport] Sending large unreliable packet ({data.Count} bytes). This might exceed MTU and get dropped!");
            }

            for (int i = 0; i < m_Connections.Length; i++)
            {
                if (m_ConnectionIds[i] == connectionId)
                {
                    unsafe
                    {
                        if (m_Driver.BeginSend(pipeline, m_Connections[i], out var writer) == 0)
                        {
                            writer.WriteByte(0); // 0 = User Data
                            fixed (byte* ptr = data.Array)
                            {
                                writer.WriteBytes(new Span<byte>(ptr + data.Offset, data.Count));
                            }
                            m_Driver.EndSend(writer);
                        }
                    }
                    break;
                }
            }
        }

        public override void Broadcast(ArraySegment<byte> data, SendMode mode)
        {
            if (!m_IsActive) return;

            var pipeline = (mode & SendMode.Reliable) != 0 ? m_ReliablePipeline : m_UnreliablePipeline;

            if (pipeline == m_UnreliablePipeline && data.Count > MTU_SAFE_THRESHOLD)
            {
                LogShift.LogWarning($"[UnityRelayTransport] Broadcasting large unreliable packet ({data.Count} bytes). This might exceed MTU and get dropped!");
            }

            unsafe
            {
                fixed (byte* ptr = data.Array)
                {
                    for (int i = 0; i < m_Connections.Length; i++)
                    {
                        if (m_Connections[i].IsCreated)
                        {
                            if (m_Driver.BeginSend(pipeline, m_Connections[i], out var writer) == 0)
                            {
                                writer.WriteByte(0); // 0 = User Data
                                writer.WriteBytes(new Span<byte>(ptr + data.Offset, data.Count));
                                m_Driver.EndSend(writer);
                            }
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
                    m_Driver.Disconnect(m_Connections[i]);
                    // Let UTP asynchronously fire NetworkEvent.Type.Disconnect on the next Poll.
                    // DO NOT remove the connection handle here, otherwise we'll leak ghost players!
                    break;
                }
            }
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
