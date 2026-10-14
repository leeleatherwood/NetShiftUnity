// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using System;
using System.Collections.Generic;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;

using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation;
using BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics;

namespace BATTLEOVERRIDE.NetShift.LLAPI
{

    public abstract class NetShiftPeer : MonoBehaviour
    {

        public ITransport Transport { get; private set; }


        public NetShiftConfig Config { get; private set; }

        public TickManager Tick { get; private set; }

        public INetShiftPrefabRegistry Prefabs { get; set; }

        public event Action<uint> OnTickEvent;

        public NetShiftEntityRegistry NetShiftEntities { get; private set; }

        public MessageRouter Router { get; private set; }

        /// <summary>
        /// The host-migration fencing token this peer stamps into every datagram it sends, and
        /// raises whenever it sees a newer one arrive — see
        /// <c>docs/NetShift_Migration_And_Transfer_Plan.md</c> §2.2 and <c>wire::ENVELOPE_BYTES</c>.
        /// </summary>
        /// <remarks>
        /// The core owns the value (the Rust snapshot broadcaster stamps it too, from inside the
        /// parallel packing loop) and this is a per-tick cache of it. Cached rather than queried
        /// per message because a peer sends many messages per tick and the working agreement budgets
        /// roughly one FFI call per peer per tick — a boundary crossing per sub-message would be an
        /// order of magnitude past that for a value that cannot change mid-tick from this side.
        /// <para>
        /// 0 means no authority has been established, which is what every peer reports until a
        /// migration happens. It is a legal value on the wire, not a sentinel for "unset".
        /// </para>
        /// </remarks>
        public uint AuthorityGeneration { get; private set; }

        /// <summary>
        /// Re-reads <see cref="AuthorityGeneration"/> from the core. Called once per tick, before
        /// anything frames a datagram.
        /// </summary>
        protected void RefreshAuthorityGeneration()
        {
            if (!NetShiftCoreNative.IsBound || NativeContext == 0) return;
            AuthorityGeneration = NetShiftCoreNative.netshift_authority_generation_get(NativeContext);
        }

        /// <summary>
        /// Offers <paramref name="candidate"/> to the core's monotonic fence, returning true when
        /// this peer has just been superseded by it.
        /// </summary>
        /// <remarks>
        /// Fires exactly once per genuine advance, so a caller can drive demotion straight off the
        /// return value. Every inbound datagram's generation goes through here.
        /// </remarks>
        protected bool RaiseAuthorityGeneration(uint candidate)
        {
            if (!NetShiftCoreNative.IsBound || NativeContext == 0) return false;
            bool superseded = NetShiftCoreNative.netshift_authority_generation_raise(NativeContext, candidate) > 0;
            if (superseded) AuthorityGeneration = candidate;
            return superseded;
        }

        /// <summary>
        /// This peer's native context handle, or 0 when the native library is not bound.
        ///
        /// <para>Created in <see cref="Initialize"/> and destroyed in <see cref="Shutdown"/>. Every
        /// native call this peer or anything it owns makes passes this as its first argument, so a
        /// co-hosted server and client - host mode, and every in-process integration test - address
        /// two separate sets of native state instead of sharing one.</para>
        ///
        /// <para>That is what retired the <c>isServer</c> byte the <c>netshift_rtt_*</c> exports
        /// used to take. The native estimator keyed by (role, connection id) because both peers key
        /// by connection id and a client uses id 0 for its single server link, so without a
        /// discriminator the host's own client consumed the server's outstanding pings. The
        /// discriminator was standing in for instance identity; this is instance identity.</para>
        ///
        /// <para>0 is never a valid handle, and every call site is written so that a 0 is a no-op
        /// rather than a wild native call.</para>
        /// </summary>
        public ulong NativeContext { get; private set; }

        public HitboxRewinder Rewinder { get; private set; }

        public NetworkStats Stats { get; private set; }

        public INetworkLogger Logger { get; private set; }

        public abstract bool IsServer { get; }

        public abstract bool IsClient { get; }

        public bool IsRunning { get; protected set; }

        public uint LocalConnectionId { get; internal set; }

        protected readonly List<TransportEvent> transportEvents = new List<TransportEvent>(128);

        private TickOutputBuffer outputBuffer;

        // Gauge labels are constant per peer. Interpolating them inline ran String.Concat 24x per tick, which
        // showed up as a measurable slice of the per-frame GC allocation.
        private string _gaugeBytesSent, _gaugeBytesRecv, _gaugeMsgsSent, _gaugeMsgsRecv, _gaugeEntities, _gaugeRttMs;

        // PingMessage/PongMessage are classes, so `new` on send and Activator.CreateInstance on receive both
        // allocated. They are produced and consumed synchronously on the main thread within a single call, so
        // one reusable instance each is safe and removes the allocation entirely.
        private readonly Messages.PingMessage _pingMessage = new Messages.PingMessage();
        private readonly Messages.PongMessage _pongMessage = new Messages.PongMessage();
        private readonly Serialization.NetDataReader _systemReader = new Serialization.NetDataReader();

        // Message types whose handler exception has already been reported in full.
        private readonly HashSet<MessageType> _reportedHandlerExceptions = new HashSet<MessageType>();

        private void CacheGaugeLabels()
        {
            string role = IsServer ? "server" : "client";
            _gaugeBytesSent = $"netshift_{role}_bytes_sent_ps";
            _gaugeBytesRecv = $"netshift_{role}_bytes_recv_ps";
            _gaugeMsgsSent = $"netshift_{role}_msgs_sent_ps";
            _gaugeMsgsRecv = $"netshift_{role}_msgs_recv_ps";
            _gaugeEntities = $"netshift_{role}_entities";
            _gaugeRttMs = $"netshift_{role}_rtt_ms";
        }

        [ThreadStatic]
        private static NetDataWriter _sharedWriterInstance;

        private static NetDataWriter SharedWriter 
        {
            get 
            {
                if (_sharedWriterInstance == null) _sharedWriterInstance = new NetDataWriter();
                return _sharedWriterInstance;
            }
        }

        public virtual void Initialize(ITransport transport, NetShiftConfig config, INetworkLogger logger = null)
        {
            Config = config?.Clone() ?? new NetShiftConfig();
            
            // Security Pipeline removed for Rust native encryption
            if (_logCallbackDelegate == null)
            {
                _logCallbackDelegate = OnNativeLogReceived;
            }
            NetShiftCoreNative.LoadNativeLibrary();
            if (NetShiftCoreNative.IsBound)
            {
                var fp = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_logCallbackDelegate);
                // Deliberately handle-free: the log sink is process-wide, and the native panic
                // guard reports through it on paths where the context lookup itself failed.
                NetShiftCoreNative.netshift_register_log_callback(fp);
            }

            // One native context per peer, for this peer's whole lifetime. Re-Initialize without a
            // Shutdown would otherwise leak the previous one, so the old handle goes first.
            if (NativeContext != 0)
            {
                NetShiftCoreNative.DestroyContext(NativeContext);
                NativeContext = 0;
            }
            NativeContext = NetShiftCoreNative.CreateContext();
            if (NetShiftCoreNative.IsBound && NativeContext == 0)
            {
                UnityEngine.Debug.LogError("[NetShift] Could not create a native context - the native context table is full. This peer will run with no native state at all.");
            }

            // A fresh context starts clean, so this is belt-and-braces rather than load-bearing
            // now - but Initialize is also reachable on a peer whose context survived (the branch
            // above only fires on re-Initialize), and a match restarted in-process resets its tick
            // counter to 0 while native state would not, which previously underflowed the AOI LOD
            // comparison.
            if (NativeContext != 0)
            {
#if UNITY_EDITOR
                NetShiftCoreNative.netshift_reset_replication_state?.Invoke(NativeContext);
#else
                NetShiftCoreNative.netshift_reset_replication_state(NativeContext);
#endif
            }

            Transport = transport ?? throw new ArgumentNullException(nameof(transport));
            // Before StartServer/ConnectClient, which is where the native transport first needs it.
            (Transport as BATTLEOVERRIDE.NetShift.LLAPI.Transport.NetShiftTransport)?.BindNativeContext(NativeContext);
            Logger = logger ?? new UnityNetworkLogger();

            Tick = new TickManager(Config);
            CacheGaugeLabels();

            NetShiftEntities = new NetShiftEntityRegistry(NativeContext);
            Router = new MessageRouter();
            Router.Configure(Config.ContentFilter);
            Router.OnUnknownMessageType += HandleUnknownMessageType;
            Router.OnAuthorityGenerationReceived += HandleAuthorityGenerationReceived;
            Router.ShouldDropSupersededDatagram = (_, generation) =>
                EvaluateAuthority(generation) == AuthorityVerdict.Ignore;
            Router.OnHandlerException += (msgType, ex) =>
            {
                // A handler that throws on every packet used to format a full exception and stack trace on
                // every packet - ~80KB/frame, dwarfing the bug that caused the throw. Report the first
                // occurrence per message type in full, then stay quiet.
                if (_reportedHandlerExceptions.Add(msgType))
                {
                    Logger.Error($"Exception during handler execution for message {msgType}: {ex}. " +
                                 "Further exceptions for this message type will be suppressed.");
                }
            };
            Stats = new NetworkStats();
            // How many distinct peers this one can address in a single tick. For a server that is
            // its connection ceiling; for a client it is the number of authorities it can hold at
            // once, which is more than one only because a handoff overlaps the old and the new.
            int directedSlots;
            if (Config is NetShiftServerConfig serverConfig) directedSlots = serverConfig.MaxConnections;
            else if (Config is NetShiftClientConfig clientConfig)
                directedSlots = UnityEngine.Mathf.Max(1, clientConfig.MaxSimultaneousAuthorities);
            else directedSlots = 1;
            outputBuffer = new TickOutputBuffer(this, directedSlots);

            Rewinder = GetComponent<HitboxRewinder>();
            if (Rewinder == null)
                Rewinder = gameObject.AddComponent<HitboxRewinder>();
            // The rewinder's own Awake cannot do this: MonoBehaviour Awake ordering between two
            // components is not defined, and it can run before NativeContext exists.
            Rewinder.BindNativeContext(NativeContext);

            RegisterInternalHandlers();
            OnInitialized();

            Logger.Info($"NetShift {(IsServer ? "Server" : "Client")} initialized. " +
                        $"TickRate={UnityEngine.Mathf.RoundToInt(1f / UnityEngine.Time.fixedDeltaTime)}, Transport={Transport.TransportName}");
        }

        public virtual void Shutdown()
        {
            bool wasRunning = IsRunning;
            IsRunning = false;

            if (wasRunning)
            {
                Transport?.Shutdown();
                for (int i = 0; i < transportEvents.Count; i++)
                {
                    transportEvents[i].Dispose();
                }
                transportEvents.Clear();
                OnShutdown();
            }

            if (NetShiftEntities != null)
            {
                foreach (var entity in NetShiftEntities.All)
                {
                    if (entity != null && entity.gameObject != null)
                    {
                        Destroy(entity.gameObject);
                    }
                }
                NetShiftEntities.Dispose();
                NetShiftEntities = null;
            }

            outputBuffer?.Dispose();
            outputBuffer = null;

            // Last, and unconditional: this releases the native transport (and with it the bound
            // UDP socket and its tokio runtime), the lag-compensation history and the replication
            // table. Shutdown is reachable from OnDestroy AND OnApplicationQuit, so it has to
            // tolerate arriving twice - DestroyContext reports false on an already-dead handle
            // rather than throwing.
            if (NativeContext != 0)
            {
                NetShiftCoreNative.DestroyContext(NativeContext);
                NativeContext = 0;
            }
        }

        protected virtual void FixedUpdate()
        {
            if (!IsRunning) return;

            ExecuteTick();
            PostTick();
        }

        public void PlaybackTick()
        {
            if (!IsRunning) return;
            ExecuteTick();
            PostTick();
        }

        /// <summary>
        /// Arena (r92): drains the transport between fixed ticks, so datagrams that land mid-tick (gameplay input and
        /// snapshots) are dispatched within the frame instead of waiting up to one fixed step, and sends output queued since
        /// the last tick. The tick counter, pings, timeouts and per-tick bookkeeping still advance only in ExecuteTick.
        /// </summary>
        public void PollBetweenTicks()
        {
            if (!IsRunning) return;
            Transport.Poll(transportEvents);
            ProcessTransportEvents();
            if (!IsRunning || outputBuffer == null) return; // a handler shut this peer down mid-poll
            FlushOutputBuffers();
            outputBuffer.Clear();
        }

        /// <summary>
        /// Per-tick work that runs after <see cref="ExecuteTick"/> has executed and advanced the
        /// tick. Empty on the base peer; NetShiftServer overrides it to broadcast snapshots.
        ///
        /// This exists so FixedUpdate and PlaybackTick drive an identical code path. The server's
        /// post-tick work used to live inline in its FixedUpdate override, so anything stepping
        /// ticks through PlaybackTick - every test, MatchPlayback, and the entire performance
        /// suite - never broadcast a snapshot at all: no test could observe AOI or despawn, and
        /// the benchmarks measured an empty tick.
        /// </summary>
        protected virtual void PostTick() { }

        /// <summary>
        /// Moves a freshly spawned or recycled entity into this peer's isolated physics scene, if
        /// one is in use. No-op by default and whenever UseIsolatedPhysicsScene is off, in which
        /// case entities stay in the default scene.
        ///
        /// Called from NetShiftEntity's initialize paths, which also run on pool reuse — a recycled
        /// entity would otherwise silently revert to the default scene and stop colliding with its
        /// peers. Unity can only move root objects, so the entity's transform root is moved.
        /// </summary>
        public virtual void MoveIntoSimulationScene(UnityEngine.GameObject go) { }

        /// <summary>
        /// Reports a datagram carrying a message type nothing is registered to handle, when
        /// ContentFilterConfig.RejectUnknownMessageTypes is set.
        ///
        /// MessageRouter raised this event but nothing subscribed, so the config flag read but had
        /// no observable effect either way. Logging first occurrence per type keeps a peer spraying
        /// unknown types from turning the log into the denial of service.
        /// </summary>
        private readonly System.Collections.Generic.HashSet<MessageType> _reportedUnknownTypes =
            new System.Collections.Generic.HashSet<MessageType>();

        protected void HandleUnknownMessageType(uint senderConnectionId, MessageType type)
        {
            if (!_reportedUnknownTypes.Add(type)) return;
            Logger.Warning($"[NetShift] Peer {senderConnectionId} sent unregistered message type {type} ({(int)type}). Further occurrences of this type will not be logged.");
        }

        /// <summary>
        /// Runs one network tick and advances the counter. Protected rather than private because
        /// NetShiftClient drives it from a rate-scaled accumulator instead of one-per-FixedUpdate.
        /// </summary>
        /// <summary>
        /// Raised when this peer learns it has been superseded by a newer authority. Mandatory
        /// demotion, not a policy choice — see <see cref="AuthorityVerdict.Demote"/>.
        /// </summary>
        public event Action<uint> OnSuperseded;

        /// <summary>What the core says to do with a datagram, given the generation it carried.</summary>
        protected enum AuthorityVerdict
        {
            Accept = 0,
            Ignore = 1,
            Demote = 2,
        }

        /// <summary>
        /// Every inbound datagram's fencing token, from <see cref="MessageRouter"/>. Applies the
        /// fence (<c>authority::fence</c> in the core) rather than merely recording the value.
        /// </summary>
        /// <remarks>
        /// The generation is raised only on Accept and Demote, never on Ignore — a peer about to
        /// discard a datagram must not adopt the generation stamped on it, or a single stale packet
        /// would drag its idea of the current authority backwards.
        /// </remarks>
        protected virtual void HandleAuthorityGenerationReceived(uint senderConnectionId, uint generation)
        {
            var verdict = EvaluateAuthority(generation);
            switch (verdict)
            {
                case AuthorityVerdict.Ignore:
                    // The sender has been superseded. Dropping the whole datagram is the caller's
                    // job (see ShouldDropInbound); nothing to record here.
                    return;

                case AuthorityVerdict.Demote:
                    RaiseAuthorityGeneration(generation);
                    OnSuperseded?.Invoke(generation);
                    return;

                default:
                    RaiseAuthorityGeneration(generation);
                    return;
            }
        }

        /// <summary>
        /// Asks the core what to do with a datagram carrying <paramref name="generation"/>.
        /// </summary>
        protected AuthorityVerdict EvaluateAuthority(uint generation)
        {
            if (!NetShiftCoreNative.IsBound || NativeContext == 0) return AuthorityVerdict.Accept;
            return (AuthorityVerdict)NetShiftCoreNative.netshift_authority_evaluate_inbound(
                NativeContext, generation, IsServer ? 1 : 0);
        }

        protected void ExecuteTick()
        {
            using var _ = StatShift.Measure(IsServer ? "netshift_server_tick_execution" : "netshift_client_tick_execution");

            // Before anything frames a datagram this tick: the core owns this value and the
            // broadcaster stamps it from the Rust side, so the managed cache has to agree.
            RefreshAuthorityGeneration();

            Stats.UpdatePerSecondStats(UnityEngine.Time.unscaledTime);
            Stats.ResetTickCounters();
            Stats.CurrentTick = Tick.CurrentTick;
            Stats.ServerTime = Tick.ServerTime;
            Stats.NetShiftEntityCount = NetShiftEntities.Count;
            Stats.HitboxTimelineCount = Rewinder.RegisteredCount;

            StatShift.SetGauge(_gaugeBytesSent, Stats.BytesSentPerSecond);
            StatShift.SetGauge(_gaugeBytesRecv, Stats.BytesReceivedPerSecond);
            StatShift.SetGauge(_gaugeMsgsSent, Stats.MessagesSentPerSecond);
            StatShift.SetGauge(_gaugeMsgsRecv, Stats.MessagesReceivedPerSecond);
            StatShift.SetGauge(_gaugeEntities, Stats.NetShiftEntityCount);
            
            float avgRtt = 0f;
            int rttCount = 0;
            if (IsServer)
            {
                // Sourced from peer.RoundTripTime (NetShiftServer.SampleRoundTripTimes'
                // sole write) rather than RttMonitor, so this gauge agrees with whatever
                // lag compensation is actually using instead of tracking a second,
                // independent RTT estimate.
                var connections = ((NetShiftServer)this).Connections;
                if (connections != null)
                {
                    foreach (var peer in connections.All)
                    {
                        if (peer.RoundTripTime < 0f) continue; // not yet sampled
                        avgRtt += peer.RoundTripTime;
                        rttCount++;
                    }
                }
            }
            else if (NetShiftCoreNative.IsBound && NativeContext != 0)
            {
                avgRtt = NetShiftCoreNative.netshift_rtt_get(NativeContext, 0);
                rttCount = 1;
            }
            if (rttCount > 0) avgRtt /= rttCount;
            Stats.AverageRTT = avgRtt;
            
            StatShift.SetGauge(_gaugeRttMs, Stats.AverageRTT * 1000.0);
            if (IsServer) StatShift.SetGauge("netshift_server_connections", Stats.ConnectionCount);

            Transport.Poll(transportEvents);
            ProcessTransportEvents();

            // Cheap enough to call unconditionally every tick (recording.rs's note is a no-op
            // when no recorder is active) - stamps the tick an asynchronously-arriving inbound
            // packet or lifecycle event gets recorded against. One call site for both server and
            // client, since both drive their tick loop through here.
            if (NetShiftCoreNative.IsBound && NativeContext != 0)
                NetShiftCoreNative.netshift_recording_note_tick(NativeContext, Tick.CurrentTick);

            OnTickEvent?.Invoke(Tick.CurrentTick);
            OnTick(Tick.CurrentTick);

            // Pings are queued AFTER OnTick on purpose. The server's ack frame (LastExecutedInputTick) is
            // advanced inside OnTick -> ProcessPeerInputs, and a datagram carries a single envelope ack for
            // all of its sub-messages. Queueing a Ping first would stamp the whole datagram - including the
            // Ack message - with the pre-increment value, which clients then use to size their replay window.
            SendPings();

            FlushOutputBuffers();

            outputBuffer.Clear();

            Tick.Advance();
        }

        /// <summary>
        /// The connection a non-server peer treats as its authority. 0 for a peer that has no
        /// concept of one; <c>NetShiftClient.ServerConnectionId</c> for a client.
        /// </summary>
        /// <remarks>
        /// Exists because <see cref="SendPings"/> addressed a literal 0, which was true for a
        /// client's whole life until migration made it not: after a handoff the authority is on a
        /// different multiplex backend, so a client went on pinging — and keying its RTT estimate
        /// to — a connection that had just been torn down. The read side already used
        /// <c>ServerConnectionId</c>, so the two halves of the same measurement disagreed.
        /// </remarks>
        protected virtual uint AuthorityConnectionId => 0;

        private void SendPings()
        {
            if (!NetShiftCoreNative.IsBound || NativeContext == 0) return;

            float now = UnityEngine.Time.unscaledTime;
            ulong ctx = NativeContext;

            if (IsServer)
            {
                var connections = ((NetShiftServer)this).Connections;
                if (connections == null) return;

                foreach (var peer in connections.All)
                {
                    if (NetShiftCoreNative.netshift_rtt_should_send_ping(ctx, peer.ConnectionId, now) == 0) continue;
                    _pingMessage.Sequence = NetShiftCoreNative.netshift_rtt_record_ping_sent(ctx, peer.ConnectionId, now);
                    SendMessage(peer.ConnectionId, Messages.MessageType.Ping, _pingMessage, SendMode.Unreliable);
                }
            }
            else
            {
                uint authority = AuthorityConnectionId;
                if (NetShiftCoreNative.netshift_rtt_should_send_ping(ctx, authority, now) == 0) return;
                _pingMessage.Sequence = NetShiftCoreNative.netshift_rtt_record_ping_sent(ctx, authority, now);
                SendMessage(authority, Messages.MessageType.Ping, _pingMessage, SendMode.Unreliable);
            }
        }

        protected virtual void ProcessTransportEvents()
        {
            for (int i = 0; i < transportEvents.Count; i++)
            {
                var evt = transportEvents[i];

                switch (evt.Type)
                {
                    case TransportEventType.Connected:
                        OnPeerConnected(evt.ConnectionId);
                        break;

                    case TransportEventType.Disconnected:
                        OnPeerDisconnected(evt.ConnectionId);
                        break;

                    case TransportEventType.DataReceived:
                        Stats.BytesReceivedThisTick += evt.Data.Count;
                        Stats.TotalBytesReceived += evt.Data.Count;
                        int messageCount = Router.RouteAll(evt.UserToken, evt.ConnectionId, evt.Data);
                        Stats.MessagesReceivedThisTick += messageCount;
                        if (evt.Data.Array != null)
                        {
                            evt.Dispose();
                        }
                        break;
                }
            }
        }

        protected void HandlePing(object senderToken, uint connectionId, ArraySegment<byte> payload)
        {
            _systemReader.SetSource(payload.Array, payload.Offset, payload.Offset + payload.Count);
            _pingMessage.Deserialize(_systemReader);

            _pongMessage.Sequence = _pingMessage.Sequence;
            SendMessage(connectionId, Messages.MessageType.Pong, _pongMessage, SendMode.Unreliable);
        }

        protected void HandlePong(object senderToken, uint connectionId, ArraySegment<byte> payload)
        {
            _systemReader.SetSource(payload.Array, payload.Offset, payload.Offset + payload.Count);
            _pongMessage.Deserialize(_systemReader);

            var msg = _pongMessage;
            // netshift_rtt_record_pong rejects any Sequence that does not match the single
            // outstanding Ping this connection was sent - a forged or replayed Pong
            // leaves the tracked RTT untouched. This tracked value is diagnostic/ping-
            // cadence bookkeeping only now - peer.RoundTripTime (what lag compensation
            // actually reads) has a single writer, NetShiftServer.SampleRoundTripTimes,
            // sourced from the transport's own RTT tracking rather than this app-level
            // ping/pong. Two independent writers to the same field let whichever last
            // happened to run "win" on a given tick, with no defined winner.
            if (!NetShiftCoreNative.IsBound || NativeContext == 0) return;
            float maxRttSeconds = Config != null ? Config.MaxCompensatedRttSeconds : 1.0f;
            NetShiftCoreNative.netshift_rtt_record_pong(
                NativeContext, connectionId, msg.Sequence, UnityEngine.Time.unscaledTime, maxRttSeconds);
        }

        protected virtual uint GetAckFrame(uint connectionId) => 0;

        // Oversized reliable application messages use the transport's fragmentation pipeline,
        // after any queued messages on the same channel. This preserves admission ordering
        // without putting a fragmented payload into the MTU-bounded tick buffer.
        public void SendMessageAfterQueued<T>(uint connectionId, MessageType type, T message, SendMode mode) where T : INetSerializable
        {
            if ((mode & SendMode.Reliable) == 0) throw new ArgumentException("Ordered fragmented messages require reliable delivery.", nameof(mode));
            outputBuffer.FlushDirected(connectionId, mode & ~SendMode.Immediate);
            SendMessage(connectionId, type, message, mode | SendMode.Immediate);
        }

        public void SendMessage<T>(uint connectionId, MessageType type, T message, SendMode mode) where T : INetSerializable
        {
            var writer = SharedWriter;
            writer.Reset();
            NetShiftSerializer.Serialize(writer, message);
            var payload = new ArraySegment<byte>(writer.Data, 0, writer.Length);

            if ((mode & SendMode.Immediate) != 0)
            {
                int reqSize = MessageHeader.HEADER_SIZE + payload.Count;
                byte[] immediateBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(reqSize);
                try
                {
                    int totalLen = MessageHeader.Write(
                        immediateBuffer,
                        0,
                        type,
                        Tick.CurrentTick,
                        GetAckFrame(connectionId),
                        AuthorityGeneration,
                        payload
                    );
                    Transport.Send(connectionId, new ArraySegment<byte>(immediateBuffer, 0, totalLen), mode);
                    Stats.BytesSentThisTick += totalLen;
                    Stats.TotalBytesSent += totalLen;
                    Stats.MessagesSentThisTick++;
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(immediateBuffer);
                }
            }
            else
            {
                outputBuffer.QueueDirected(connectionId, type, Tick.CurrentTick, GetAckFrame(connectionId), payload, mode);
                Stats.MessagesSentThisTick++;
            }
        }

        public void SendMessage(uint connectionId, MessageType type, SendMode mode)
        {
            if ((mode & SendMode.Immediate) != 0)
            {
                int reqSize = MessageHeader.HEADER_SIZE;
                byte[] immediateBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(reqSize);
                try
                {
                    int totalLen = MessageHeader.Write(
                        immediateBuffer,
                        0,
                        type,
                        Tick.CurrentTick,
                        GetAckFrame(connectionId),
                        AuthorityGeneration,
                        default
                    );
                    Transport.Send(connectionId, new ArraySegment<byte>(immediateBuffer, 0, totalLen), mode);
                    Stats.BytesSentThisTick += totalLen;
                    Stats.TotalBytesSent += totalLen;
                    Stats.MessagesSentThisTick++;
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(immediateBuffer);
                }
            }
            else
            {
                outputBuffer.QueueDirected(connectionId, type, Tick.CurrentTick, GetAckFrame(connectionId), default, mode);
                Stats.MessagesSentThisTick++;
            }
        }

        public void BroadcastMessage<T>(MessageType type, T message, SendMode mode) where T : INetSerializable
        {
            var writer = SharedWriter;
            writer.Reset();
            NetShiftSerializer.Serialize(writer, message);
            var payload = new ArraySegment<byte>(writer.Data, 0, writer.Length);

            if ((mode & SendMode.Immediate) != 0)
            {
                int reqSize = MessageHeader.HEADER_SIZE + payload.Count;
                byte[] immediateBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(reqSize);
                try
                {
                    int totalLen = MessageHeader.Write(
                        immediateBuffer,
                        0,
                        type,
                        Tick.CurrentTick,
                        0,
                        AuthorityGeneration,
                        payload
                    );
                    Transport.Broadcast(new ArraySegment<byte>(immediateBuffer, 0, totalLen), mode);
                    Stats.BytesSentThisTick += totalLen;
                    Stats.TotalBytesSent += totalLen;
                    Stats.MessagesSentThisTick++;
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(immediateBuffer);
                }
            }
            else
            {
                outputBuffer.QueueBroadcast(type, Tick.CurrentTick, 0, payload, mode);
                Stats.MessagesSentThisTick++;
            }
        }

        public void BroadcastMessage(MessageType type, SendMode mode)
        {
            if ((mode & SendMode.Immediate) != 0)
            {
                // HEADER_SIZE, not ENVELOPE_HEADER_SIZE: a payloadless datagram is still an envelope
                // PLUS a sub-message header. Renting 8 only ever worked because ArrayPool rounds up
                // to 16, which is luck, not a guarantee.
                byte[] immediateBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(MessageHeader.HEADER_SIZE);
                try
                {
                    int totalLen = MessageHeader.Write(
                        immediateBuffer,
                        0,
                        type,
                        Tick.CurrentTick,
                        0,
                        AuthorityGeneration,
                        default
                    );
                    Transport.Broadcast(new ArraySegment<byte>(immediateBuffer, 0, totalLen), mode);
                    Stats.BytesSentThisTick += totalLen;
                    Stats.TotalBytesSent += totalLen;
                    Stats.MessagesSentThisTick++;
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(immediateBuffer);
                }
            }
            else
            {
                outputBuffer.QueueBroadcast(type, Tick.CurrentTick, 0, default, mode);
                Stats.MessagesSentThisTick++;
            }
        }

        private void FlushOutputBuffers()
        {
            outputBuffer.FlushAll();
        }

        protected virtual void OnInitialized() { }

        protected virtual void OnShutdown() { }

        protected abstract void OnTick(uint tick);

        protected abstract void OnPeerConnected(uint connectionId);

        protected abstract void OnPeerDisconnected(uint connectionId);

        protected abstract void RegisterInternalHandlers();

        protected virtual void OnDestroy()
        {
            Shutdown();
        }

        protected virtual void OnApplicationQuit()
        {
            Shutdown();
        }

        private static NetShiftCoreNative.LogCallbackDelegate _logCallbackDelegate;

        [AOT.MonoPInvokeCallback(typeof(NetShiftCoreNative.LogCallbackDelegate))]
        private static void OnNativeLogReceived(int level, string message)
        {
            // Level mappings: 3 = Error, 2 = Warning, other = Info.
            // These match standard logging severities passed from the native Rust core.
            switch (level)
            {
                case 3:
                    UnityEngine.Debug.LogError($"[NetShift Core] {message}");
                    break;
                case 2:
                    UnityEngine.Debug.LogWarning($"[NetShift Core] {message}");
                    break;
                default:
                    UnityEngine.Debug.Log($"[NetShift Core] {message}");
                    break;
            }
        }
    }
}

