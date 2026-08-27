// [NetShift LLAPI]
using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI;
using System;
using System.Collections.Generic;
using System.Linq;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Connection
{

    public sealed class ConnectionManager : IDisposable
    {
        private readonly Dictionary<uint, PeerConnection> connectionsByTransportId = new Dictionary<uint, PeerConnection>();
        private readonly Dictionary<string, PeerConnection> connectionsByPeerId = new Dictionary<string, PeerConnection>();
        private readonly NetShiftConfig config;

        private readonly List<PeerConnection> allConnections = new List<PeerConnection>();
        private readonly List<PeerConnection> authenticatedConnections = new List<PeerConnection>();
        private readonly List<uint> timedOutBuffer = new List<uint>();

        public int Count => allConnections.Count;

        public int AuthenticatedCount => authenticatedConnections.Count;

        // Concrete type, not IEnumerable<T>: exposing these as an interface forces every foreach to box
        // List<T>'s struct enumerator. These are iterated several times per tick, so that is a per-tick
        // allocation in the core loop. foreach and LINQ still work unchanged against List<T>.
        public List<PeerConnection> All => allConnections;

        public List<PeerConnection> Authenticated => authenticatedConnections;

        public event Action<PeerConnection> OnPeerConnected;
        public event Action<PeerConnection> OnPeerAuthenticated;
        public event Action<PeerConnection> OnPeerDisconnected;

        public ConnectionManager(NetShiftConfig config)
        {
            this.config = config;
        }

        public PeerConnection AddConnection(uint connectionId, uint currentTick)
        {
            if (connectionsByTransportId.TryGetValue(connectionId, out var existing))
            {
                LogShift.LogWarning($"[ConnectionManager] Duplicate connection ID {connectionId}. Forcing disconnect of stale connection.");
                RemoveConnection(connectionId);
            }

            int maxConnections = (config as NetShiftServerConfig)?.MaxConnections ?? 1;
            if (Count >= maxConnections)
                return null;

            var peer = new PeerConnection(connectionId, config.MaxInputBufferSize)
            {
                ConnectedAtTick = currentTick,
                LastActivityTick = currentTick,
                AoiCloseRange = config.AoiCloseRange,
                AoiFarRange = config.AoiFarRange
            };

            connectionsByTransportId[connectionId] = peer;
            allConnections.Add(peer);
            OnPeerConnected?.Invoke(peer);
            return peer;
        }

        public void Authenticate(uint connectionId, string peerId)
        {
            if (connectionsByTransportId.TryGetValue(connectionId, out var peer))
            {
                peer.PeerId = peerId;
                peer.State = PeerState.Connected;
                connectionsByPeerId[peerId] = peer;
                if (!authenticatedConnections.Contains(peer))
                    authenticatedConnections.Add(peer);
                OnPeerAuthenticated?.Invoke(peer);
            }
        }

        public void RemoveConnection(uint connectionId)
        {
            if (connectionsByTransportId.TryGetValue(connectionId, out var peer))
            {
                peer.State = PeerState.Disconnected;
                connectionsByTransportId.Remove(connectionId);
                allConnections.Remove(peer);
                authenticatedConnections.Remove(peer);

                if (peer.PeerId != null)
                    connectionsByPeerId.Remove(peer.PeerId);

                OnPeerDisconnected?.Invoke(peer);
                
                peer.Dispose();
            }
        }

        public PeerConnection GetByConnectionId(uint connectionId)
        {
            connectionsByTransportId.TryGetValue(connectionId, out var peer);
            return peer;
        }

        public PeerConnection GetByPeerId(string peerId)
        {
            connectionsByPeerId.TryGetValue(peerId, out var peer);
            return peer;
        }

        public bool HasConnection(uint connectionId) => connectionsByTransportId.ContainsKey(connectionId);

        /// <param name="unauthenticatedOnly">
        /// When true, skips any peer with HasAuthenticated set. NetShiftServer calls this
        /// twice per tick with two different thresholds (HandshakeTimeoutTicks and
        /// TimeoutTicks) - without this filter, the shorter handshake threshold ran
        /// unconditionally against every connection, including ones that had already
        /// authenticated, so an established player got held to the short handshake grace
        /// period instead of the intended TimeoutTicks.
        /// </param>
        public void CheckTimeouts(uint currentTick, uint timeoutTicks, bool unauthenticatedOnly = false)
        {
            timedOutBuffer.Clear();
            foreach (var peer in allConnections)
            {
                if (peer.State == PeerState.Disconnected || peer.State == PeerState.Disconnecting)
                    continue;

                if (unauthenticatedOnly && peer.HasAuthenticated)
                    continue;

                if (TickManager.IsNewer(currentTick, peer.LastActivityTick) && (currentTick - peer.LastActivityTick) > timeoutTicks)
                {
                    timedOutBuffer.Add(peer.ConnectionId);
                }
            }
        }

        public IReadOnlyList<uint> GetTimedOutConnections() => timedOutBuffer;

        public void Dispose()
        {
            foreach (var peer in allConnections)
            {
                peer.Dispose();
            }
            allConnections.Clear();
            authenticatedConnections.Clear();
            connectionsByTransportId.Clear();
            connectionsByPeerId.Clear();
        }
    }
}

