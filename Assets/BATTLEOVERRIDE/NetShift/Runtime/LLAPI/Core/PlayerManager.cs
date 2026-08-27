// [NetShift LLAPI]
using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;
using System.Collections.Generic;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    /// <summary>
    /// Manages persistent NetShiftPlayerSession sessions with zero garbage collection during gameplay.
    /// Maps ephemeral transport ConnectionIds to persistent PlayerIds.
    /// </summary>
    public class PlayerManager : IDisposable
    {
        // Pre-allocated array of all possible player slots to guarantee zero GC during runtime.
        private readonly NetShiftPlayerSession[] _players;
        
        // Maps PlayerId to the index in the _players array.
        // Dictionary lookup allocates 0 bytes for existing entries.
        private readonly Dictionary<ulong, int> _PlayerIdToIndex;
        
        // Maps active ConnectionId to the index in the _players array.
        private readonly Dictionary<uint, int> _connectionIdToIndex;

        private readonly uint _playerTimeoutTicks;
        private int _activePlayerCount;

        /// <summary>
        /// Fired when a new or reconnecting player successfully authenticates.
        /// Useful for GameManagers that need to spawn character entities upon connection.
        /// </summary>
        public event Action<uint, AuthMessage> OnPlayerAuthenticated;

        public PlayerManager(int maxPlayers, uint playerTimeoutTicks)
        {
            _players = new NetShiftPlayerSession[maxPlayers];
            _PlayerIdToIndex = new Dictionary<ulong, int>(maxPlayers);
            _connectionIdToIndex = new Dictionary<uint, int>(maxPlayers);
            _playerTimeoutTicks = playerTimeoutTicks;
        }

        public NetShiftPlayerSession[] Players => _players;

        /// <summary>
        /// Registers a new player or reconnects an existing one based on the PlayerId and SessionToken.
        /// Returns false (and leaves playerIndex at -1) on a session token mismatch - the
        /// caller must reject/kick the connection rather than let it proceed as that
        /// PlayerId, since a mismatch means the connecting client does not hold the
        /// secret that was issued to the original session.
        /// </summary>
        public bool TryAuthenticatePlayer(uint connectionId, AuthMessage authMsg, out int playerIndex)
        {
            if (_PlayerIdToIndex.TryGetValue(authMsg.PlayerId, out int existingIndex))
            {
                // Reconnection or duplicate login
                ref NetShiftPlayerSession existingPlayer = ref _players[existingIndex];

                // Validate session token for security. Rejecting here (instead of the
                // previous behavior of logging and letting the caller proceed anyway) is
                // the whole point of this check - PlayerId alone is not a secret, so
                // without this a connection could hijack any player's session just by
                // sending its numeric ID.
                if (existingPlayer.SessionToken != authMsg.SessionToken && existingPlayer.SessionToken != Guid.Empty)
                {
                    LogShift.LogWarning($"[PlayerManager] Session token mismatch for PlayerId {authMsg.PlayerId}; rejecting.");
                    playerIndex = -1;
                    return false;
                }

                // If they had an old connection that is still active (e.g. ghost connection), clean it up
                if (existingPlayer.ConnectionId != connectionId && existingPlayer.Status == PlayerConnectionState.Active)
                {
                    _connectionIdToIndex.Remove(existingPlayer.ConnectionId);
                }

                existingPlayer.ConnectionId = connectionId;
                existingPlayer.Status = PlayerConnectionState.Active;
                existingPlayer.DisconnectedAtTick = 0;

                _connectionIdToIndex[connectionId] = existingIndex;

                OnPlayerAuthenticated?.Invoke(connectionId, authMsg);
                playerIndex = existingIndex;
                return true;
            }

            // New Connection. A connection that already owns a slot must not be handed a
            // second one - the caller (NetShiftServer.HandleAuth) guards against this via
            // PeerConnection.HasAuthenticated, but this check defends TryAuthenticatePlayer
            // itself against any other caller (direct test invocation, a future code
            // path) that skips that guard, closing the slot-exhaustion exploit at its
            // source rather than relying solely on the one call site.
            if (_connectionIdToIndex.ContainsKey(connectionId))
            {
                throw new InvalidOperationException($"Connection {connectionId} already owns a player slot; rejecting duplicate authentication.");
            }

            for (int i = 0; i < _players.Length; i++)
            {
                if (!_players[i].IsValid || _players[i].Status == PlayerConnectionState.Abandoned)
                {
                    _players[i] = new NetShiftPlayerSession
                    {
                        ConnectionId = connectionId,
                        PlayerId = authMsg.PlayerId,
                        SessionToken = authMsg.SessionToken == Guid.Empty ? Guid.NewGuid() : authMsg.SessionToken,
                        Status = PlayerConnectionState.Active,
                        DisconnectedAtTick = 0,
                        ControlledEntityId = 0
                    };

                    _PlayerIdToIndex[authMsg.PlayerId] = i;
                    _connectionIdToIndex[connectionId] = i;
                    _activePlayerCount++;

                    OnPlayerAuthenticated?.Invoke(connectionId, authMsg);
                    playerIndex = i;
                    return true;
                }
            }

            throw new InvalidOperationException("PlayerManager capacity reached.");
        }

        public void HandleDisconnect(uint connectionId, uint currentTick)
        {
            if (_connectionIdToIndex.TryGetValue(connectionId, out int index))
            {
                ref NetShiftPlayerSession p = ref _players[index];
                p.Status = PlayerConnectionState.Disconnected;
                p.DisconnectedAtTick = currentTick;
                p.ConnectionId = 0;

                _connectionIdToIndex.Remove(connectionId);
                LogShift.Log($"[PlayerManager] Player {p.PlayerId} disconnected. Awaiting reconnect.");
            }

            // Defense in depth: reclaim ANY slot still marked Active for this connection,
            // even one _connectionIdToIndex no longer points at (e.g. left over from a
            // rejected re-authentication attempt on the same connection). Without this,
            // such a slot would stay Active forever - PlayerManager.Tick only reclaims
            // slots in the Disconnected state - and permanently count against capacity.
            for (int i = 0; i < _players.Length; i++)
            {
                if (_players[i].IsValid && _players[i].Status == PlayerConnectionState.Active && _players[i].ConnectionId == connectionId)
                {
                    _players[i].Status = PlayerConnectionState.Disconnected;
                    _players[i].DisconnectedAtTick = currentTick;
                    _players[i].ConnectionId = 0;
                }
            }
        }

        public bool TryGetPlayerByConnectionId(uint connectionId, out NetShiftPlayerSession player)
        {
            if (_connectionIdToIndex.TryGetValue(connectionId, out int index))
            {
                player = _players[index];
                return true;
            }
            player = default;
            return false;
        }
        public bool TryGetPlayerByPlayerId(ulong PlayerId, out NetShiftPlayerSession player)
        {
            if (_PlayerIdToIndex.TryGetValue(PlayerId, out int index))
            {
                player = _players[index];
                return true;
            }
            player = default;
            return false;
        }
        
        public bool TryGetPlayerIndexByConnectionId(uint connectionId, out int index)
        {
            return _connectionIdToIndex.TryGetValue(connectionId, out index);
        }

        public event Action<NetShiftPlayerSession> OnPlayerAbandoned;

        public void Tick(uint currentTick)
        {
            for (int i = 0; i < _players.Length; i++)
            {
                if (_players[i].IsValid && _players[i].Status == PlayerConnectionState.Disconnected)
                {
                    uint ticksSinceDisconnect = currentTick - _players[i].DisconnectedAtTick;
                    if (ticksSinceDisconnect > _playerTimeoutTicks)
                    {
                        LogShift.Log($"[PlayerManager] Player {_players[i].PlayerId} abandoned (Timeout).");
                        OnPlayerAbandoned?.Invoke(_players[i]);
                        _PlayerIdToIndex.Remove(_players[i].PlayerId);
                        _players[i] = default; // Clear slot
                        _activePlayerCount--;
                    }
                }
            }
        }

        public void Dispose()
        {
            _PlayerIdToIndex.Clear();
            _connectionIdToIndex.Clear();
            Array.Clear(_players, 0, _players.Length);
            _activePlayerCount = 0;
        }
    }
}
