// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Transport
{
    /// <summary>
    /// A high-performance, native Rust-backed transport layer for NetShift.
    /// Uses FFI to communicate with the NetShift Rust Core via tokio and renet_netcode.
    /// </summary>
    public class RustNativeTransport : NetShiftTransport
    {
        public override string TransportName => "RustNative";

        private bool _isActive = false;

        public override bool IsActive => _isActive;

        /// <summary>
        /// The owning peer's native context, handed over by <see cref="NetShiftPeer.Initialize"/>.
        /// 0 until then, and every native call below refuses to run on a 0.
        ///
        /// <para>This is what replaced <c>_isServer</c>. Every native call this transport made used
        /// to carry that byte so the core could pick between a server transport global and a client
        /// one, and the poll loop then demultiplexed a single shared event queue back into two
        /// static <c>ConcurrentQueue</c>s by the same byte. All three are gone: this transport polls
        /// its own context and gets only its own events.</para>
        /// </summary>
        private ulong _nativeContext;

        public override void BindNativeContext(ulong nativeContext)
        {
            _nativeContext = nativeContext;
        }

        [Header("Network Settings")]

        /// <summary>
        /// The UDP port the server will bind to, or the port the client will connect to.
        /// </summary>
        [Tooltip("The UDP port used for connections.")]
        public ushort Port = 7777;

        /// <summary>
        /// The IPv4/IPv6 address of the remote server. Only used by the client.
        /// </summary>
        [Tooltip("The IPv4/IPv6 address of the remote server. Only used by the client.")]
        public string Address = "127.0.0.1";

        [Header("Netcode Security (Secure Mode)")]

        /// <summary>
        /// Server only. The 32-byte netcode private key. Must never ship inside a client
        /// build - only the trusted login/matchmaker service that issues connect tokens
        /// should hold this value. Left null/wrong-length, StartServer refuses to start
        /// rather than silently falling back to an unauthenticated connection.
        /// </summary>
        [Tooltip("Server only: 32-byte netcode private key. Never ship this in a client build.")]
        public byte[] NetcodePrivateKey;

        /// <summary>
        /// Build-specific protocol identifier. A connect token generated with a
        /// different value is rejected by the server, so this doubles as a coarse
        /// version gate between incompatible client/server builds.
        /// </summary>
        [Tooltip("Build-specific protocol identifier. Must match between server and the connect tokens it accepts.")]
        public ulong ProtocolId = 1;

        /// <summary>
        /// Netcode connection slots to allocate. Was hardcoded to 64 inside the native transport
        /// while NetShiftServerConfig.MaxConnections defaulted to 1024, so a server configured for
        /// more silently rejected everyone past the 65th at the netcode layer, beneath any C#
        /// diagnostic. Set from the server config by NetShiftRunner before StartServer.
        /// </summary>
        public uint MaxClients = 64;

        /// <summary>
        /// Client only. A serialized renetcode ConnectToken obtained from your login/
        /// matchmaker service (see netshift_generate_connect_token), typically delivered
        /// over HTTPS after the player authenticates with that service. This token is
        /// the client's entire credential for the transport handshake - the destination
        /// server address is embedded in it, so Address/Port above are not used to
        /// connect once a ConnectToken is set.
        /// </summary>
        [Tooltip("Client only: serialized ConnectToken from your login/matchmaker service.")]
        public byte[] ConnectToken;

        private readonly HashSet<uint> _activeConnections = new HashSet<uint>();
        private readonly Dictionary<uint, object> _tokens = new Dictionary<uint, object>();

        public unsafe RustNativeTransport()
        {
            NetShiftCoreNative.LoadNativeLibrary();
        }

        private struct PendingFfiEvent
        {
            public NetShiftCoreNative.FfiEventType EventType;
            public uint ConnectionId;
            public byte ChannelId;
            public byte[] Data;
            public int DataLen;
        }

        /// <summary>
        /// This transport's own staging queue.
        ///
        /// <para>Was two <c>static</c> queues, one per role, because the native event queue was a
        /// process global that a co-hosted server and client both drained - so whichever polled
        /// first had to sort the other's events into a side queue for it. With a context per peer,
        /// <c>netshift_poll_event</c> returns only this peer's events and there is nothing to
        /// sort.</para>
        /// </summary>
        private readonly ConcurrentQueue<PendingFfiEvent> _pendingEvents = new ConcurrentQueue<PendingFfiEvent>();

        /// <summary>
        /// Initializes the Rust native server and binds to the configured Port.
        /// Dispatches the StartTokioServer FFI command.
        /// </summary>
        public override void StartServer()
        {
            if (!NetShiftCoreNative.IsBound) return;
            if (NetcodePrivateKey == null || NetcodePrivateKey.Length != 32)
            {
                Debug.LogError("[RustNativeTransport] NetcodePrivateKey must be exactly 32 bytes. Refusing to start server rather than falling back to an unauthenticated connection.");
                return;
            }
            string bindAddr = $"0.0.0.0:{Port}";
            byte[] bindBytes = System.Text.Encoding.UTF8.GetBytes(bindAddr);
            bool started = false;
            unsafe
            {
                fixed (byte* ptr = bindBytes)
                {
                    var payload = new NetShiftCoreNative.StartTokioServerPayload
                    {
                        BindAddr = ptr,
                        BindAddrLen = bindBytes.Length,
                        ProtocolId = ProtocolId,
                        MaxClients = MaxClients
                    };
                    for (int i = 0; i < 32; i++) payload.PrivateKey[i] = NetcodePrivateKey[i];
                    // Gate IsActive on the result. Setting it unconditionally meant a refused
                    // all-zero key, an unparseable bind address, or a missing native library all
                    // left the transport reporting itself active, and the failure surfaced later
                    // as a connect screen that never advances.
                    started = NetShiftCoreNative.SafeDispatch(_nativeContext, NetShiftCoreNative.FfiCommandType.StartTokioServer, &payload, sizeof(NetShiftCoreNative.StartTokioServerPayload), "StartTokioServer") > 0;
                }
            }

            if (!started)
            {
                Debug.LogError("[RustNativeTransport] StartServer failed: the native transport was not started. The server is not listening.");
                return;
            }
            _isActive = true;
        }

        /// <summary>
        /// Initializes the Rust native client and initiates a connection using the
        /// configured ConnectToken. Dispatches the ConnectTokioClient FFI command.
        /// </summary>
        public override void ConnectClient()
        {
            if (!NetShiftCoreNative.IsBound) return;
            if (ConnectToken == null || ConnectToken.Length == 0)
            {
                Debug.LogError("[RustNativeTransport] ConnectToken is not set. Obtain one from your login/matchmaker service (see netshift_generate_connect_token) before calling ConnectClient.");
                return;
            }
            bool connected = false;
            unsafe
            {
                fixed (byte* ptr = ConnectToken)
                {
                    var payload = new NetShiftCoreNative.ConnectTokioClientPayload
                    {
                        ConnectTokenPtr = ptr,
                        ConnectTokenLen = ConnectToken.Length
                    };
                    // Same reasoning as StartServer: a token the native side rejects must not
                    // leave the client believing it is connecting.
                    connected = NetShiftCoreNative.SafeDispatch(_nativeContext, NetShiftCoreNative.FfiCommandType.ConnectTokioClient, &payload, sizeof(NetShiftCoreNative.ConnectTokioClientPayload), "ConnectTokioClient") > 0;
                }
            }

            if (!connected)
            {
                Debug.LogError("[RustNativeTransport] ConnectClient failed: the native transport rejected the connect token or could not start.");
                return;
            }
            _isActive = true;
        }

        /// <summary>
        /// Terminates the native Rust connection and cleans up local state.
        /// </summary>
        public override void Shutdown()
        {
            _isActive = false;

            // Tell the native side to drop its transport. That releases the bound UDP socket and
            // ends the poll loop; nothing else in the codebase does it, so without this a peer
            // that shuts down and returns to a lobby keeps its port bound and its tokio runtime
            // spinning for the rest of the process. Invisible in the Editor, where
            // NativeHotReloadHelper tears the whole library down between play sessions.
            if (NetShiftCoreNative.IsBound && _nativeContext != 0)
            {
                unsafe
                {
                    // ConnectionId is ignored: a context has exactly one transport, so there is no
                    // longer a role byte deciding which of two globals to tear down.
                    var payload = new NetShiftCoreNative.PeerEventPayload
                    {
                        ConnectionId = 0
                    };
                    NetShiftCoreNative.SafeDispatch(
                        _nativeContext,
                        NetShiftCoreNative.FfiCommandType.StopTransport,
                        &payload,
                        sizeof(NetShiftCoreNative.PeerEventPayload),
                        "StopTransport");
                }
            }
        }

        [ThreadStatic]
        private static byte[] _pollBuffer;

        private static byte[] GetPollBuffer()
        {
            if (_pollBuffer == null) _pollBuffer = new byte[65536];
            return _pollBuffer;
        }

        /// <summary>
        /// Polls the native Rust core for incoming network events (Connections, Disconnections, Data).
        /// Translates FFI events into standard TransportEvents for the LLAPI / NetShiftPeer.
        /// </summary>
        /// <param name="events">The list to populate with newly polled events.</param>
        public override unsafe void Poll(List<TransportEvent> events)
        {
            events.Clear();
            if (!NetShiftCoreNative.IsBound || _nativeContext == 0) return;

            byte[] pollBuffer = GetPollBuffer();
            fixed (byte* bufferPtr = pollBuffer)
            {
                int eventType = 0;
                uint connectionId = 0;
                byte channelId = 0;
                int dataLen = 0;

                while (true)
                {
                    int pollResult = NetShiftCoreNative.netshift_poll_event(
                        _nativeContext,
                        &eventType,
                        &connectionId,
                        &channelId,
                        bufferPtr,
                        pollBuffer.Length,
                        &dataLen
                    );

                    if (pollResult == 0) break;

                    if (pollResult == -2)
                    {
                        // The event at the front of the native queue doesn't fit our fixed
                        // poll buffer (dataLen now holds the size it actually needs). Rust
                        // leaves it queued rather than silently truncating it, so retrying
                        // with the same buffer would just get -2 again forever. Pop and
                        // discard it with a one-off buffer sized to fit, log it, then keep
                        // draining the rest of the queue with the normal buffer.
                        Debug.LogError($"[FFI] Dropping oversized event: needs {dataLen} bytes, poll buffer is only {pollBuffer.Length} bytes.");
                        byte[] overflowBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(dataLen);
                        try
                        {
                            fixed (byte* overflowPtr = overflowBuffer)
                            {
                                NetShiftCoreNative.netshift_poll_event(
                                    _nativeContext,
                                    &eventType,
                                    &connectionId,
                                    &channelId,
                                    overflowPtr,
                                    overflowBuffer.Length,
                                    &dataLen
                                );
                            }
                        }
                        finally
                        {
                            System.Buffers.ArrayPool<byte>.Shared.Return(overflowBuffer);
                        }
                        continue;
                    }

                    if (pollResult < 0) break;

                    var type = (NetShiftCoreNative.FfiEventType)eventType;

                    if (type == NetShiftCoreNative.FfiEventType.Log)
                    {
                        string msg = System.Text.Encoding.UTF8.GetString(pollBuffer, 0, dataLen);
                        Debug.Log($"[Rust] {msg}");
                        continue;
                    }

                    if (type == NetShiftCoreNative.FfiEventType.TransportError)
                    {
                        // A bind or handshake-init failure inside the spawned tokio task. It could
                        // not previously reach managed code at all: the task only logged and
                        // returned, while the dispatch that started it had already reported
                        // success, so the transport went on advertising itself as active and the
                        // failure surfaced as a connect screen that never advances.
                        string msg = System.Text.Encoding.UTF8.GetString(pollBuffer, 0, dataLen);
                        Debug.LogError($"[RustNativeTransport] Native transport error: {msg}");
                        _isActive = false;
                        continue;
                    }

                    var pending = new PendingFfiEvent
                    {
                        EventType = type,
                        ConnectionId = connectionId,
                        ChannelId = channelId,
                    };

                    if (type == NetShiftCoreNative.FfiEventType.PacketReceived || type == NetShiftCoreNative.FfiEventType.SendPacket)
                    {
                        if (dataLen < 0 || dataLen > pollBuffer.Length)
                        {
                            Debug.LogError($"[FFI] Invalid data length from rust event: {dataLen}");
                            continue;
                        }
                        pending.Data = System.Buffers.ArrayPool<byte>.Shared.Rent(dataLen);
                        pending.DataLen = dataLen;
                        Marshal.Copy((IntPtr)bufferPtr, pending.Data, 0, dataLen);
                    }

                    _pendingEvents.Enqueue(pending);
                }
            }

            while (_pendingEvents.TryDequeue(out var pending))
            {
                if (!_isActive)
                {
                    if (pending.Data != null)
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(pending.Data);
                    }
                    continue;
                }

                if (pending.EventType == NetShiftCoreNative.FfiEventType.PeerConnected)
                {
                    _activeConnections.Add(pending.ConnectionId);
                    events.Add(TransportEvent.Connected(pending.ConnectionId));
                }
                else if (pending.EventType == NetShiftCoreNative.FfiEventType.PeerDisconnected)
                {
                    _activeConnections.Remove(pending.ConnectionId);
                    _tokens.Remove(pending.ConnectionId);
                    events.Add(TransportEvent.Disconnected(pending.ConnectionId));
                }
                else if (pending.EventType == NetShiftCoreNative.FfiEventType.PacketReceived)
                {
                    events.Add(TransportEvent.DataReceived(pending.ConnectionId, new ArraySegment<byte>(pending.Data, 0, pending.DataLen)));
                }
                else
                {
                    if (pending.Data != null)
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(pending.Data);
                    }
                }
            }
        }

        private void SendPacket(uint connectionId, byte channelId, ArraySegment<byte> payloadBytes)
        {
            if (!_isActive) return;
            if (!NetShiftCoreNative.IsBound || _nativeContext == 0) return;

            unsafe
            {
                fixed (byte* ptr = payloadBytes.Array)
                {
                    var payload = new NetShiftCoreNative.SendPacketEventPayload
                    {
                        ConnectionId = connectionId,
                        ChannelId = channelId,
                        DataPtr = ptr + payloadBytes.Offset,
                        DataLen = payloadBytes.Count
                    };
                    NetShiftCoreNative.SafeDispatch(_nativeContext, NetShiftCoreNative.FfiCommandType.SendPacket, &payload, sizeof(NetShiftCoreNative.SendPacketEventPayload), "SendPacket");
                }
            }
        }

        /// <summary>
        /// Sends a data payload to the specified connection ID.
        /// </summary>
        /// <param name="connectionId">The target connection ID.</param>
        /// <param name="data">The payload to send.</param>
        /// <param name="mode">The reliability mode (Reliable or Unreliable).</param>
        public override void Send(uint connectionId, ArraySegment<byte> data, SendMode mode)
        {
            // SendMode is a [Flags] enum, so this must be a bit test. An equality check silently
            // routed anything OR'd with Immediate or Encrypted onto the unreliable channel, which
            // is the difference between a guaranteed despawn and a permanent client-side ghost.
            SendPacket(connectionId, (byte)((mode & SendMode.Reliable) != 0 ? 0 : 1), data);
        }

        public override void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
        {
            Send(connectionId, new ArraySegment<byte>(ownedBuffer, 0, length), mode);
            System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
        }

        /// <summary>
        /// Broadcasts a data payload to all currently active connections.
        /// </summary>
        /// <param name="data">The payload to broadcast.</param>
        /// <param name="mode">The reliability mode (Reliable or Unreliable).</param>
        public override void Broadcast(ArraySegment<byte> data, SendMode mode)
        {
            foreach (var connectionId in _activeConnections)
            {
                Send(connectionId, data, mode);
            }
        }

        /// <summary>
        /// Disconnects a specific peer by their connection ID.
        /// </summary>
        /// <param name="connectionId">The connection ID to disconnect.</param>
        public override void Disconnect(uint connectionId)
        {
            if (!_isActive) return;
            if (!NetShiftCoreNative.IsBound || _nativeContext == 0) return;

            var payload = new NetShiftCoreNative.PeerEventPayload
            {
                ConnectionId = connectionId
            };
            unsafe
            {
                NetShiftCoreNative.SafeDispatch(_nativeContext, NetShiftCoreNative.FfiCommandType.DisconnectPeer, &payload, sizeof(NetShiftCoreNative.PeerEventPayload), "DisconnectPeer");
            }
        }

        public override object GetConnectionToken(uint connectionId)
        {
            if (_tokens.TryGetValue(connectionId, out var token)) return token;
            return null;
        }

        public override void SetConnectionToken(uint connectionId, object token)
        {
            _tokens[connectionId] = token;
        }
        public override float GetRoundTripTime(uint connectionId)
        {
            if (!NetShiftCoreNative.IsBound || _nativeContext == 0) return 0f;
            unsafe
            {
                // Native ConnectionQuality.rtt is documented as SECONDS (see
                // NetShiftCore/src/transport/mod.rs); the seconds contract is asserted on
                // ITransport.GetRoundTripTime so every implementer agrees on units.
                float rttSeconds = 0f;
                float loss = 0f;
                if (NetShiftCoreNative.netshift_query_connection_quality(_nativeContext, connectionId, &rttSeconds, &loss) > 0)
                {
                    return rttSeconds;
                }
            }
            return 0f;
        }

        public override float GetPacketLoss(uint connectionId)
        {
            if (!NetShiftCoreNative.IsBound || _nativeContext == 0) return 0f;
            unsafe
            {
                float rtt = 0f;
                float loss = 0f;
                if (NetShiftCoreNative.netshift_query_connection_quality(_nativeContext, connectionId, &rtt, &loss) > 0)
                {
                    return loss;
                }
            }
            return 0f;
        }

        public override AssertedIdentity? GetAssertedIdentity(uint connectionId)
        {
            if (!NetShiftCoreNative.IsBound || _nativeContext == 0) return null;
            unsafe
            {
                ulong value = 0;
                int provenance = 0;
                if (NetShiftCoreNative.netshift_query_asserted_identity(_nativeContext, connectionId, &value, &provenance) > 0)
                {
                    return new AssertedIdentity(value, (IdentityProvenance)provenance);
                }
            }
            return null;
        }
    }
}
