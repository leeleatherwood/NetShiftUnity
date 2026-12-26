// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Internal;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using System;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using System.Collections.Generic;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using Unity.Collections;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;

using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

using BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.LLAPI
{
    public class NetShiftClient : NetShiftPeer
    {
        public static NetShiftClient Instance { get; private set; }

        protected override void OnInitialized()
        {
            Instance = this;
            
            // Ensure PredictionManager exists for batched prediction and local physics
            if (NetShiftPredictionManager.Instance == null)
            {
                var go = new GameObject("NetShiftPredictionManager");
                go.AddComponent<NetShiftPredictionManager>();
                UnityEngine.Object.DontDestroyOnLoad(go);
            }
            NetShiftPredictionManager.Instance.RegisterClient(this);
        }

        protected override void OnShutdown()
        {
            if (Instance == this) Instance = null;
            if (_inputBuffer != null)
            {
                _inputBuffer.Clear();
            }

            for (int i = 0; i < transportEvents.Count; i++)
            {
                transportEvents[i].Dispose();
            }
            transportEvents.Clear();

            if (NetShiftPredictionManager.Instance != null)
            {
                NetShiftPredictionManager.Instance.UnregisterClient(this);
            }
        }

        public override bool IsServer => false;
        public override bool IsClient => true;

        public bool IsAuthenticated { get; private set; }
        internal void SetAuthenticated(bool value) => IsAuthenticated = value;
        /// <summary>
        /// The connection id this client addresses its current authority by.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Zero for a client on a single transport, which is every client outside a handoff — a
        /// bare transport names its one connection 0, and a <see cref="Transport.MultiplexTransport"/>
        /// on backend 0 encodes to <c>(0 &lt;&lt; 24) | 0</c>, which is also 0. So the value is
        /// unchanged in the ordinary case and no call site behaves differently today.
        /// </para>
        /// <para>
        /// It is a variable rather than the constant it used to be because a handoff makes it one:
        /// during the overlap window this client holds connections to both the old authority and
        /// the new one, and "the server" stops being a fixed address. It moves to the new backend's
        /// encoded id when the handoff completes
        /// (<c>docs/NetShift_Migration_And_Transfer_Plan.md</c> §1.2).
        /// </para>
        /// </remarks>
        public uint ServerConnectionId { get; private set; }

        /// <summary>A client's authority is whichever connection currently serves it.</summary>
        protected override uint AuthorityConnectionId => ServerConnectionId;

        /// <summary>
        /// Repoints this client at a new authority connection. Called by the handoff state machine
        /// once the new authority has accepted the connection, never speculatively — everything
        /// that addresses the server (input, acks, RTT sampling, the clock) follows this in the
        /// same instant, so moving it before the new side is ready would silently send a tick's
        /// traffic into a connection that cannot answer.
        /// </summary>
        internal void SetServerConnectionId(uint connectionId) => ServerConnectionId = connectionId;
        public float RoundTripTime { get; private set; }

        public NetShiftClientConfig ClientConfig => (NetShiftClientConfig)base.Config;

        /// <summary>
        /// Moves a spawned or recycled entity into the prediction replay scene when one is in use.
        /// All networked entities go in, not just predicted ones, so that a predicted character
        /// still collides with the remote entities around it during replay.
        /// </summary>
        public override void MoveIntoSimulationScene(UnityEngine.GameObject go)
        {
            if (ClientConfig == null || !ClientConfig.UseIsolatedPhysicsScene) return;
            if (NetShiftPredictionManager.Instance == null) return;
            NetShiftPredictionManager.Instance.MoveToLocalScene(go);
        }

        public event Action OnConnectedToServer;
        public event Action<ArraySegment<byte>> OnAuthenticated;
        public event Action<string> OnDisconnected;
        public event Action<ArraySegment<byte>, uint> OnStateSnapshotReceived;
        


        internal void InvokeOnStateSnapshotReceived(ArraySegment<byte> remainder, uint serverTick)
        {
            OnStateSnapshotReceived?.Invoke(remainder, serverTick);
        }

        public event Action<ArraySegment<byte>, uint> OnGameEventReceived;
        /// <summary>
        /// Fired when an entity spawn payload is received and the entity is fully instantiated.
        /// Provides the NetShiftEntity and the custom byte[] SpawnData.
        /// </summary>
        
        /// <summary>
        /// Fired when the server instructs the client to destroy a specific entity.
        /// </summary>
        
        /// <summary>
        /// Fired when the server forces the player to disconnect (e.g., ban, timeout).
        /// </summary>
        public event Action<string> OnKicked;

        public uint LatestServerTickReceived { get; private set; }
        public uint LatestAckTickReceived { get; private set; }
        /// <summary>
        /// The ack tick resolved for the most recently APPLIED snapshot.
        /// Unlike LatestAckTickReceived (which is pushed forward by Ack messages from later server ticks),
        /// this value corresponds to the LastExecutedInputTick at the exact server tick of the snapshot.
        /// </summary>
        public uint LatestSnapshotAckTick { get; private set; }

        /// <summary>
        /// The server tick of the most recently APPLIED snapshot, i.e. the tick whose authoritative state is
        /// sitting in the entity state buffers right now.
        ///
        /// Reconciliation MUST key off this rather than <see cref="LatestServerTickReceived"/>. The latter is
        /// advanced by any inbound datagram (per-tick Acks, Ping/Pong), so pairing it with LatestSnapshotAckTick
        /// yields a state tick and an ack tick that came from different snapshots. Because the replay window is
        /// (ackTick, currentTick), a mismatched pair replays inputs the server already consumed on top of a state
        /// that already contains them - the client drifts ahead of the server proportionally to its speed and
        /// snaps back the moment the pair realigns.
        ///
        /// This field and LatestSnapshotAckTick are only ever written together, and only once the snapshot has
        /// actually been accepted, so they are coherent by construction.
        /// </summary>
        public uint LatestSnapshotServerTick { get; private set; }

        // Ring buffer to store ackFrame values from Ack messages, indexed by server tick.
        // Only backs TryResolveSnapshotAckTick's fallback path (the primary path uses the
        // ack stamped directly into the snapshot envelope) - 256 ticks is ~4.27s at 60Hz,
        // uncomfortably close to a genuinely bad-latency join; 512 (~8.5s) gives more
        // margin at negligible cost (two more uint[256] arrays, 1KB each).
        private const int ACK_HISTORY_SIZE = 512;
        private uint[] _ackHistory = new uint[ACK_HISTORY_SIZE];
        private uint[] _ackHistoryTicks = new uint[ACK_HISTORY_SIZE]; // server ticks for validation

        public override void Initialize(ITransport transport, NetShiftConfig config, INetworkLogger logger = null)
        {
            if (config == null) config = new NetShiftClientConfig();
            else if (!(config is NetShiftClientConfig)) throw new ArgumentException("NetShiftClient requires NetShiftClientConfig");
            _authenticatedConnections.Clear();
            base.Initialize(transport, config, logger);

            if (Prefabs == null)
            {
                Logger.Warning("[NetShift] Client connecting with a null Prefabs registry. Replicated spawn requests will fail.");
            }

            if (ClientConfig.PlayerId == 0)
            {
                byte[] buffer = new byte[8];
                new System.Random().NextBytes(buffer);
                ClientConfig.PlayerId = System.Math.Max(1, System.BitConverter.ToUInt64(buffer, 0));
            }
            if (ClientConfig.SessionToken == System.Guid.Empty)
            {
                ClientConfig.SessionToken = System.Guid.NewGuid();
            }

            // Hand the native clock controller its tuning. Once, and here specifically: base
            // .Initialize calls netshift_reset_replication_state, which drops every piece of
            // per-session timing state including this controller, so configuring any earlier would
            // be undone.
            //
            // Tick.TickDeltaTime is Time.fixedDeltaTime - the duration of one simulation tick, and
            // the only thing the core needs to turn a measured RTT into ticks. Configured once
            // rather than re-sent per sample, so a project that changes its fixed timestep after
            // Initialize has to re-Initialize to be believed.
            if (NetShiftCoreNative.IsBound && NativeContext != 0)
            {
                NetShiftCoreNative.netshift_clock_configure(
                    NativeContext,
                    Tick.TickDeltaTime,
                    ClientConfig.TargetInputLeadTicks,
                    ClockEstimateAlpha,
                    MaxTickRateCorrection,
                    ClockHardSnapTicks,
                    ClockCorrectionGain);
            }
        }

        public void ConnectToServer()
        {
            Prefabs?.Initialize();
            if (IsRunning)
            {
                Logger.Warning("Client is already running.");
                return;
            }

            Router.OnFrameReceived -= HandleFrameReceived;
            Router.OnFrameReceived += HandleFrameReceived;



            Transport.ConnectClient();
            IsRunning = true;

            _stateReplicator = new StateReplicator(this);
            
            _inputBuffer = new ClientInputBuffer(ClientConfig.RedundantInputCount);

            Logger.Info("Connecting to server...");
        }
        /// <summary>
        /// Connections this client has already sent an <c>Auth</c> on, so it authenticates once per
        /// connection rather than once per lifetime.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>This was a single bool, and it meant a transferred client was never admission-checked
        /// at all.</b> True from the first connect onwards, so when a handoff opened a connection to
        /// a different server, <c>Authenticate</c> returned immediately and no <c>AuthMessage</c>
        /// was ever sent to it. Every gate that hangs off Auth — prefab manifest, client version,
        /// server password — simply did not run on the destination. A client could be moved onto a
        /// server whose content it disagrees with, and the server had nothing to disagree with it
        /// about, because it was never told anything.
        /// </para>
        /// <para>
        /// The old message also went to <c>ServerConnectionId</c>, which during a handoff still
        /// names the OLD authority — so even with the flag cleared it would have re-authenticated
        /// with the server it was leaving.
        /// </para>
        /// </remarks>
        private readonly HashSet<uint> _authenticatedConnections = new HashSet<uint>();

        /// <param name="passwordProof">
        /// HMAC proof of NetShiftClientConfig.ServerPassword over the server's challenge nonce (see
        /// HandlePasswordChallenge), or null when no password is configured for this connection.
        /// </param>
        public virtual void Authenticate(uint connectionId, byte[] passwordProof)
        {
            if (!_authenticatedConnections.Add(connectionId)) return;

            var authMsg = new AuthMessage
            {
                Role = AuthRole.Client,
                PlayerId = ClientConfig.PlayerId,
                SessionToken = ClientConfig.SessionToken,
                ClientVersion = ClientConfig.ClientVersion,
                // Read straight off the registry rather than cached at Initialize: ManifestHash
                // describes the BUILD's prefab database and is required to be readable without
                // Initialize having run. A client with no registry sends 0, which the server
                // reads as "no prefab database" - it cannot spawn a replicated prefab anyway.
                PrefabManifestHash = Prefabs != null ? Prefabs.ManifestHash : 0u,
                PasswordProof = passwordProof
            };
            SendMessage(connectionId, MessageType.Auth, authMsg, SendMode.Reliable);
            Logger.Info($"Sent PlayerAuth for PlayerId: {authMsg.PlayerId} on connection {connectionId}");
        }
        private ClientInputBuffer _inputBuffer;
        // Auth handler removed for native Rust handshake
        private StateReplicator _stateReplicator;

        /// <summary>
        /// Snapshots this client applied after a newer one had already arrived - the reordering the
        /// link produced and the client absorbed rather than dropped. See
        /// <c>StateReplicator.HandleStateSnapshot</c> for why absorbing it matters to hit
        /// registration and not merely to smoothness.
        /// </summary>
        public int LateSnapshotsApplied => _stateReplicator?.LateSnapshotsApplied ?? 0;

        /// <summary>Snapshots that arrived too late, or too duplicated, to be worth applying.</summary>
        public int LateSnapshotsDiscarded => _stateReplicator?.LateSnapshotsDiscarded ?? 0;


        public event System.Action<NetShiftInputBuilder> OnProvideInput;
        private NetShiftInputBuilder _inputBuilder;
        private NetDataWriter _inputWriter = new NetDataWriter();

        /// <summary>
        /// Ticks since the last datagram accepted from the current authority. Reset by every
        /// accepted datagram; compared against <see cref="NetShiftClientConfig.AuthorityTimeoutTicks"/>.
        /// </summary>
        public uint TicksSinceAuthorityContact { get; private set; }

        /// <summary>
        /// Raised once when the authority has been silent past the configured timeout.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Fires <b>once per loss</b>, not once per tick thereafter, so a handler can migrate
        /// without guarding against being called repeatedly while the world stays quiet. It rearms
        /// as soon as contact resumes — which happens naturally after a successful migration, since
        /// the new authority's traffic is contact.
        /// </para>
        /// <para>
        /// This is a <i>signal</i>, not an action. What to do about a lost host is policy: migrate
        /// down the pre-held succession, show a dialog, or quit to the menu are all legitimate, and
        /// the library must not choose.
        /// </para>
        /// </remarks>
        public event Action OnAuthorityLost;

        private bool _authorityLossReported;

        /// <summary>
        /// True once this client has been served at least once. Detection keys off this rather than
        /// off <see cref="IsAuthenticated"/>, which a transport disconnect clears — and a disconnect
        /// is precisely when loss must be reported, not suppressed.
        /// </summary>
        private bool _hasEverBeenServed;

        /// <summary>
        /// Reports the authority lost, at most once per outage.
        /// </summary>
        /// <remarks>
        /// Shared by both signals, because they are the same event arriving two ways and a handler
        /// must not be told twice:
        /// <list type="bullet">
        /// <item>a transport disconnect, which is immediate and unambiguous — but which a host that
        /// crashes or loses power on UDP never produces;</item>
        /// <item>silence past the timeout, which is the only signal available in that case.</item>
        /// </list>
        /// An earlier version had detection give up whenever <c>IsAuthenticated</c> went false. That
        /// looked like a sensible guard against counting silence during a slow handshake, and it
        /// silently disabled the entire feature: a dying host disconnects its clients, which cleared
        /// the flag, which stopped the timer, so the one case migration exists for was the one case
        /// that never reported.
        /// </remarks>
        private void ReportAuthorityLost(string reason)
        {
            if (_authorityLossReported || !_hasEverBeenServed) return;
            _authorityLossReported = true;
            Logger.Warning($"[Authority] Authority lost: {reason}.");
            OnAuthorityLost?.Invoke();

            // Subscribers run first, so a game that wants to handle this itself has already had the
            // chance to act - and may legitimately have started a handoff of its own, which this
            // must not stamp on.
            if ((ClientConfig?.AutoMigrateOnAuthorityLoss ?? false)
                && Handoff.State != HandoffState.Connecting)
            {
                MigrateToNextSuccessor();
            }
        }

        /// <summary>
        /// Advances the silence timer and raises <see cref="OnAuthorityLost"/> on the tick the
        /// threshold is crossed.
        /// </summary>
        private void TickAuthorityLossDetection()
        {
            if (IsAuthenticated)
            {
                _hasEverBeenServed = true;
                _authorityLossReported = false;
            }

            uint timeout = ClientConfig?.AuthorityTimeoutTicks ?? 0u;
            if (timeout == 0 || !_hasEverBeenServed)
            {
                TicksSinceAuthorityContact = 0;
                return;
            }

            if (TicksSinceAuthorityContact < uint.MaxValue) TicksSinceAuthorityContact++;

            if (TicksSinceAuthorityContact >= timeout)
            {
                ReportAuthorityLost($"no contact for {TicksSinceAuthorityContact} ticks (timeout {timeout})");
            }
        }

        protected override void OnTick(uint tick)
        {
            TickAuthorityLossDetection();

            RoundTripTime = Transport.GetRoundTripTime(ServerConnectionId);
            Stats.AverageRTT = RoundTripTime;
            Stats.ConnectionCount = IsAuthenticated ? 1 : 0;

            if (IsAuthenticated && OnProvideInput != null)
            {
                if (_inputBuilder == null) _inputBuilder = new NetShiftInputBuilder();
                _inputWriter.Reset();
                _inputBuilder.Reset(this, _inputWriter, tick);
                OnProvideInput.Invoke(_inputBuilder);
                
    
                
                if (_inputWriter.Length > 0)
                {
                    byte[] payloadCopy = System.Buffers.ArrayPool<byte>.Shared.Rent(_inputWriter.Length);
                    System.Buffer.BlockCopy(_inputWriter.Data, 0, payloadCopy, 0, _inputWriter.Length);
                    SendInput(new System.ArraySegment<byte>(payloadCopy, 0, _inputWriter.Length));
                }
            }


            if (_inputBuffer != null && !_inputBuffer.SentInputThisTick && IsAuthenticated)
            {
                SendMessage(ServerConnectionId, MessageType.Ack, SendMode.Unreliable);
            }
            if (_inputBuffer != null) _inputBuffer.SentInputThisTick = false;
        }

        public void SendInput(System.ArraySegment<byte> inputPayload, float subTickOffset = 0f)
        {
            if (_inputBuffer != null)
            {
                float RenderTick = ReportedRenderTick;
                // AckTick, not LastSnapshotTick: this is the second of the two ack routes, and it has
                // to carry the same number as the envelope one or the server hears two different
                // stories about what this client holds.
                if (_inputBuffer.TryCreateInputBatch(inputPayload, subTickOffset, Tick.CurrentTick, RenderTick, _stateReplicator?.AckTick ?? 0, out var msg))
                {
                    SendMessage(ServerConnectionId, MessageType.Input, msg, SendMode.Unreliable | SendMode.Immediate);
                    MessagePool<InputBatchMessage>.Release(msg);
                }
            }
            else
            {
                if (inputPayload.Array != null)
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(inputPayload.Array);
                }
            }
        }

        // --- Reported render tick ----------------------------------------------------------
        //
        // What this client tells the server it was looking at, and therefore what the server
        // rewinds hitboxes to. It is REPORTED by whatever actually drew the frame, never derived.
        //
        // It used to be derived: SendInput sent `Tick.CurrentTick - ClientConfig.InterpolationDelayTicks`
        // while the interpolator drew remote entities at `newestReceivedServerTick - its own delay`.
        // Two numbers, two clocks, one name. They disagreed by the lead the clock controller
        // deliberately runs ahead by, the one-way trip that makes the newest received snapshot older
        // than server-now, the server's input playout buffer, and the two delay values - measured at
        // 5 ticks at 0 ms RTT rising to 15.5 at 200 ms, so every lag-compensated shot rewound to a
        // tick the shooter was never looking at, and it got worse the further you sat from the
        // server. There is no config value that fixes that, because the dominant terms are not
        // config values.
        //
        // A derived estimate can be wrong. A report cannot: the only thing entitled to say what was
        // on screen is the code that put it there.

        /// <summary>
        /// Frames a report stays fresh for. Interpolation runs in Update and input goes out in
        /// FixedUpdate, which Unity runs FIRST in a frame - so at send time the newest report is
        /// normally the previous frame's, and that is the frame the player actually saw. Two frames
        /// of tolerance covers that ordering; past it the presentation layer has stopped drawing
        /// remote entities and its last answer is no longer evidence of anything.
        /// </summary>
        private const int RenderTickReportFreshFrames = 2;

        private int _renderTickReportFrame = int.MinValue;
        private float _renderTickReport;

        /// <summary>
        /// The instant, <b>on the server's timeline</b>, that this client most recently drew remote
        /// entities at. Sent with every input batch; the server clamps it and rewinds to it.
        ///
        /// Resolution order:
        /// <list type="number">
        /// <item><description>the newest instant any presentation layer reported drawing this frame
        /// (see <see cref="ReportRenderTick"/>);</description></item>
        /// <item><description>failing that, <see cref="LatestSnapshotServerTick"/> - with no
        /// interpolator, remote state is applied straight from the newest accepted snapshot, so that
        /// tick IS the instant on screen;</description></item>
        /// <item><description>failing that, NaN - nothing has been drawn yet, and the server reads
        /// NaN as "no rewind" rather than guessing.</description></item>
        /// </list>
        ///
        /// The aggregate is the NEWEST report rather than the average or the oldest, because the
        /// delay is per-entity and one scalar has to stand in for all of them: over-claiming a
        /// rewind hands a shooter geometry that had already moved, while under-claiming only costs
        /// them compensation they were owed. Where entities genuinely disagree - a far entity on a
        /// slower AOI cadence, or a behaviour with its own delay - the newest is the bound that
        /// cannot be an over-claim for any of them.
        /// </summary>
        public float ReportedRenderTick
        {
            get
            {
                if (UnityEngine.Time.frameCount - _renderTickReportFrame <= RenderTickReportFreshFrames)
                {
                    return _renderTickReport;
                }
                if (LatestSnapshotServerTick != 0) return LatestSnapshotServerTick;
                return float.NaN;
            }
        }

        /// <summary>
        /// Declares that something drew a remote entity at <paramref name="serverTimelineTick"/>,
        /// i.e. at that instant on the SERVER's timeline - the tick a snapshot was stamped with, not
        /// this client's own tick, which deliberately leads it.
        ///
        /// The built-in interpolator calls this every frame it produces one. Public because a game
        /// that takes presentation over itself (see
        /// <c>NetShiftPredictedBehaviour.HasRemoteStateConsumer</c>) is then the only thing that
        /// knows what it drew, and reporting it is how it keeps hit registration honest. Reporting
        /// nothing is safe - the snapshot-tick fallback above under-claims rather than over-claims.
        /// </summary>
        public void ReportRenderTick(float serverTimelineTick)
        {
            if (float.IsNaN(serverTimelineTick) || float.IsInfinity(serverTimelineTick)) return;

            int frame = UnityEngine.Time.frameCount;
            if (frame != _renderTickReportFrame)
            {
                _renderTickReportFrame = frame;
                _renderTickReport = serverTimelineTick;
                return;
            }

            if (serverTimelineTick > _renderTickReport) _renderTickReport = serverTimelineTick;
        }

        protected override void OnPeerConnected(uint connectionId)
        {
            Logger.Info("Connected to server (transport level)");
            if (string.IsNullOrEmpty(ClientConfig.ServerPassword))
            {
                Authenticate(connectionId, null);
            }
            // Else: a password is configured, so Authenticate() must wait for HandlePasswordChallenge
            // to supply the nonce-bound proof - it cannot be computed without the server's nonce.
            OnConnectedToServer?.Invoke();
        }

        protected override void OnPeerDisconnected(uint connectionId)
        {
            _authenticatedConnections.Remove(connectionId);
            // CompleteHandoffArrival releases the old authority's connection, and a transport may
            // report that close back to us. It is not the loss of the authority we moved to.
            if (Handoff.State == HandoffState.Complete && !IsCurrentAuthority(connectionId)) return;

            // The immediate, unambiguous loss signal. A transport that notices the authority has
            // gone should not make this client wait out a silence timeout as well.
            ReportAuthorityLost($"transport reported connection {connectionId} disconnected");

            IsAuthenticated = false;
            // An offset measured against a session that has ended describes a timeline nothing is
            // on any more. Drop it rather than carry it into whatever connects next.
            if (NetShiftCoreNative.IsBound && NativeContext != 0) NetShiftCoreNative.netshift_clock_reset(NativeContext);
            Logger.Info("Disconnected from server");
            OnDisconnected?.Invoke("Connection lost");
        }

        /// <summary>
        /// The newest snapshot this client has actually APPLIED, which is what the server's
        /// <c>HandleAck</c> feeds to <c>ApplySnapshotAck</c> and therefore what every per-entity
        /// delta baseline is resolved against.
        ///
        /// <para>This returned <see cref="LatestServerTickReceived"/>, which is the newest server
        /// tick stamped on ANY envelope - and pings flow every tick - so it advanced whether or not
        /// a snapshot arrived, let alone decoded. The server therefore believed the client held
        /// state at ticks it had never received. That was survivable only because a keyframe went
        /// out to every peer every <c>ticksPerSnapshot</c> ticks and papered over it, and because
        /// <c>StateReplicator</c> discarded any delta whose baseline it did not hold. Both of those
        /// are gone: the synchronised keyframe was the bandwidth defect per-entity baselines
        /// remove, and the discard is now per record. An ack that overstates what the client holds
        /// would leave an entity permanently stale.</para>
        ///
        /// <para>It is also the same number the input path already sends as
        /// <c>InputBatchMessage.LastSnapshotTick</c>, so the two ack routes can no longer disagree -
        /// and 0, which <c>StateReplicator</c> sets when it needs keyframes, now reaches the server
        /// on both.</para>
        /// </summary>
        /// <summary>
        /// The snapshot tick this client acknowledges, or 0 to ask the server to drop its
        /// per-entity baselines and resend keyframes.
        /// </summary>
        /// <remarks>
        /// The 0 comes from <c>StateReplicator.NeedsKeyframes</c> rather than from
        /// <c>LastSnapshotTick</c> having been zeroed. Those were the same thing until it turned out
        /// that zeroing the newest-tick-seen field also switched off the reordering guard, so a
        /// keyframe request let the next stale packet through as though it were current.
        /// </remarks>
        protected override uint GetAckFrame(uint connectionId) => _stateReplicator?.AckTick ?? 0u;

        private void HandleHeartbeat(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            // Intentionally empty. A heartbeat carries no payload; its value is entirely in having
            // arrived, which HandleFrameReceived already recorded.
        }

        // -------------------------------------------------------------------------------------
        // Migration: the client half (docs/NetShift_Migration_And_Transfer_Plan.md §1.2, §2.4, D4)
        // -------------------------------------------------------------------------------------

        /// <summary>Drives the overlap window. Never null.</summary>
        public HandoffCoordinator Handoff { get; } = new HandoffCoordinator();

        /// <summary>
        /// Builds the transport a handoff credential names. <b>Required for migration.</b>
        /// </summary>
        /// <remarks>
        /// No default is shipped, and that is deliberate rather than an omission. Dialling an
        /// authority means constructing a transport of the right <i>kind</i> with the right
        /// configuration — a netcode private key and protocol id, a Steam App ID, a Relay
        /// allocation's service credentials — none of which the library has or can guess. A default
        /// that silently produced the wrong transport would fail at the worst possible moment, so
        /// migration instead refuses loudly when this is unset.
        /// </remarks>
        public IHandoffTransportFactory HandoffTransportFactory { get; set; }

        /// <summary>
        /// The ordered succession this client last received, highest priority first.
        /// </summary>
        /// <remarks>
        /// Held <b>before</b> it is needed, because when a host dies it cannot issue instructions
        /// and the promoting peer cannot dial out — over a relay the host is the party being
        /// connected to, and on direct UDP clients sit behind NAT. Clients dial the new authority,
        /// so this has to already be in hand. See <c>SuccessionListMessage</c>.
        /// </remarks>
        public IReadOnlyList<Messages.System.SuccessionEntry> KnownSuccession => _succession;

        private Messages.System.SuccessionEntry[] _succession = System.Array.Empty<Messages.System.SuccessionEntry>();

        /// <summary>Peers this client has already tried and failed to reach during this outage.</summary>
        private readonly List<ulong> _exhaustedSuccessors = new List<ulong>();

        /// <summary>
        /// Whether <paramref name="connectionId"/> is the authority currently serving this client,
        /// and therefore allowed to give it instructions about where to go next.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Stricter than <see cref="IsFromAnAuthorityWeRecognize"/>, and deliberately so. That one
        /// also admits the backend being dialled during a handoff, because the arrival handshake
        /// has to get through — but a peer that has merely been dialled has not been accepted, and
        /// must not be able to redirect this client onward before it has proved anything. Letting
        /// it would mean a single reachable address in a succession list could walk a client
        /// anywhere it liked, which is precisely the chain the list exists to constrain.
        /// </para>
        /// <para>
        /// The generation fence does not cover this either. It rejects a <i>superseded</i> peer;
        /// this rejects a peer that is not the authority at all, at any generation.
        /// </para>
        /// </remarks>
        private bool IsCurrentAuthority(uint connectionId) => connectionId == ServerConnectionId;

        private void HandleSuccessionList(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            if (!IsCurrentAuthority(connectionId))
            {
                Logger.Warning(
                    $"[Migration] Ignoring a SuccessionList from connection {connectionId}, which is " +
                    $"not the current authority ({ServerConnectionId}). Only the peer actually " +
                    "serving this client may say who succeeds it.");
                return;
            }

            var msg = NetShiftSerializer.Deserialize<SuccessionListMessage>(payload);
            _succession = msg.Entries ?? System.Array.Empty<Messages.System.SuccessionEntry>();

            // A fresh list from a live authority means the chain has been re-evaluated, so peers
            // this client previously failed to reach deserve another chance - they may be exactly
            // the ones that have since warmed up.
            _exhaustedSuccessors.Clear();
            Logger.Info($"[Migration] Succession updated: {_succession.Length} warm successor(s).");
        }

        private void HandleHandoff(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            if (!IsCurrentAuthority(connectionId))
            {
                Logger.Warning(
                    $"[Migration] Refusing a Handoff from connection {connectionId}, which is not " +
                    $"the current authority ({ServerConnectionId}). Being reachable is not the same " +
                    "as being in charge.");
                return;
            }

            var msg = NetShiftSerializer.Deserialize<HandoffMessage>(payload);
            Logger.Info($"[Migration] Instructed to move to peer {msg.TargetPeerId} at generation {msg.TargetGeneration}.");
            BeginHandoffTo(msg.TargetPeerId, msg.Credential, msg.TargetGeneration);
        }

        /// <summary>
        /// Walks the pre-held succession to the next untried entry and starts moving there. Returns
        /// false when there is nowhere left to go.
        /// </summary>
        /// <remarks>
        /// The <i>death</i> trigger. Nobody instructs this — the authority is gone — so the client
        /// acts on its own copy of the chain. Walking rather than fixing on the head is what lets a
        /// chain of depth N survive N−1 consecutive failures with no distribution step: each failed
        /// attempt is recorded and the next call moves further down.
        /// </remarks>
        public bool MigrateToNextSuccessor()
        {
            for (int i = 0; i < _succession.Length; i++)
            {
                var entry = _succession[i];
                if (entry.PeerId == 0 || _exhaustedSuccessors.Contains(entry.PeerId)) continue;

                // The generation the successor will serve at is not known from the list alone. It
                // is at least one beyond whatever this client last saw, and the successor stamps
                // the real value on its own traffic - which this client then adopts through the
                // ordinary fence. Passing the minimum keeps the fence honest either way.
                uint expected = AuthorityGeneration + 1;
                if (BeginHandoffTo(entry.PeerId, entry.Credential, expected)) return true;
            }

            Logger.Warning(
                _succession.Length == 0
                    ? "[Migration] The authority is gone and no succession was ever received - nowhere to go."
                    : "[Migration] Every known successor has been tried and none could be reached.");
            return false;
        }

        /// <summary>Starts moving to a specific peer. Shared by both triggers.</summary>
        public bool BeginHandoffTo(ulong targetPeerId, HandoffCredential credential, uint targetGeneration)
        {
            if (HandoffTransportFactory == null)
            {
                Logger.Error(
                    "[Migration] No HandoffTransportFactory is set, so this client cannot dial a new " +
                    "authority. Migration is unavailable until one is supplied.");
                return false;
            }

            ulong nowUnix = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            bool started = Handoff.Begin(targetPeerId, credential, targetGeneration, nowUnix, ConnectForHandoff);
            if (!started && Handoff.State != HandoffState.Connecting)
            {
                // Genuinely refused rather than "a handoff is already running": this target is not
                // reachable, so do not offer it again while walking the chain.
                if (!_exhaustedSuccessors.Contains(targetPeerId)) _exhaustedSuccessors.Add(targetPeerId);
            }
            return started;
        }

        /// <summary>
        /// Closes the overlap window: this client is now served by the new authority, so it moves
        /// across and releases the old connection.
        /// </summary>
        /// <remarks>
        /// The order is load-bearing. <see cref="ServerConnectionId"/> moves <b>first</b>, so that
        /// everything addressing "the server" — input, acks, RTT sampling, the clock — follows in
        /// the same instant; and the old backend is dropped <b>after</b>, so there is never a moment
        /// with no authority. Doing it the other way round produces exactly the gap the overlap
        /// window exists to remove.
        /// </remarks>
        private void CompleteHandoffArrival(uint newServerConnectionId)
        {
            uint previous = ServerConnectionId;
            SetServerConnectionId(newServerConnectionId);

            DropReplicatedWorld();

            // The peer just adopted is no longer a SUCCESSOR - it is the authority - so it leaves
            // the pool of places to go rather than rejoining it.
            //
            // This used to clear the exhausted set instead, on the reasoning that arriving somewhere
            // makes past failures irrelevant. It does not: the peers that could not be reached are
            // still dead, and the one that answered is now the thing being replaced. A backup that
            // died moments after promoting had its client dial straight back into the corpse,
            // forever, with the tertiary sitting untouched one entry further down.
            //
            // The set is cleared by HandleSuccessionList instead, which is the right trigger: a
            // fresh chain from a live authority is a re-evaluation of who is actually alive, and
            // nothing else this client can observe is.
            if (Handoff.TargetPeerId != 0 && !_exhaustedSuccessors.Contains(Handoff.TargetPeerId))
            {
                _exhaustedSuccessors.Add(Handoff.TargetPeerId);
            }

            Handoff.ConfirmArrival(newServerConnectionId);

            // Release the old authority now that nothing addresses it. Failing to reach it is fine
            // and expected - in a death migration it is already gone.
            if (previous != newServerConnectionId && Transport is Transport.MultiplexTransport)
            {
                try { Transport.Disconnect(previous); }
                catch (Exception ex) { Logger.Warning($"[Migration] Releasing the old authority failed harmlessly: {ex.Message}"); }
            }

            Logger.Info($"[Migration] Arrived at the new authority on connection {newServerConnectionId}.");
        }

        /// <summary>
        /// Raised just before the replicated world is dropped for a new authority, so a game can
        /// show a transition rather than watch the world vanish a frame early.
        /// </summary>
        /// <remarks>
        /// Fires on every arrival, including a host migration where the world is about to be rebuilt
        /// looking identical. A game that wants to distinguish "moved to different content" from
        /// "same world, new owner" knows which it asked for; the client cannot tell from here, and
        /// guessing on its behalf would be the library making a content decision.
        /// </remarks>
        public event Action OnReplicatedWorldDropped;

        /// <summary>
        /// Despawns every replicated entity, so the incoming authority's world is rebuilt from
        /// keyframes instead of merged into the outgoing one's.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>Despawn/respawn, which is the Phase 3.1 decision and not merely an implementation
        /// detail.</b> Entity ids are <c>nextNetShiftEntityId++</c> per server with no generation
        /// tag, so two worlds both number theirs from 1. Without this, a client moved from a
        /// populated A to a populated B does not end up holding both — it ends up holding
        /// <i>neither</i>: B's records for ids 1 and 2 arrive against replicas the client already
        /// has under those ids, so they are applied as UPDATES to A's objects. The player is shown
        /// A's content moving to B's positions, and nothing anywhere reports an error.
        /// </para>
        /// <para>
        /// Unconditional rather than a configurable policy. The alternative — keeping the world
        /// across a transfer — is only correct with globally-issued entity ids, which do not exist
        /// yet; a knob whose other setting is unimplemented is a knob that can only be set wrongly.
        /// When global ids land, that is the point at which there is a real choice to expose.
        /// </para>
        /// <para>
        /// The cost is honest and worth naming: the client pays a full keyframe burst on arrival,
        /// because it deliberately has no baselines. That is the floor for correctness here, not a
        /// shortcut around a harder implementation.
        /// </para>
        /// </remarks>
        private void DropReplicatedWorld()
        {
            if (NetShiftEntities == null || NetShiftEntities.Count == 0) return;

            OnReplicatedWorldDropped?.Invoke();

            // Copied first: ClientDespawn unregisters, which mutates the collection being walked.
            var doomed = new List<INetShiftEntity>(NetShiftEntities.All);
            int despawned = 0;
            for (int i = 0; i < doomed.Count; i++)
            {
                if (doomed[i] is NetShiftEntity entity && entity != null)
                {
                    entity.ClientDespawn();
                    despawned++;
                }
            }

            // A leftover is not cosmetic: it keeps an id occupied, so the new authority's entity
            // wearing that id is silently treated as an update to it - which is the exact failure
            // this method exists to prevent, reintroduced one entity at a time.
            if (NetShiftEntities.Count > 0)
            {
                Logger.Warning(
                    $"[Migration] {NetShiftEntities.Count} entities could not be despawned for the " +
                    "transfer and are being force-unregistered. Any id they hold would otherwise " +
                    "capture the new authority's entity of the same id.");
                NetShiftEntities.Clear();
            }

            // Present to the new authority as what this client now genuinely is: a peer holding no
            // baselines at all.
            //
            // 0 is the established "send me keyframes" sentinel, not a tick — StateReplicator writes
            // it itself when a delta names a baseline it no longer holds, and
            // NetShiftServer.ApplySnapshotAck reads it as "drop my baseline". Without it a
            // transferred client keeps acking on the OLD server's timeline, and since both servers
            // number their ticks independently the new one reads those acks as its own and concludes
            // the client already has baselines up to that tick. It then sends deltas against
            // baselines that never existed. Nothing errors: the records simply cannot be applied, so
            // the client sits in a world that stays empty while the bytes keep arriving.
            if (_stateReplicator != null) _stateReplicator.LastSnapshotTick = 0;

            Logger.Info(
                $"[Migration] Dropped {despawned} replicated entities and cleared snapshot baselines " +
                "for the new authority.");
        }

        /// <summary>
        /// Opens the second connection of the overlap window and reports which backend it landed on.
        /// </summary>
        /// <remarks>
        /// Requires the client's transport to be a <see cref="Transport.MultiplexTransport"/>,
        /// because holding two authorities at once is exactly what it is for: the connection ids it
        /// hands back carry the backend index, which is the only thing that tells traffic from the
        /// old authority apart from traffic from the new one. A bare transport names both
        /// connections 0.
        /// </remarks>
        private int ConnectForHandoff(HandoffCredential credential)
        {
            if (!(Transport is Transport.MultiplexTransport multiplex))
            {
                Logger.Error(
                    "[Migration] The client transport is not a MultiplexTransport, so it cannot hold " +
                    "the old and new authority at once. Configure one to enable seamless handoff.");
                return -1;
            }

            var created = HandoffTransportFactory.CreateFor(credential);
            if (created == null)
            {
                // Warning, not Error: a successor that cannot be dialled is the case the chain
                // exists for, and the caller walks straight past it to the next entry. Logging an
                // ordinary, designed-for step at Error level trains people to ignore the channel -
                // and a stale entry in a pre-distributed list is entirely routine, since it was
                // handed out before anybody knew who would still be alive.
                Logger.Warning(
                    $"[Migration] The transport factory declined a {credential.Kind} credential; " +
                    "moving on to the next successor. (If no credential of this kind can ever be " +
                    "honoured, the factory does not support this transport.)");
                return -1;
            }

            int index = multiplex.AddBackend(created);
            created.BindNativeContext(NativeContext);
            multiplex.ConnectClient(index);
            return index;
        }

        private void HandleFrameReceived(uint frame)
        {
            // Any accepted datagram is contact with the CURRENT authority. Datagrams from a
            // superseded one never reach here - MessageRouter's fence discards them before this
            // fires - so a dead host's last packets in flight cannot keep this client believing it
            // is still being served.
            TicksSinceAuthorityContact = 0;

            // IsNewer, not a raw `>`: the comparison has to survive the tick counter wrapping.
            //
            // Only the newest envelope feeds the clock. A reliable payload delivered from a send
            // backlog carries the tick it was written at, so interleaving those with fresh pings
            // snapped the clock back and forth by hundreds of ticks. HandleWelcome assigns
            // LatestServerTickReceived outright, so moving to an authority whose tick is lower
            // does not starve the estimate.
            if (!TickManager.IsNewer(frame, LatestServerTickReceived)) return;
            LatestServerTickReceived = frame;

            // Drive the clock estimate from the ENVELOPE, not from snapshots. Every datagram
            // carries the server's tick — including pings, which flow every tick regardless of
            // whether the world changed. Feeding this from ApplySnapshot alone was fine until the
            // broadcaster learned to skip snapshots with no records, at which point a static world
            // starved the estimate entirely and the clock never converged.
            UpdateClockEstimate(frame);
        }

        protected override void RegisterInternalHandlers()
        {
            Router.Register(MessageType.Welcome, HandleWelcome);
            Router.Register(MessageType.Ack, HandleAck);
            Router.Register(MessageType.StateSnapshot, HandleStateSnapshot);
            Router.Register(MessageType.StateSnapshotDelta, HandleStateSnapshotDelta);

            Router.Register(MessageType.GameEvent, HandleGameEvent);
            Router.Register(MessageType.NetShiftEntityControllerChange, HandleNetShiftEntityControllerChange);
            Router.Register(MessageType.NetShiftEntityOwnershipChange, HandleNetShiftEntityOwnershipChange);
            Router.Register(MessageType.Kicked, HandleKicked);
            Router.Register(MessageType.Ping, HandlePingWrapper);
            Router.Register(MessageType.Pong, HandlePongWrapper);
            // Overwritten by NetShiftShard's own registration of the same MessageType for a shard
            // instance (Router.Register is last-registered-wins) - this handler only ever runs for
            // a plain client.
            Router.Register(MessageType.ShardChallenge, HandlePasswordChallenge);
            // Registered so the router does not report it as an unknown type. The work it exists to
            // do already happened: HandleFrameReceived reset the contact timer when this datagram's
            // envelope was read, which is the entire point of a heartbeat.
            Router.Register(MessageType.Heartbeat, HandleHeartbeat);
            Router.Register(MessageType.SuccessionList, HandleSuccessionList);
            Router.Register(MessageType.Handoff, HandleHandoff);
        }

        private bool _hasSentPasswordProof = false;

        /// <summary>
        /// Reuses the shard challenge-response wire message (ShardAuthUtility, ShardChallengeMessage)
        /// as a general per-connection auth nonce: the server issues the same single-use nonce
        /// whenever EITHER ShardSecret or ServerPassword is configured (see
        /// NetShiftServer.OnPeerConnected), and this computes the HMAC proof of
        /// NetShiftClientConfig.ServerPassword the same way a shard proves ShardSecret.
        /// </summary>
        private void HandlePasswordChallenge(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            if (_hasSentPasswordProof) return;
            if (string.IsNullOrEmpty(ClientConfig.ServerPassword))
            {
                // No password configured on this client - Authenticate() already ran unprompted from
                // OnPeerConnected, so this challenge (issued because the server has a ShardSecret
                // configured, not a password) is simply not this client's concern.
                return;
            }

            var challenge = NetShiftSerializer.Deserialize<ShardChallengeMessage>(payload);
            if (challenge.Nonce == null || challenge.Nonce.Length != ShardAuthUtility.NonceLength)
            {
                Logger.Warning("[NetShiftClient] Received a malformed auth challenge; cannot authenticate.");
                return;
            }

            _hasSentPasswordProof = true;
            byte[] proof = ShardAuthUtility.ComputeMac(ClientConfig.ServerPassword, challenge.Nonce, ClientConfig.PlayerId);
            // The connection that issued the challenge, not ServerConnectionId: during a handoff
            // those differ, and the proof is bound to the nonce this connection sent.
            Authenticate(connectionId, proof);
        }

        private void HandlePingWrapper(object senderToken, uint connectionId, System.ArraySegment<byte> payload, uint tick, uint ackFrame) => HandlePing(senderToken, connectionId, payload);
        private void HandlePongWrapper(object senderToken, uint connectionId, System.ArraySegment<byte> payload, uint tick, uint ackFrame) => HandlePong(senderToken, connectionId, payload);

        // Mirrors NetShiftServer's MAX_TRANSPORT_EVENTS_PER_TICK. The server got this bound; the
        // client never did, so a malicious or malfunctioning server could stall the client's tick
        // indefinitely with one oversized Poll batch.
        private const int MAX_TRANSPORT_EVENTS_PER_TICK = 4096;

        protected override void ProcessTransportEvents()
        {
            int processed = 0;
            for (int i = 0; i < transportEvents.Count; i++)
            {
                if (processed >= MAX_TRANSPORT_EVENTS_PER_TICK)
                {
                    // Still dispose the remainder so their pooled buffers are returned.
                    transportEvents[i].Dispose();
                    continue;
                }
                processed++;
                ProcessTransportEvent(transportEvents[i]);
            }
            transportEvents.Clear();


        }

        /// <summary>
        /// Whether a datagram on <paramref name="connectionId"/> may be applied to this client's
        /// world: it is the current authority, or the one being dialled during a handoff.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>A client used to route whatever arrived, from whoever sent it.</b> On a single
        /// transport that was invisible — there is only ever connection 0 — but a multiplex holds
        /// several at once, and the whole point of the overlap window is that for a while two
        /// servers are both connected and both talking.
        /// </para>
        /// <para>
        /// The consequence was not subtle. A client transferred from a live server A to server B
        /// went on applying A's snapshots after the move, so A kept re-spawning its own world into
        /// the client under ids 1..N while B's entities arrived under the same ids and were folded
        /// in as updates to them. The player ends up watching A's content at B's coordinates, and
        /// nothing logs a thing.
        /// </para>
        /// <para>
        /// The authority fence does not cover this. It compares generations, and A is not
        /// superseded here — it is healthy and it deliberately handed the client on, at the same
        /// generation it always had. "Which peer is allowed to describe my world" is a separate
        /// question from "whose claim to authority is newer", and this is the answer to the first.
        /// </para>
        /// <para>
        /// The handoff target is allowed through because the arrival handshake has to be: B's
        /// Welcome is what moves <see cref="ServerConnectionId"/> in the first place, so requiring
        /// it to already be the authority would deadlock every transfer.
        /// </para>
        /// </remarks>
        private bool IsFromAnAuthorityWeRecognize(uint connectionId)
        {
            if (connectionId == ServerConnectionId) return true;

            return Handoff != null
                && Handoff.State == HandoffState.Connecting
                && Handoff.TargetBackendIndex >= 0
                && (int)(connectionId >> 24) == Handoff.TargetBackendIndex;
        }

        private void ProcessTransportEvent(TransportEvent evt)
        {
            switch (evt.Type)
            {
                case TransportEventType.Connected:
                    OnPeerConnected(evt.ConnectionId);
                    break;

                case TransportEventType.Disconnected:
                    OnPeerDisconnected(evt.ConnectionId);
                    break;

                case TransportEventType.DataReceived:
                    if (!IsFromAnAuthorityWeRecognize(evt.ConnectionId))
                    {
                        if (evt.Data.Array != null) evt.Dispose();
                        break;
                    }
                    Stats.BytesReceivedThisTick += evt.Data.Count;
                    Stats.TotalBytesReceived += evt.Data.Count;
                    Stats.MessagesReceivedThisTick += Router.RouteAll(evt.UserToken, evt.ConnectionId, evt.Data);
                    if (evt.Data.Array != null)
                    {
                        evt.Dispose();
                    }
                    break;
            }
        }





        private void HandleWelcome(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var welcomeMsg = NetShiftSerializer.Deserialize<WelcomeMessage>(payload);

            LocalConnectionId = connectionId;
            LatestServerTickReceived = welcomeMsg.ServerTick;

            IsAuthenticated = true;
            Logger.Info($"Native Rust Authentication successful. Assigned LocalConnectionId: {LocalConnectionId}, Server Tick: {LatestServerTickReceived}");

            // If a handoff is in flight and this Welcome came from the backend it opened, the new
            // authority has accepted us and the overlap window can close. Only now - accepting a
            // Welcome from any connection would move this client across on the strength of an
            // unrelated one, and moving early is what makes a handoff visible.
            if (Handoff.State == HandoffState.Connecting
                && Handoff.TargetBackendIndex >= 0
                && (int)(connectionId >> 24) == Handoff.TargetBackendIndex)
            {
                CompleteHandoffArrival(connectionId);
            }
            
            foreach (var entity in NetShiftEntities.All)
            {
                entity.EvaluateControlState();
            }

            // Start AHEAD of the server, not level with it. The envelope tick describes a moment
            // already one one-way trip in the past, so snapping straight onto it left a fresh peer
            // roughly RTT/2 + the server's input buffer depth BEHIND — i.e. starting life at the
            // edge of input starvation. From here the clock controller keeps the lead honest.
            //
            // IsNewer, not a raw `>`: the guard has to survive the tick counter wrapping.
            uint leadTicks = (uint)UnityEngine.Mathf.Max(0f, DesiredLeadTicks());
            uint target = tick + leadTicks;

            // HARD SNAP, unconditionally. This used to be guarded by
            // IsNewer(target, Tick.CurrentTick), i.e. "only ever jump forwards".
            //
            // That guard reads as a safety rail and is actually a correctness hole, because a
            // Welcome is not an update to the timeline this client is already on - it is the
            // statement that this client is now on a DIFFERENT authority's timeline. Server ticks
            // are per-server counters (nextTick++ from process start, no shared epoch), so the new
            // authority's tick has no defined ordering against the old one's. Refusing to move
            // backwards therefore does not protect anything; it just leaves the client running on
            // the previous server's clock while receiving the new server's snapshots.
            //
            // It also made the FIRST connect non-deterministic, which is how this surfaced. The
            // client free-runs its own tick from 0 while it waits to be admitted, so whether
            // `target` was still "newer" by the time the Welcome landed depended on how long
            // admission took - and under jitter that varies packet to packet. The clock offset a
            // whole session's interpolation is built on was being decided by a race.
            //
            // This is the reconciliation floor the plan calls hard_snap_target: reset and
            // reconverge, costing a brief window of degraded prediction. Seamless would need a
            // shared epoch or the outgoing server handing the client's tick to the incoming one;
            // neither exists, and pretending otherwise by clamping the jump is worse than paying
            // the snap.
            Tick.SetTick(target);

            // AFTER the jump, not before. MessageRouter raises OnFrameReceived - and therefore
            // UpdateClockEstimate - for the envelope this Welcome arrived in before dispatching the
            // Welcome itself, so an estimate has already been seeded against the clock we have just
            // abandoned. It is stale by exactly the size of the jump; re-seed from the next sample.
            if (NetShiftCoreNative.IsBound && NativeContext != 0) NetShiftCoreNative.netshift_clock_reset(NativeContext);

            OnAuthenticated?.Invoke(default);
        }

        private void HandleAck(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            if (TickManager.IsNewer(ackFrame, LatestAckTickReceived))
            {
                LatestAckTickReceived = ackFrame;
            }
            // Store in ring buffer for snapshot ack resolution
            int idx = (int)(tick % ACK_HISTORY_SIZE);
            _ackHistory[idx] = ackFrame;
            _ackHistoryTicks[idx] = tick;
        }

        private void HandleStateSnapshot(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            ApplySnapshot(payload, tick, ackFrame, isDelta: false);
        }

        private void HandleStateSnapshotDelta(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            ApplySnapshot(payload, tick, ackFrame, isDelta: true);
        }

        private void ApplySnapshot(ArraySegment<byte> payload, uint tick, uint ackFrame, bool isDelta)
        {
            if (TickManager.IsNewer(tick, LatestServerTickReceived)) LatestServerTickReceived = tick;
            if (TickManager.IsNewer(ackFrame, LatestAckTickReceived)) LatestAckTickReceived = ackFrame;
            if (_stateReplicator == null) return;

            bool resolved = TryResolveSnapshotAckTick(tick, ackFrame, out uint snapshotAckTick);

            // Always hand the payload to the replicator even when the ack could not be resolved: it also carries
            // spawns/despawns, and its state feeds the delta baseline chain. We simply decline to reconcile
            // against it (below) rather than reconciling against a guessed ack.
            uint ackForReconcile = resolved ? snapshotAckTick : LatestSnapshotAckTick;

            bool applied = isDelta
                ? _stateReplicator.HandleStateSnapshotDelta(payload, tick, ackForReconcile)
                : _stateReplicator.HandleStateSnapshot(payload, tick, ackForReconcile);

            if (applied && resolved)
            {
                CommitSnapshotAck(tick, snapshotAckTick);
            }
        }

        private float _tickAccumulator;

        /// <summary>
        /// Client tick pump. Unlike the base implementation this is accumulator-driven, so the
        /// clock controller can run the client marginally fast or slow to converge on the server's
        /// timeline, and so a long frame cannot dump an unbounded burst of ticks in one go.
        ///
        /// PlaybackTick is untouched and still steps exactly one tick, which is what keeps the
        /// test suite and MatchPlayback deterministic.
        /// </summary>
        protected override void FixedUpdate()
        {
            if (!IsRunning) return;

            float step = UnityEngine.Time.fixedDeltaTime;
            if (step <= 0f) return;

            _tickAccumulator += step * UnityEngine.Mathf.Max(0.5f, Tick.TickRateScale);

            int maxSteps = UnityEngine.Mathf.Max(1, ClientConfig.MaxTicksPerFrame);
            int steps = 0;
            while (_tickAccumulator >= step && steps < maxSteps)
            {
                _tickAccumulator -= step;
                ExecuteTick();
                PostTick();
                steps++;
            }

            if (steps >= maxSteps && _tickAccumulator >= step)
            {
                // Hit the ceiling with time still owed. Drop the backlog rather than carry it into
                // the next frame, where it would compound into a spiral.
                _tickAccumulator = 0f;
            }
        }

        // --- Clock offset controller -------------------------------------------------------
        //
        // The control law itself lives in NetShiftCore/src/timing/clock.rs. It is pure arithmetic
        // over ticks and seconds with no engine in it, which is exactly the admission test for the
        // Rust side. What stays here is what cannot cross: the FixedUpdate accumulator pump (the
        // engine's fixed-step callback) and the act of assigning a tick.
        //
        // The estimate is deliberately steered off received datagrams plus measured RTT rather than
        // off a dedicated clock message: those already arrive every tick, so no new wire traffic or
        // message type is needed.

        /// <summary>Weight of each new sample. Low enough that jitter does not steer the clock.</summary>
        private const float ClockEstimateAlpha = 0.1f;

        /// <summary>Widest rate correction, as a fraction. ±5% converges in a second or two without being visible.</summary>
        private const float MaxTickRateCorrection = 0.05f;

        /// <summary>Beyond this much error, ease-in cannot catch up in reasonable time: snap instead.</summary>
        private const int ClockHardSnapTicks = 30;

        /// <summary>Rate correction requested per tick of error, before clamping.</summary>
        private const float ClockCorrectionGain = 0.02f;

        /// <summary>
        /// The controller's own view of itself as of the last datagram: filtered offset, the lead it
        /// is aiming for, and the signed error between them, all in ticks.
        ///
        /// Published because the control law is no longer open source. An integrator who cannot read
        /// <c>clock.rs</c> must still be able to answer "why is my client drifting?", and these three
        /// numbers are the whole answer. They are also written to the verbose log below - but that is
        /// compiled out unless <c>NetShift_VERBOSE</c> is defined, and requiring a recompile to see
        /// why a shipped build misbehaves is not a diagnostic. Reading this property needs neither.
        ///
        /// Zeroed until the first datagram arrives.
        /// </summary>
        public NetShiftCoreNative.ClockUpdate LastClockUpdate { get; private set; }

        /// <summary>
        /// Ticks the client deliberately runs AHEAD of the server, so its inputs arrive just before
        /// the server needs them. One one-way trip, plus the server's own input buffer depth.
        ///
        /// Kept in C# rather than exported, because <see cref="HandleWelcome"/> needs it before any
        /// sample exists and the core only reports <c>desired_lead_ticks</c> as part of folding a
        /// sample in. Adding an export for it would mean a Rust change and a native rebuild to
        /// duplicate two lines of arithmetic whose only inputs - <see cref="RoundTripTime"/>,
        /// <see cref="TickManager.TickDeltaTime"/> and
        /// <see cref="NetShiftClientConfig.TargetInputLeadTicks"/> - are all already on this side.
        /// The formula must stay identical to <c>ClockController::desired_lead_ticks</c>; both are
        /// fed from the same two config values, so they can only diverge by being edited apart.
        /// </summary>
        private float DesiredLeadTicks()
        {
            float rttTicks = Tick.TickDeltaTime > 0f ? (RoundTripTime / Tick.TickDeltaTime) : 0f;
            return (rttTicks * 0.5f) + ClientConfig.TargetInputLeadTicks;
        }

        /// <summary>
        /// Folds one observed server tick into the native clock estimate and applies whatever it
        /// asks for. Driven from the ENVELOPE tick of every received datagram, not from snapshots.
        /// </summary>
        private void UpdateClockEstimate(uint acceptedServerTick)
        {
            if (!NetShiftCoreNative.IsBound || NativeContext == 0) return;

            if (NetShiftCoreNative.netshift_clock_update(
                    NativeContext,
                    acceptedServerTick, Tick.CurrentTick, RoundTripTime, out var update) == 0)
            {
                // The core writes `update` only on a non-zero return, so there is nothing here to
                // act on. Leaving the rate scale where it is beats steering the clock off a struct
                // that was never written.
                return;
            }

            LastClockUpdate = update;

#if NetShift_VERBOSE
            Logger.Verbose(
                $"[Clock] server={acceptedServerTick} client={Tick.CurrentTick} rtt={RoundTripTime:F4}s " +
                $"offset={update.OffsetTicks:F2}t lead={update.DesiredLeadTicks:F2}t " +
                $"error={update.ErrorTicks:F2}t scale={update.TickRateScale:F4}" +
                (update.HardSnap != 0 ? $" SNAP->{update.HardSnapTarget}" : string.Empty));
#endif

            if (update.HardSnap != 0)
            {
                // Resume-from-sleep, a level load, or a first connection: easing in would take far
                // too long, so the core asked for a jump instead.
                Logger.Warning($"[NetShift] Client clock off by {update.ErrorTicks:F1} ticks; " +
                               $"snapping {Tick.CurrentTick} -> {update.HardSnapTarget}.");
                Tick.SetTick(update.HardSnapTarget);
                Tick.TickRateScale = 1f;

                // The accumulator holds up to one tick of time measured against the clock we have
                // just abandoned. Carrying it across delivers that fraction of a tick ON TOP of the
                // snapped clock - the pump would step once more than the snap intended, in the very
                // frame the snap was supposed to put the clock exactly where it belongs.
                _tickAccumulator = 0f;
                return;
            }

            Tick.TickRateScale = update.TickRateScale;
        }

        /// <summary>
        /// Publishes the (serverTick, ackTick) pair that reconciliation will use. Monotonic: a duplicate or
        /// reordered older snapshot must never drag the ack backwards, because that would widen the replay
        /// window and re-apply inputs the server has already consumed.
        /// </summary>
        private void CommitSnapshotAck(uint serverTick, uint ackTick)
        {
            if (LatestSnapshotServerTick != 0 && TickManager.IsOlderOrEqual(serverTick, LatestSnapshotServerTick)) return;

            LatestSnapshotServerTick = serverTick;
            LatestSnapshotAckTick = ackTick;
        }

        /// <summary>
        /// Resolves the ack tick belonging to a specific snapshot, i.e. the client input tick the server had
        /// executed when it captured that snapshot's state.
        ///
        /// The native core stamps this into the snapshot envelope, so the pair is atomic at the source and that
        /// is the only path that should normally run. The Ack-message fallback exists for cores that predate the
        /// stamp; it accepts an EXACT match only. Reconciling against an approximate ack is worse than not
        /// reconciling at all - the replay window starts at ackTick + 1, so an ack that is even one tick stale
        /// makes the client re-apply an input the server already consumed and drift ahead of it.
        /// </summary>
        private bool TryResolveSnapshotAckTick(uint snapshotServerTick, uint snapshotAckFrame, out uint ackTick)
        {
            if (snapshotAckFrame != 0)
            {
                ackTick = snapshotAckFrame;
                return true;
            }

            // The server broadcasts snapshots AFTER Tick.Advance(), so the snapshot stamped serverTick=T+1
            // contains the state produced by tick T's ProcessPeerInputs - which is what the Ack sent at tick T
            // reports. The Ack at T+1 already reflects T+1's input and would be one tick too new.
            uint lookupTick = snapshotServerTick - 1;
            int idx = (int)(lookupTick % ACK_HISTORY_SIZE);

            if (_ackHistoryTicks[idx] == lookupTick && _ackHistory[idx] != 0)
            {
                ackTick = _ackHistory[idx];
                return true;
            }

            ackTick = 0;
            return false;
        }



        private void HandleGameEvent(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var msg = NetShiftSerializer.Deserialize<GameEventMessage>(payload);
            var eventData = msg.EventData != null ? new ArraySegment<byte>(msg.EventData) : default;
            OnGameEventReceived?.Invoke(eventData, tick);
        }



        private void HandleNetShiftEntityControllerChange(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var msg = NetShiftSerializer.Deserialize<EntityControllerChangeMessage>(payload);
            if (msg == null) return;
            if (NetShiftEntities.TryGet(msg.EntityId, out var identity))
            {
                identity.UpdateController(msg.ControllerId);
            }
        }

        private void HandleNetShiftEntityOwnershipChange(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var msg = NetShiftSerializer.Deserialize<EntityOwnershipChangeMessage>(payload);
            if (msg == null) return;
            if (NetShiftEntities.TryGet(msg.EntityId, out var identity))
            {
                identity.OwnerId = msg.OwnerId;
            }
        }

        private void HandleKicked(object senderToken, uint connectionId, ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var msg = NetShiftSerializer.Deserialize<KickMessage>(payload);
            if (msg == null) return;
            string reason = msg.Reason;
            Logger.Warning($"Kicked from server: {reason}");
            OnKicked?.Invoke(reason);
            IsAuthenticated = false;
        }

        public override void Shutdown()
        {
            _authenticatedConnections.Clear();
            IsAuthenticated = false;
            if (_stateReplicator != null)
            {
                _stateReplicator.Dispose();
                _stateReplicator = null;
            }
            base.Shutdown();
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
            if (IsRunning)
            {
                Shutdown();
            }
        }
    }
}

