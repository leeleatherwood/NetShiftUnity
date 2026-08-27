// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Transport
{
    /// <summary>
    /// Thin managed wrapper over the Rust <c>transport::steam::SteamTransport</c>
    /// (docs/NetShift_Transport_Plan.md item D) - Steam Networking Sockets over Steam Datagram
    /// Relay (SDR). No Steam logic lives in C#: every call below crosses the FFI boundary exactly
    /// like <see cref="RustNativeTransport"/>, which this class otherwise mirrors.
    ///
    /// <para><b>Requires the native DLL to have been built with Rust's <c>steam</c> Cargo feature</b>
    /// (off by default - see <c>NetShiftCore/src/transport/steam.rs</c>'s module doc comment for
    /// why), and the Steamworks redistributable (<c>steam_api64.dll</c>) present next to it at
    /// runtime. Against a DLL built without the feature, every call below fails loudly rather than
    /// silently no-opping.</para>
    /// </summary>
    public class SteamNetworkTransport : NetShiftTransport
    {
        public override string TransportName => "Steam (SDR)";

        private bool _isActive;
        public override bool IsActive => _isActive;

        private ulong _nativeContext;
        public override void BindNativeContext(ulong nativeContext)
        {
            _nativeContext = nativeContext;
        }

        [Header("Steam Settings")]
        [Tooltip("Registered Steamworks App ID. 480 (Spacewar) is Valve's own test/dev App ID.")]
        public uint AppId = 480;

        [Tooltip("Application-chosen logical port, distinct from a UDP port - SDR multiplexes many virtual ports over one relay session. Server and client must agree on this value.")]
        public int VirtualPort = 0;

        [Tooltip("Client only: the server's SteamID64 to connect to.")]
        public ulong RemoteSteamId;

        public override void StartServer()
        {
            if (!NetShiftCoreNative.IsBound) return;

            bool started;
            unsafe
            {
                var payload = new NetShiftCoreNative.StartSteamServerPayload
                {
                    VirtualPort = VirtualPort,
                    AppId = AppId
                };
                started = NetShiftCoreNative.SafeDispatch(_nativeContext, NetShiftCoreNative.FfiCommandType.StartSteamServer, &payload, sizeof(NetShiftCoreNative.StartSteamServerPayload), "StartSteamServer") > 0;
            }

            if (!started)
            {
                Debug.LogError("[SteamNetworkTransport] StartServer failed: the native transport was not started. This DLL may not have been built with the `steam` Cargo feature, or Steamworks failed to initialize (steam_api64.dll missing, no running Steam client, invalid AppId).");
                return;
            }
            _isActive = true;
        }

        public override void ConnectClient()
        {
            if (!NetShiftCoreNative.IsBound) return;
            if (RemoteSteamId == 0)
            {
                Debug.LogError("[SteamNetworkTransport] RemoteSteamId is not set.");
                return;
            }

            bool connected;
            unsafe
            {
                var payload = new NetShiftCoreNative.ConnectSteamClientPayload
                {
                    RemoteSteamId = RemoteSteamId,
                    VirtualPort = VirtualPort,
                    AppId = AppId
                };
                connected = NetShiftCoreNative.SafeDispatch(_nativeContext, NetShiftCoreNative.FfiCommandType.ConnectSteamClient, &payload, sizeof(NetShiftCoreNative.ConnectSteamClientPayload), "ConnectSteamClient") > 0;
            }

            if (!connected)
            {
                Debug.LogError("[SteamNetworkTransport] ConnectClient failed: the native transport rejected the connection or could not start.");
                return;
            }
            _isActive = true;
        }

        public override void Shutdown()
        {
            if (!_isActive) return;
            _isActive = false;
            if (NetShiftCoreNative.IsBound)
            {
                var payload = new NetShiftCoreNative.PeerEventPayload { ConnectionId = 0 };
                unsafe
                {
                    NetShiftCoreNative.SafeDispatch(_nativeContext, NetShiftCoreNative.FfiCommandType.StopTransport, &payload, sizeof(NetShiftCoreNative.PeerEventPayload), "StopTransport");
                }
            }
        }

        // Everything below crosses the FFI boundary exactly as RustNativeTransport's equivalents do
        // - this is the same netshift_poll_event drain loop, duplicated rather than shared because
        // RustNativeTransport doesn't expose it as reusable; a shared base for that drain loop is a
        // reasonable follow-up but out of scope for adding this one backend.

        private readonly System.Collections.Concurrent.ConcurrentQueue<PendingFfiEvent> _pendingEvents = new System.Collections.Concurrent.ConcurrentQueue<PendingFfiEvent>();
        private readonly HashSet<uint> _activeConnections = new HashSet<uint>();

        private struct PendingFfiEvent
        {
            public NetShiftCoreNative.FfiEventType EventType;
            public uint ConnectionId;
            public byte[] Data;
            public int DataLen;
        }

        [ThreadStatic]
        private static byte[] _pollBuffer;
        private static byte[] GetPollBuffer()
        {
            if (_pollBuffer == null) _pollBuffer = new byte[65536];
            return _pollBuffer;
        }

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
                    int pollResult = NetShiftCoreNative.netshift_poll_event(_nativeContext, &eventType, &connectionId, &channelId, bufferPtr, pollBuffer.Length, &dataLen);
                    if (pollResult == 0) break;

                    if (pollResult == -2)
                    {
                        Debug.LogError($"[SteamNetworkTransport] Dropping oversized event: needs {dataLen} bytes, poll buffer is only {pollBuffer.Length} bytes.");
                        byte[] overflowBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(dataLen);
                        try
                        {
                            fixed (byte* overflowPtr = overflowBuffer)
                            {
                                NetShiftCoreNative.netshift_poll_event(_nativeContext, &eventType, &connectionId, &channelId, overflowPtr, overflowBuffer.Length, &dataLen);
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
                        Debug.Log($"[Rust/Steam] {System.Text.Encoding.UTF8.GetString(pollBuffer, 0, dataLen)}");
                        continue;
                    }

                    if (type == NetShiftCoreNative.FfiEventType.TransportError)
                    {
                        Debug.LogError($"[SteamNetworkTransport] Native transport error: {System.Text.Encoding.UTF8.GetString(pollBuffer, 0, dataLen)}");
                        _isActive = false;
                        continue;
                    }

                    var pending = new PendingFfiEvent { EventType = type, ConnectionId = connectionId };
                    if (type == NetShiftCoreNative.FfiEventType.PacketReceived)
                    {
                        if (dataLen < 0 || dataLen > pollBuffer.Length)
                        {
                            Debug.LogError($"[SteamNetworkTransport] Invalid data length from rust event: {dataLen}");
                            continue;
                        }
                        pending.Data = System.Buffers.ArrayPool<byte>.Shared.Rent(dataLen);
                        pending.DataLen = dataLen;
                        System.Runtime.InteropServices.Marshal.Copy((System.IntPtr)bufferPtr, pending.Data, 0, dataLen);
                    }
                    _pendingEvents.Enqueue(pending);
                }
            }

            while (_pendingEvents.TryDequeue(out var pending))
            {
                if (!_isActive)
                {
                    if (pending.Data != null) System.Buffers.ArrayPool<byte>.Shared.Return(pending.Data);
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
                    events.Add(TransportEvent.DataReceived(pending.ConnectionId, new System.ArraySegment<byte>(pending.Data, 0, pending.DataLen)));
                }
                else if (pending.Data != null)
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(pending.Data);
                }
            }
        }

        public override void Send(uint connectionId, System.ArraySegment<byte> data, SendMode mode)
        {
            if (!NetShiftCoreNative.IsBound || _nativeContext == 0) return;
            byte channelId = (mode & SendMode.Reliable) != 0 ? (byte)0 : (byte)1;
            unsafe
            {
                fixed (byte* ptr = data.Array)
                {
                    var payload = new NetShiftCoreNative.SendPacketEventPayload
                    {
                        ConnectionId = connectionId,
                        ChannelId = channelId,
                        DataPtr = ptr + data.Offset,
                        DataLen = data.Count
                    };
                    NetShiftCoreNative.SafeDispatch(_nativeContext, NetShiftCoreNative.FfiCommandType.SendPacket, &payload, sizeof(NetShiftCoreNative.SendPacketEventPayload), "SendPacket");
                }
            }
        }

        public override void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
        {
            Send(connectionId, new System.ArraySegment<byte>(ownedBuffer, 0, length), mode);
            System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
        }

        public override void Broadcast(System.ArraySegment<byte> data, SendMode mode)
        {
            // No native broadcast FFI command exists - RustNativeTransport does the same
            // per-connection Send loop for the same reason (broadcaster.rs addresses connections
            // individually through TransportProvider).
            foreach (var connectionId in _activeConnections)
            {
                Send(connectionId, data, mode);
            }
        }

        public override void Disconnect(uint connectionId)
        {
            if (!NetShiftCoreNative.IsBound || _nativeContext == 0) return;
            var payload = new NetShiftCoreNative.PeerEventPayload { ConnectionId = connectionId };
            unsafe
            {
                NetShiftCoreNative.SafeDispatch(_nativeContext, NetShiftCoreNative.FfiCommandType.DisconnectPeer, &payload, sizeof(NetShiftCoreNative.PeerEventPayload), "DisconnectPeer");
            }
        }

        public override float GetRoundTripTime(uint connectionId)
        {
            if (!NetShiftCoreNative.IsBound || _nativeContext == 0) return 0f;
            unsafe
            {
                float rtt = 0f, loss = 0f;
                if (NetShiftCoreNative.netshift_query_connection_quality(_nativeContext, connectionId, &rtt, &loss) > 0)
                {
                    return rtt;
                }
            }
            return 0f;
        }

        public override float GetPacketLoss(uint connectionId)
        {
            if (!NetShiftCoreNative.IsBound || _nativeContext == 0) return 0f;
            unsafe
            {
                float rtt = 0f, loss = 0f;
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

        private readonly Dictionary<uint, object> _tokens = new Dictionary<uint, object>();
        public override void SetConnectionToken(uint connectionId, object token) => _tokens[connectionId] = token;
        public override object GetConnectionToken(uint connectionId) => _tokens.TryGetValue(connectionId, out var t) ? t : null;
    }
}
