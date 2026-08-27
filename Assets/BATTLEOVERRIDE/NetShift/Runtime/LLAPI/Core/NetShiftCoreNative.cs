// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using System;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation;


namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    public static class NetShiftCoreNative
    {
        private const string DllName = "netshift_core";

        /// <summary>
        /// ABI revision this C# side was written against; must equal netshift_get_abi_version().
        /// Declared outside the UNITY_EDITOR conditional because both the editor's delegate-binding
        /// path and the player's DllImport path verify it.
        ///
        /// 6: the keyframe spawn header carries the prefab's manifest index as a varint rather than
        /// a u32 id. No struct changed shape, so the sizeof() guards cannot see it - but a stale DLL
        /// writing four bytes where this side reads one slides the owner, the controller and the
        /// state payload of every keyframe record, which is precisely the unexplained corruption
        /// this counter exists to turn into a message.
        ///
        /// 7: per-entity baselines. The snapshot payload header lost its packet-level
        /// <c>is_keyframe</c> and <c>base_tick</c> - both are per record now - and a delta record
        /// gained a varint carrying the age of the baseline it was encoded against. The FfiPeerInfo
        /// growth that came with it IS visible to the sizeof() guard below; the two wire changes are
        /// not, and either alone slides every record in the packet.
        ///
        /// 8: a second delta update_type (3) whose baseline is the frame the snapshot header's new
        /// ack hint names, so it carries no baseline varint at all. Two changes, neither visible to
        /// any sizeof() guard: the header's first four padding bytes now mean something, and a delta
        /// record is one byte narrower on the common path. A reader written against 7 treats type 3
        /// as an unknown record — or, worse, a writer at 7 paired with a reader at 8 has that reader
        /// open every close-range record's state window one byte late.
        ///
        /// 9: the bandwidth policy layer. Three struct sizes moved and ARE caught below
        /// (<see cref="FfiPeerInfo"/> 96 → 104, <see cref="FfiEntityStateHistoryInfo"/> 72 → 80,
        /// <see cref="BroadcastSnapshotsPayload"/> 80 → 104), but the change that matters most is
        /// invisible to every size guard: <b>the visible-entity word changed shape</b>. Bits 29-30
        /// now carry the rate band and the entity id is 29 bits, where it was 31 with a bare LOD
        /// bit above it. A C# side written against 8 masks with 0x7FFFFFFF and gets an id with a
        /// band welded into its high bits, which resolves to no entity at all — so a mismatched
        /// pair silently replicates nothing rather than crashing.
        ///
        /// 10: value-delta encoding. A delta record's per-field payload is now a DIFFERENCE against
        /// the baseline behind a magnitude header rather than the absolute value — a quantized
        /// vector spends a small bit-width header and then only that many bits per component, and a
        /// rotation spends a mode bit, a 2-bit axis and a 4-bit header. Nothing in the native crate
        /// changed at all: it hands the same two pointers to the same codec and counts the same
        /// bytes back. That is exactly why the counter has to move — no struct size differs, no
        /// export signature differs, and no <c>sizeof()</c> guard below can see a byte of it. It is
        /// also the only wire change in this protocol's history that does not self-correct on the
        /// next snapshot: a mis-decoded delta poisons the baseline the next delta is applied to, so
        /// a mismatched pair drifts further apart every tick instead of glitching once.
        ///
        /// 11: <see cref="FfiPeerInfo"/> gained <c>DiscardedOutPtr</c>, the AOI backpressure count
        /// (104 → 112). The sizeof() guard below does see this one, so the bump is a second lock on
        /// a door that already has one — but the failure it guards is not a layout failure. A DLL
        /// at 10 beside a managed side at 11 writes nothing through that pointer, and this side
        /// then reports "no backpressure" for a server discarding entities on every tick, because
        /// its own buffer says zero. That reads as healthy rather than broken, which is exactly the
        /// vacuous zero the field was added to end, so it is worth refusing to run at all.
        ///
        /// 12: opaque context handles. <b>The largest ABI break this project has had, and the one
        /// the <c>sizeof()</c> guards see least of.</b> Every export gained a <c>ulong</c> context
        /// handle as its first argument, which no struct size can observe: a version-11 native
        /// library called with a version-12 argument list shifts every subsequent argument by one
        /// register, so a <c>connection_id</c> comes out of a handle's low half and the first
        /// out-parameter write lands wherever the shifted register pointed. Several exports also
        /// LOST arguments - the <c>is_server</c> byte on every <c>netshift_rtt_*</c> and on
        /// <c>netshift_query_connection_quality</c>, and the <c>is_server</c> out-pointer on
        /// <c>netshift_poll_event</c> - which shifts the tail again in the other direction.
        /// <c>netshift_shutdown</c> is gone entirely, replaced by
        /// <c>netshift_destroy_all_contexts</c>. Two struct sizes move and ARE caught below
        /// (<see cref="PeerEventPayload"/> 8 → 4); <see cref="SendPacketEventPayload"/> keeps its
        /// 24 bytes only because the byte it lost became explicit padding, so that one is invisible
        /// too. There is no graceful degradation available here: a mismatched pair corrupts the
        /// caller's stack on the first call, which is why this counter is the only thing standing
        /// in front of it.
        ///
        /// 13: the wire protocol has one owner. The framing — the 8-byte envelope, the LEB128
        /// sub-message header, the message-id table and the sub-message cap — used to be
        /// implemented four separate times across the two languages; it is <c>NetShiftCore/src/wire</c>
        /// now and this file reaches it through five new <c>netshift_wire_*</c> exports. No existing
        /// export changed shape and no existing struct moved, so <b>every sizeof() guard above stays
        /// silent</b> — which is precisely why this counter has to move. A version-12 DLL beside this
        /// build resolves none of the five: in the Editor that leaves five null delegates, and this
        /// side would then frame nothing or route nothing depending on which call site was reached
        /// first. A server that sends no bytes and a client that dispatches no messages both read as
        /// "the network is quiet" rather than as a version mismatch.
        ///
        /// 14: the envelope grew from 8 bytes to 12 to carry <c>authority_generation</c>, the
        /// host-migration fencing token (<c>wire::ENVELOPE_BYTES</c>, and
        /// <c>docs/NetShift_Migration_And_Transfer_Plan.md</c> §2.2). <c>netshift_wire_append</c>
        /// and <c>netshift_wire_parse_datagram</c> each gained a parameter for it, so a mismatched
        /// pair shifts an argument list — but that is the <em>lesser</em> hazard. The real one is
        /// that this changes the meaning of every byte after offset 8 in every datagram, in both
        /// directions, and does it silently: a version-13 peer reads a version-14 datagram's
        /// generation field as its first sub-message header, four bytes that will usually parse as
        /// a plausible message type and length pointing into the middle of real payload. It does
        /// not fault, it dispatches garbage — and unlike the mis-decoded delta of version 10, both
        /// ends stay convinced they are talking.
        ///
        /// <b>This constant was left at 13 when the core moved to 14, and that is its own
        /// lesson.</b> For eighteen commits a correctly matched pair logged an ABI mismatch on
        /// every single load. A guard that cries wolf permanently is worse than one that is
        /// absent, because it is the guard you learn to scroll past; and since the PlayMode suite
        /// fails on an unexpected LogError, it also could not be re-sealed while this fired —
        /// which is what turned a one-line omission into a red CI gate. Move this in the SAME
        /// commit as <c>NETSHIFT_ABI_VERSION</c>, never in a follow-up.
        /// </summary>
        private const int ExpectedAbiVersion = 14;

        /// <summary>
        /// True once the native entry points can be called.
        ///
        /// The Editor binds the exports by hand (LoadLibrary + GetProcAddress) into delegate
        /// fields that are null until LoadNativeLibrary runs, so every call site has to guard.
        /// Player builds bind by DllImport instead, where each export is a <em>method</em>, not a
        /// field: always callable, resolved lazily, throwing DllNotFoundException if the library
        /// is genuinely absent.
        ///
        /// Guarding on the delegates directly therefore could not compile for a player at all —
        /// `someMethod == null` is not a legal expression — which is what made this library
        /// unbuildable outside the Editor. Call sites use this instead, so a single expression is
        /// both valid and correct under either binding model.
        /// </summary>
#if UNITY_EDITOR
        public static bool IsBound => netshift_dispatch_command != null;
#else
        public static bool IsBound => true;
#endif

        static NetShiftCoreNative()
        {
            unsafe
            {
                // Every #[repr(C)] payload struct on the Rust side (NetShiftCore/src/ffi/bus.rs)
                // is guarded here against its C# mirror. A mismatch is silent memory
                // corruption / arbitrary pointer deref across the FFI boundary the moment
                // either side changes shape without the other - see the matching
                // assert_eq! block in NetShiftCore/src/lib.rs's test_memory_layout, which
                // is the source of truth for these expected sizes.
                if (sizeof(FfiPeerInfo) != 112)
                    Debug.LogError($"[FFI] FfiPeerInfo struct size mismatch! Expected 112, got {sizeof(FfiPeerInfo)}");

                // Not a bus payload, but it is written through an `out` pointer by four lag-comp
                // exports, so a layout drift here corrupts the caller's stack just the same.
                if (sizeof(HistoricalHit) != 36)
                    Debug.LogError($"[FFI] HistoricalHit struct size mismatch! Expected 36, got {sizeof(HistoricalHit)}");

                if (sizeof(BroadcastSnapshotsPayload) != 104)
                    Debug.LogError($"[FFI] BroadcastSnapshotsPayload struct size mismatch! Expected 104, got {sizeof(BroadcastSnapshotsPayload)}");

                if (sizeof(FfiEntityStateHistoryInfo) != 80)
                    Debug.LogError($"[FFI] FfiEntityStateHistoryInfo struct size mismatch! Expected 80, got {sizeof(FfiEntityStateHistoryInfo)}");

                if (sizeof(TestSerializationPayload) != 16)
                    Debug.LogError($"[FFI] TestSerializationPayload struct size mismatch! Expected 16, got {sizeof(TestSerializationPayload)}");

                if (sizeof(TestAoiPayload) != 32)
                    Debug.LogError($"[FFI] TestAoiPayload struct size mismatch! Expected 32, got {sizeof(TestAoiPayload)}");

                if (sizeof(TestPushSnapshotPayload) != 20)
                    Debug.LogError($"[FFI] TestPushSnapshotPayload struct size mismatch! Expected 20, got {sizeof(TestPushSnapshotPayload)}");

                if (sizeof(TestQuerySnapshotPayload) != 16)
                    Debug.LogError($"[FFI] TestQuerySnapshotPayload struct size mismatch! Expected 16, got {sizeof(TestQuerySnapshotPayload)}");

                if (sizeof(TestPredictionReconcilePayload) != 12)
                    Debug.LogError($"[FFI] TestPredictionReconcilePayload struct size mismatch! Expected 12, got {sizeof(TestPredictionReconcilePayload)}");

                if (sizeof(RegisterEntityPredictionPayload) != 8)
                    Debug.LogError($"[FFI] RegisterEntityPredictionPayload struct size mismatch! Expected 8, got {sizeof(RegisterEntityPredictionPayload)}");

                if (sizeof(ResimulatePayload) != 8)
                    Debug.LogError($"[FFI] ResimulatePayload struct size mismatch! Expected 8, got {sizeof(ResimulatePayload)}");

                if (sizeof(SendPacketEventPayload) != 24)
                    Debug.LogError($"[FFI] SendPacketEventPayload struct size mismatch! Expected 24, got {sizeof(SendPacketEventPayload)}");

                if (sizeof(StartTokioServerPayload) != 64)
                    Debug.LogError($"[FFI] StartTokioServerPayload struct size mismatch! Expected 64, got {sizeof(StartTokioServerPayload)}");

                if (sizeof(ConnectTokioClientPayload) != 16)
                    Debug.LogError($"[FFI] ConnectTokioClientPayload struct size mismatch! Expected 16, got {sizeof(ConnectTokioClientPayload)}");

                // 4 since the context refactor: `IsServer` is gone, and with it the byte that
                // forced this to 8. SendPacketEventPayload lost the same byte and did NOT change
                // size, because its slot became explicit padding ahead of an 8-aligned pointer -
                // which is exactly why ExpectedAbiVersion had to move rather than relying on these.
                if (sizeof(PeerEventPayload) != 4)
                    Debug.LogError($"[FFI] PeerEventPayload struct size mismatch! Expected 4, got {sizeof(PeerEventPayload)}");

                if (sizeof(FfiNetworkStats) != 16)
                    Debug.LogError($"[FFI] FfiNetworkStats struct size mismatch! Expected 16, got {sizeof(FfiNetworkStats)}");

                // The timing core's three out-pointer structs. Not bus payloads, but written through
                // an `out` pointer by netshift_clock_update / netshift_input_cursor_advance /
                // netshift_resolve_rewind_tick, so a layout drift corrupts the caller's stack
                // exactly as a bus payload mismatch would. All three spell their padding explicitly
                // on the Rust side (or have none); the assert_eq! block in lib.rs's
                // test_memory_layout is the source of truth for these numbers.
                if (sizeof(ClockUpdate) != 24)
                    Debug.LogError($"[FFI] ClockUpdate struct size mismatch! Expected 24, got {sizeof(ClockUpdate)}");

                if (sizeof(InputCursorResult) != 20)
                    Debug.LogError($"[FFI] InputCursorResult struct size mismatch! Expected 20, got {sizeof(InputCursorResult)}");

                if (sizeof(RewindResolution) != 16)
                    Debug.LogError($"[FFI] RewindResolution struct size mismatch! Expected 16, got {sizeof(RewindResolution)}");

                // The wire parser fills an ARRAY of these that the router then walks in place, so a
                // size drift does not merely corrupt one field - every entry past the first is read
                // from the wrong offset, and the entries carry payload offsets, so the router hands
                // handlers windows onto arbitrary parts of the received datagram.
                if (sizeof(WireSubMessage) != 12)
                    Debug.LogError($"[FFI] WireSubMessage struct size mismatch! Expected 12, got {sizeof(WireSubMessage)}");
            }

#if !UNITY_EDITOR
            // Player builds bind through DllImport and never reach BindDelegatesInternal, where the
            // editor performs this check - so without this a shipped build would run against a
            // mismatched native library with no diagnostic whatsoever. Safe to call here because
            // the DllImport is resolved on first use, unlike the editor's manually bound delegates.
            try
            {
                int actualAbi = netshift_get_abi_version();
                if (actualAbi != ExpectedAbiVersion)
                {
                    Debug.LogError($"[FFI] netshift_core.dll ABI version mismatch! C# expects {ExpectedAbiVersion}, native reports {actualAbi}. The shipped native library does not match this build.");
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[FFI] Could not query netshift_core ABI version: {e.Message}");
            }
#endif
        }

        // --- PHASE 5.5: Generalized FFI Event Bus ---

        public enum FfiEventType : int
        {
            ResimulateTick = 0,
            EntityDespawned = 1,
            SendPacket = 2,
            PeerConnected = 3,
            PeerDisconnected = 4,
            PacketReceived = 5,
            Log = 6,
            /// <summary>
            /// A transport failed to start or died afterwards. Raised from inside the spawned
            /// tokio task, which is the only place that sees a failed socket bind — the dispatch
            /// that started it has already returned success by then.
            /// </summary>
            TransportError = 7,
        }

        public enum PredictionMode : uint
        {
            ServerAuthOnly = 0,
            StrictCSP = 1,
            LooseCSP = 2,
            DeadReckoning = 3,
        }

        public enum FfiCommandType : uint
        {
            TestMath = 0,
            TestSerialization = 1,
            TestAoi = 2,
            TestPushSnapshot = 3,
            TestQuerySnapshot = 4,
            TestPredictionReconcile = 5,
            RegisterEntityPrediction = 6,
            // 7 was BroadcastSnapshots - deleted with its dead Rust handler. Deliberately
            // left unassigned rather than reused; see netshift_get_abi_version.
            InitializeUnityTransport = 8,
            StartTokioServer = 9,
            ConnectTokioClient = 10,
            SendPacket = 11,
            QueryStats = 12,
            DisconnectPeer = 13,
            ComputeAoi = 14,
            BroadcastSnapshotsFiltered = 15,
            TestTriggerPanic = 16,
            /// <summary>
            /// Tears down this context's transport, dropping the tokio runtime and releasing the
            /// bound UDP socket.
            /// </summary>
            StopTransport = 17,
            /// <summary>
            /// Starts a Steam Networking Sockets P2P listen socket (docs/NetShift_Transport_Plan.md
            /// item D). A no-op returning 0 if the native DLL was not built with Rust's `steam`
            /// Cargo feature.
            /// </summary>
            StartSteamServer = 18,
            /// <summary>Connects to a specific SteamID over P2P/SDR. Same feature-gating as
            /// <see cref="StartSteamServer"/>.</summary>
            ConnectSteamClient = 19,
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FfiNetworkStats
        {
            public ulong BytesSent;
            public uint MessagesSent;
            /// <summary>
            /// FFI events shed because the native event queue hit its ceiling. Occupies what was
            /// previously tail padding, so the struct is still 16 bytes and the sizeof guard
            /// cannot catch drift here — which is why ExpectedAbiVersion was bumped alongside it.
            /// </summary>
            public uint EventsDropped;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_poll_event_delegate(
            ulong ctx,
            int* eventType,
            uint* connectionId,
            byte* channelId,
            byte* dataPtr,
            int dataCapacity,
            int* dataLen
        );

#if UNITY_EDITOR
        // MUST stay inside UNITY_EDITOR, alongside its netshift_dispatch_command sibling below.
        // The player build declares netshift_poll_event as a DllImport in the #else branch, so a
        // shared field of the same name is a duplicate definition (CS0102) — and because that is
        // a declaration error, Roslyn aborts before binding anything else, which is why it was
        // the single error standing between this library and a shippable player build.
        public static netshift_poll_event_delegate netshift_poll_event;

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        private static IntPtr _dllHandle = IntPtr.Zero;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_dispatch_command_delegate(ulong ctx, FfiCommandType cmdType, void* payloadPtr, int len);
        public static netshift_dispatch_command_delegate netshift_dispatch_command;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_security_set_config_delegate(
            ulong ctx,
            byte edge_enabled, uint max_packets_per_sec, uint max_bytes_per_sec, uint edge_strikes,
            byte content_enabled, uint max_payload_input, uint max_inputs_sec, uint content_strikes);
        public static netshift_security_set_config_delegate netshift_security_set_config;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_security_check_packet_delegate(ulong ctx, uint connection_id, byte* payload_ptr, int len);
        public static netshift_security_check_packet_delegate netshift_security_check_packet;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_security_peer_connected_delegate(ulong ctx, uint connection_id);
        public static netshift_security_peer_connected_delegate netshift_security_peer_connected;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_security_peer_disconnected_delegate(ulong ctx, uint connection_id);
        public static netshift_security_peer_disconnected_delegate netshift_security_peer_disconnected;

        /// <summary>
        /// Destroys EVERY live context and returns how many there were.
        ///
        /// <para>Replaces the old handle-free <c>netshift_shutdown</c>, and is deliberately the only
        /// export that acts on all of them. It exists for the one case a handle cannot cover: the
        /// managed side is about to disappear along with every handle it holds - an Editor domain
        /// reload, or the library being unloaded - and a context left live would keep a UDP port
        /// bound with nothing able to reach it.</para>
        /// </summary>
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_destroy_all_contexts_delegate();
        public static netshift_destroy_all_contexts_delegate netshift_destroy_all_contexts;

        /// <summary>
        /// Creates a native context and returns its handle, or 0 if the native table is full.
        ///
        /// <para>One per <see cref="NetShiftPeer"/>. A co-hosted server and client are two contexts,
        /// which is what lets them keep separate clocks, separate input cursors and separate
        /// connection-id spaces - the three things the <c>isServer</c> byte that used to be threaded
        /// through this whole surface was standing in for.</para>
        /// </summary>
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate ulong netshift_create_context_delegate();
        public static netshift_create_context_delegate netshift_create_context;

        /// <summary>Destroys one context. Returns 1 if the handle named a live one, 0 otherwise.</summary>
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_destroy_context_delegate(ulong ctx);
        public static netshift_destroy_context_delegate netshift_destroy_context;

        /// <summary>How many contexts are live. Diagnostic; the leak tests assert on it.</summary>
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_context_count_delegate();
        public static netshift_context_count_delegate netshift_context_count;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_register_log_callback_delegate(IntPtr callback);
        public static netshift_register_log_callback_delegate netshift_register_log_callback;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_query_connection_quality_delegate(ulong ctx, uint connectionId, float* outRtt, float* outPacketLoss);
        public static netshift_query_connection_quality_delegate netshift_query_connection_quality;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_query_asserted_identity_delegate(ulong ctx, uint connectionId, ulong* outValue, int* outProvenance);
        public static netshift_query_asserted_identity_delegate netshift_query_asserted_identity;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate uint netshift_authority_generation_get_delegate(ulong ctx);
        public static netshift_authority_generation_get_delegate netshift_authority_generation_get;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_authority_generation_raise_delegate(ulong ctx, uint candidate);
        public static netshift_authority_generation_raise_delegate netshift_authority_generation_raise;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate uint netshift_authority_next_generation_delegate(ulong ctx);
        public static netshift_authority_next_generation_delegate netshift_authority_next_generation;

        // 0 = Accept, 1 = Ignore, 2 = Demote. Read-only: does NOT raise the stored generation,
        // because a peer about to ignore a datagram must not adopt the generation stamped on it.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_authority_evaluate_inbound_delegate(ulong ctx, uint senderGeneration, int isAuthority);
        public static netshift_authority_evaluate_inbound_delegate netshift_authority_evaluate_inbound;

        // Returns the generation the target would serve at, or 0 when the transfer must not proceed.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate uint netshift_authority_plan_transfer_delegate(ulong ctx, ulong targetPeerId, int targetIsReady);
        public static netshift_authority_plan_transfer_delegate netshift_authority_plan_transfer;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_reset_replication_state_delegate(ulong ctx);
        public static netshift_reset_replication_state_delegate netshift_reset_replication_state;

        // LAST_SENT_TICKS (native) gains one entry per (peer, entity) pair ever sent and
        // never shrinks on its own - call these on peer disconnect / entity despawn so a
        // long-running server doesn't grow it unbounded.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_prune_peer_replication_delegate(ulong ctx, uint connectionId);
        public static netshift_prune_peer_replication_delegate netshift_prune_peer_replication;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_prune_entity_replication_delegate(ulong ctx, uint entityId);
        public static netshift_prune_entity_replication_delegate netshift_prune_entity_replication;

        // How the delta records the native packer has written split between the two delta
        // encodings: those whose baseline is the frame the packet's ack hint names (no baseline
        // field on the wire) and those carrying a LEB128 baseline age. Both cumulative since
        // process start, so a caller measuring a window subtracts a snapshot taken at its start.
        //
        // Diagnostic. "The no-varint type covers the close-range majority" is the justification for
        // having two delta types at all, and it is a claim about a ratio - so it is measured on a
        // real workload rather than argued from the design.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate void netshift_query_delta_record_mix_delegate(ulong ctx, ulong* outAgainstAck, ulong* outWithAge);
        public static netshift_query_delta_record_mix_delegate netshift_query_delta_record_mix;

        // The two ways the bandwidth policy layer decides a (peer, entity) pair costs nothing this
        // tick — dormant (skipped before the codec ran) and elided (the codec reported an empty
        // change mask) — plus budgetBound, which is a DIFFERENT UNIT: (peer, tick) pairs whose
        // record loop stopped at the size bound, one each, not the pairs held back behind it.
        // Cumulative since process start.
        //
        // Diagnostic, and for the same reason as the pair above: "a static world costs zero" and
        // "no entity starves under a budget" are claims about records that never reach the wire, so
        // without these they could only be inferred from a byte total.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate void netshift_query_policy_counters_delegate(ulong ctx, ulong* outDormant, ulong* outElided, ulong* outBudgetBound);
        public static netshift_query_policy_counters_delegate netshift_query_policy_counters;

        // Calls the Burst codec function pointers in a payload from several native worker threads
        // at once and reports whether any of them answered differently than it did single-threaded.
        //
        // The native packer parallelises its per-peer loop, which means invoking these pointers
        // from N rayon workers simultaneously. That is safe if — and only if — what
        // BurstCompiler.CompileFunctionPointer handed over is AOT machine code; when Burst
        // compilation is off it falls back to Marshal.GetFunctionPointerForDelegate and each call
        // becomes a reverse P/Invoke into Mono from a thread Mono has never seen. Only the managed
        // side knows which one it built, so the question is asked from here.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_stress_codec_reentrancy_delegate(
            ulong ctx, void* payload, uint iterations,
            ulong* outInvocations, ulong* outMismatches, uint* outPeakConcurrency, uint* outEntities);
        public static netshift_stress_codec_reentrancy_delegate netshift_stress_codec_reentrancy;

        // Intended for a trusted login/matchmaker service, not the game client itself -
        // see the doc comment on the Rust export in lib.rs.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_generate_connect_token_delegate(
            byte* privateKeyPtr, ulong protocolId, ulong clientId, ulong expireSeconds,
            byte* serverAddrPtr, int serverAddrLen,
            byte* outBuf, int outBufCapacity, int* outLen);
        public static netshift_generate_connect_token_delegate netshift_generate_connect_token;

        // Bumped in lib.rs whenever an FFI payload struct's shape changes - checked once
        // after the native library loads (see BindDelegatesInternal) so a stale DLL is
        // caught immediately rather than surfacing as unexplained memory corruption.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_get_abi_version_delegate();
        public static netshift_get_abi_version_delegate netshift_get_abi_version;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void LogCallbackDelegate(int level, [MarshalAs(UnmanagedType.LPStr)] string message);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_push_hitbox_delegate(
            ulong ctx,
            uint entity_id, uint server_tick, 
            float pos_x, float pos_y, float pos_z, 
            float rot_x, float rot_y, float rot_z, float rot_w, 
            byte shape_type, 
            float ext_x, float ext_y, float ext_z,
            byte part_type);
        public static netshift_push_hitbox_delegate netshift_push_hitbox;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_raycast_historical_delegate(
            ulong ctx,
            float origin_x, float origin_y, float origin_z,
            float dir_x, float dir_y, float dir_z,
            float distance,
            float server_tick,
            [MarshalAs(UnmanagedType.U1)] bool use_catmull,
            out HistoricalHit out_hit);
        public static netshift_raycast_historical_delegate netshift_raycast_historical;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_clear_lag_compensator_delegate(ulong ctx);
        public static netshift_clear_lag_compensator_delegate netshift_clear_lag_compensator;

        // Creates/replaces the lag compensator with a real configured history depth
        // instead of leaving its first-use lazy-init to the native side's own fallback
        // default. Call once with NetShiftServerConfig.MaxHitboxHistoryTicks before any
        // netshift_push_hitbox for the session.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_configure_lag_compensator_delegate(ulong ctx, int historyTicks);
        public static netshift_configure_lag_compensator_delegate netshift_configure_lag_compensator;

        // Removes one entity's hitbox history (every part) and legacy snapshot buffer.
        // Without this, entity_buffers/hitbox_timelines only ever grow across
        // despawn/respawn churn - call on hitbox unregister/despawn.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_remove_hitbox_entity_delegate(ulong ctx, uint entityId);
        public static netshift_remove_hitbox_entity_delegate netshift_remove_hitbox_entity;

        // Ticks between the control points HitboxTimeline::get_interpolated_state samples when it
        // takes the Catmull-Rom rung. See NetShiftServerConfig.TicksPerSnapshot for why this is not
        // always 1 and why a mismatch is first-order rather than second-order.
        //
        // OPTIONAL EXPORT. Bound softly and never called when absent - see
        // TrySetInterpolationStride below.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_set_interpolation_stride_delegate(ulong ctx, int strideTicks);
        public static netshift_set_interpolation_stride_delegate netshift_set_interpolation_stride;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_raycast_all_historical_delegate(
            ulong ctx,
            float origin_x, float origin_y, float origin_z,
            float dir_x, float dir_y, float dir_z,
            float distance,
            float server_tick,
            [MarshalAs(UnmanagedType.U1)] bool use_catmull,
            int max_hits,
            uint[] out_entity_ids,
            byte[] out_part_types,
            float[] out_distances);
        public static netshift_raycast_all_historical_delegate netshift_raycast_all_historical;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_overlap_sphere_historical_delegate(
            ulong ctx,
            float origin_x, float origin_y, float origin_z,
            float radius,
            float server_tick,
            [MarshalAs(UnmanagedType.U1)] bool use_catmull,
            int max_hits,
            uint[] out_entity_ids,
            byte[] out_part_types);
        public static netshift_overlap_sphere_historical_delegate netshift_overlap_sphere_historical;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_sphere_cast_historical_delegate(
            ulong ctx,
            float origin_x, float origin_y, float origin_z,
            float radius,
            float dir_x, float dir_y, float dir_z,
            float distance,
            float server_tick,
            [MarshalAs(UnmanagedType.U1)] bool use_catmull,
            out HistoricalHit out_hit);
        public static netshift_sphere_cast_historical_delegate netshift_sphere_cast_historical;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_capsule_cast_historical_delegate(
            ulong ctx,
            float origin_x, float origin_y, float origin_z,
            float radius, float height,
            float dir_x, float dir_y, float dir_z,
            float distance,
            float server_tick,
            [MarshalAs(UnmanagedType.U1)] bool use_catmull,
            out HistoricalHit out_hit);
        public static netshift_capsule_cast_historical_delegate netshift_capsule_cast_historical;

        // --- Timing core: client clock controller ---
        // Configure once per session, AFTER netshift_reset_replication_state (which resets the
        // controller). Re-configuring drops the filtered offset on purpose: a value measured under
        // the old tuning is stale by whatever the tuning changed.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_clock_configure_delegate(
            ulong ctx,
            float secondsPerTick, float targetInputLeadTicks, float estimateAlpha,
            float maxTickRateCorrection, float hardSnapTicks, float correctionGain);
        public static netshift_clock_configure_delegate netshift_clock_configure;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_clock_reset_delegate(ulong ctx);
        public static netshift_clock_reset_delegate netshift_clock_reset;

        // Returns 1 on success, 0 if `out` was null or the call panicked. One call per received
        // datagram, driven off the ENVELOPE tick rather than snapshots - pings carry it too and keep
        // the estimate fed when the world is static and the broadcaster skips empty snapshots.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate byte netshift_clock_update_delegate(
            ulong ctx, uint serverTick, uint clientTick, float rttSeconds, out ClockUpdate update);
        public static netshift_clock_update_delegate netshift_clock_update;

        // --- Timing core: RTT estimator ---
        // The isServer byte these used to take is gone: the native estimator keyed by
        // (role, connection id) only because a co-hosted server and client shared one map and the
        // client uses id 0 for its single link. Each peer owns a context now, so the key is the
        // connection id alone.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_rtt_clear_delegate(ulong ctx);
        public static netshift_rtt_clear_delegate netshift_rtt_clear;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_rtt_remove_connection_delegate(ulong ctx, uint connectionId);
        public static netshift_rtt_remove_connection_delegate netshift_rtt_remove_connection;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_rtt_set_default_delegate(ulong ctx, uint connectionId);
        public static netshift_rtt_set_default_delegate netshift_rtt_set_default;

        /// <summary>Tracked round-trip time in SECONDS, or 0.1 for a connection with no entry.</summary>
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate float netshift_rtt_get_delegate(ulong ctx, uint connectionId);
        public static netshift_rtt_get_delegate netshift_rtt_get;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate byte netshift_rtt_should_send_ping_delegate(ulong ctx, uint connectionId, float nowSeconds);
        public static netshift_rtt_should_send_ping_delegate netshift_rtt_should_send_ping;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate uint netshift_rtt_record_ping_sent_delegate(ulong ctx, uint connectionId, float nowSeconds);
        public static netshift_rtt_record_ping_sent_delegate netshift_rtt_record_ping_sent;

        // Returns 1 when the sample was accepted, 0 when it was rejected as forged or replayed. A
        // rejection leaves the tracked RTT untouched: this check is the only thing between a peer
        // and an arbitrary self-reported latency being averaged into the value the lag-compensation
        // rewind bound is computed from.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate byte netshift_rtt_record_pong_delegate(
            ulong ctx, uint connectionId, uint sequence, float nowSeconds, float maxRttSeconds);
        public static netshift_rtt_record_pong_delegate netshift_rtt_record_pong;

        // --- Timing core: server input playout cursor ---
        // maxInputBufferSize MUST be the capacity actually handed to `new PeerConnection(id, cap)`,
        // because it sizes the core's mirror of the ring's occupancy under the same tick % capacity
        // rule. Disagree and the mirror's overwrite behaviour stops matching the real ring's, and
        // every playout decision after that is made against a wrong picture.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_input_cursor_configure_delegate(
            ulong ctx, uint serverInputBufferTicks, uint maxInputBufferSize,
            int maxConsecutiveInputMisses, int maxExtrapolatedInputTicks);
        public static netshift_input_cursor_configure_delegate netshift_input_cursor_configure;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_input_cursor_reset_delegate(ulong ctx);
        public static netshift_input_cursor_reset_delegate netshift_input_cursor_reset;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_input_cursor_remove_peer_delegate(ulong ctx, uint peerId);
        public static netshift_input_cursor_remove_peer_delegate netshift_input_cursor_remove_peer;

        // Call from exactly where the managed side stores into the peer's input ring, with the same
        // tick and the same payload length - not from wherever an input is accepted. The cursor
        // cannot be TOLD whether the ring holds an input at the tick it is about to move onto,
        // because that tick is what netshift_input_cursor_advance returns; this is how it knows.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_input_cursor_record_input_delegate(ulong ctx, uint peerId, uint inputTick, int payloadLen);
        public static netshift_input_cursor_record_input_delegate netshift_input_cursor_record_input;

        // Returns 1 on success, 0 if `out` was null or the call panicked.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate byte netshift_input_cursor_advance_delegate(
            ulong ctx, uint peerId, uint newestInputTick, uint serverTick, out InputCursorResult result);
        public static netshift_input_cursor_advance_delegate netshift_input_cursor_advance;

        // --- Timing core: RTT-bounded rewind clamp (the anti-lag-switch bound) ---
        // Tuning only; the clamp holds no per-session state, so netshift_reset_replication_state
        // does not touch it and it is never reset, only re-tuned. leniencySeconds is in SECONDS and
        // not ticks: everything the budget absorbs (jitter, queueing, a long frame, a GC pause) is a
        // wall-clock phenomenon, and the tick-valued literal it replaced silently tightened an
        // anti-cheat bound whenever the tick rate went up.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_rewind_clamp_configure_delegate(
            ulong ctx, float secondsPerTick, uint maxHitboxHistoryTicks,
            float maxCompensatedRttSeconds, float leniencySeconds);
        public static netshift_rewind_clamp_configure_delegate netshift_rewind_clamp_configure;

        // Returns 1 on success, 0 if `out` was null or the call panicked. One call per peer per
        // lag-compensated query. rttSeconds is the peer's SERVER-MEASURED round-trip time and is
        // passed through raw, negative "not measured yet" sentinel included - bounding the peer's
        // claim against a measurement rather than against the claim is the whole check, so the core
        // must see the real value, including the fact that there isn't one yet.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate byte netshift_resolve_rewind_tick_delegate(
            ulong ctx, uint serverTick, float requestedRenderTick, float rttSeconds, out RewindResolution result);
        public static netshift_resolve_rewind_tick_delegate netshift_resolve_rewind_tick;

        // --- Wire protocol (NetShiftCore/src/wire) ---
        //
        // The managed side's entire access to the on-wire format. There is deliberately no managed
        // encoder or decoder behind these: MessageHeader.cs and TickOutputBuffer.cs each used to
        // carry one, and between them and the two in the Rust crate the same format was written
        // four times with nothing checking that the four agreed.
        //
        // Both directions are batched to the datagram, not the sub-message, because framing is a
        // per-sub-message concern and the working agreement's budget is per peer per tick. See the
        // header comment above these exports in NetShiftCore/src/lib.rs.

        // Appends one sub-message to a datagram being assembled in `buffer`, writing the envelope
        // first when currentLen is 0 and refreshing its ack when it is not. Returns the new length,
        // or WireNeedsFlush / WireTooLarge / WireBadArgs.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_wire_append_delegate(
            byte* buffer, uint capacity, uint currentLen, uint mtu,
            uint frame, uint ackFrame, uint authorityGeneration, ushort msgType, byte* payload, uint payloadLen);
        public static netshift_wire_append_delegate netshift_wire_append;

        // One call per RECEIVED DATAGRAM, not per sub-message: returns the whole table.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_wire_parse_datagram_delegate(
            byte* data, uint len, out uint frame, out uint ackFrame, out uint authorityGeneration,
            WireSubMessage* outSubMessages, uint capacity);
        public static netshift_wire_parse_datagram_delegate netshift_wire_parse_datagram;

        // Copies the core's message-id table out. Exists so MessageType can be CHECKED against it.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_wire_message_ids_delegate(ushort* outIds, uint capacity);
        public static netshift_wire_message_ids_delegate netshift_wire_message_ids;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_wire_limits_delegate(
            out uint envelopeBytes, out uint maxPayloadSize, out uint maxSubMessages);
        public static netshift_wire_limits_delegate netshift_wire_limits;

        // The one wire export whose caller is not per datagram - and it is deliberately not on a
        // hot path. See MessageHeader.TryReadVarInt for what does read varints per record, and why.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_wire_read_varint_delegate(
            byte* data, uint len, uint offset, out uint value);
        public static netshift_wire_read_varint_delegate netshift_wire_read_varint;

        // --- Recording and the desync gate (NetShiftCore/src/transport/recording.rs,
        // NetShiftCore/src/desync.rs; docs/NetShift_Replay_And_Desync_Gate_Plan.md) ---
        //
        // Capture itself happens entirely on the Rust side, hooked at the transport layer below
        // the security filters - these exports are only the control surface (start/stop/dump,
        // the per-tick note calls) and the read-back surface a replay or the desync gate uses.
        // There is deliberately no managed recording-file parser: the on-disk format is a
        // Rust-owned line item in the plan's architecture table, the same reasoning as the wire
        // protocol exports above it.

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_recording_start_delegate(ulong ctx, float ringWindowSeconds, uint prefabManifestHash);
        public static netshift_recording_start_delegate netshift_recording_start;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_recording_stop_delegate(ulong ctx);
        public static netshift_recording_stop_delegate netshift_recording_stop;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_recording_is_active_delegate(ulong ctx);
        public static netshift_recording_is_active_delegate netshift_recording_is_active;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_recording_entry_count_delegate(ulong ctx);
        public static netshift_recording_entry_count_delegate netshift_recording_entry_count;

        // Cheap enough to call unconditionally once per tick - see the doc comment on the Rust
        // export for why an inbound packet's recorded tick is only ever this good an estimate.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_recording_note_tick_delegate(ulong ctx, uint tick);
        public static netshift_recording_note_tick_delegate netshift_recording_note_tick;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_recording_note_state_hash_delegate(ulong ctx, uint tick, ulong hash);
        public static netshift_recording_note_state_hash_delegate netshift_recording_note_state_hash;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_recording_dump_delegate(ulong ctx, byte* pathPtr, int pathLen);
        public static netshift_recording_dump_delegate netshift_recording_dump;

        // Deliberately takes no context handle - a pure function of the bytes handed to it, same
        // as netshift_get_abi_version. See desync::hash_world_state for why it sorts by entity id.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_hash_world_state_delegate(FfiEntityStateBytes* entitiesPtr, int entityCount, ulong* outHash);
        public static netshift_hash_world_state_delegate netshift_hash_world_state;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate ulong netshift_recording_load_delegate(byte* pathPtr, int pathLen);
        public static netshift_recording_load_delegate netshift_recording_load;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void netshift_recording_unload_delegate(ulong handle);
        public static netshift_recording_unload_delegate netshift_recording_unload;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_recording_loaded_header_delegate(
            ulong handle, uint* outFormatVersion, int* outAbiVersion, uint* outPrefabManifestHash, ulong* outCreatedUnixMillis);
        public static netshift_recording_loaded_header_delegate netshift_recording_loaded_header;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_recording_loaded_validate_delegate(
            ulong handle, int runningAbiVersion, uint runningPrefabManifestHash, byte* outErrorBuf, int outErrorCapacity);
        public static netshift_recording_loaded_validate_delegate netshift_recording_loaded_validate;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_recording_loaded_entry_count_delegate(ulong handle);
        public static netshift_recording_loaded_entry_count_delegate netshift_recording_loaded_entry_count;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_recording_loaded_get_entry_delegate(
            ulong handle, int index,
            byte* outDirection, uint* outTick, ulong* outWallTimeMicros, uint* outConnectionId, byte* outChannelId,
            byte* outPayloadBuf, int outPayloadCapacity, int* outRequiredPayloadLen);
        public static netshift_recording_loaded_get_entry_delegate netshift_recording_loaded_get_entry;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int netshift_recording_loaded_state_hash_count_delegate(ulong handle);
        public static netshift_recording_loaded_state_hash_count_delegate netshift_recording_loaded_state_hash_count;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public unsafe delegate int netshift_recording_loaded_copy_state_hashes_delegate(
            ulong handle, uint* outTicksBuf, ulong* outHashesBuf, int capacity);
        public static netshift_recording_loaded_copy_state_hashes_delegate netshift_recording_loaded_copy_state_hashes;

        private static string _loadedTempPath = null;
        private static string _cachedPluginsDir = null;
        private static string _cachedTempDir = null;

        private static void EnsurePathsCached()
        {
            if (_cachedPluginsDir != null) return;

            // In Unity, Application.dataPath can only be read from the main thread.
            // If we are on a background thread, we fallback to AppDomain base directory.
            try
            {
                _cachedPluginsDir = System.IO.Path.Combine(Application.dataPath, "Plugins");
                _cachedTempDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, "..", "Temp"));
            }
            catch (System.Exception)
            {
                string baseDir = System.AppDomain.CurrentDomain.BaseDirectory;
                _cachedPluginsDir = System.IO.Path.Combine(baseDir, "Assets", "Plugins");
                _cachedTempDir = System.IO.Path.Combine(baseDir, "Temp");
            }
        }

        public static unsafe void LoadNativeLibrary()
        {
            if (_dllHandle != IntPtr.Zero)
            {
                if (netshift_dispatch_command != null && netshift_push_hitbox != null) return;
                BindDelegatesInternal();
                return;
            }

            EnsurePathsCached();

            string originalDllPath = System.IO.Path.Combine(_cachedPluginsDir, "netshift_core.dll");
            if (!System.IO.File.Exists(originalDllPath))
            {
                Debug.LogError($"[NetShift] Original native library not found at {originalDllPath}");
                return;
            }

            if (!System.IO.Directory.Exists(_cachedTempDir))
            {
                System.IO.Directory.CreateDirectory(_cachedTempDir);
            }

            // Clean up old temp files first in the Temp directory
            try
            {
                if (System.IO.Directory.Exists(_cachedTempDir))
                {
                    foreach (var file in System.IO.Directory.GetFiles(_cachedTempDir, "netshift_core_temp_*.dll"))
                    {
                        try
                        {
                            string fileName = System.IO.Path.GetFileNameWithoutExtension(file);
                            string[] parts = fileName.Split('_');
                            if (parts.Length >= 5) // "netshift", "core", "temp", "{ProcessId}", "{Guid}"
                            {
                                if (int.TryParse(parts[3], out int pid))
                                {
                                    try
                                    {
                                        var proc = System.Diagnostics.Process.GetProcessById(pid);
                                        if (proc != null && !proc.HasExited)
                                        {
                                            // Process is still running, do not delete!
                                            continue;
                                        }
                                    }
                                    catch (System.ArgumentException)
                                    {
                                        // Process is not running (GetProcessById throws ArgumentException if PID does not exist)
                                    }
                                    catch (System.Exception)
                                    {
                                        // Access denied or process query failed, assume running to be safe and skip deletion
                                        continue;
                                    }
                                }
                            }
                            System.IO.File.Delete(file);
                        }
                        catch { }
                    }
                }
            }
            catch { }

            // Create a unique process-specific temp file name in the Temp directory
            int currentPid = System.Diagnostics.Process.GetCurrentProcess().Id;
            string tempDllPath = System.IO.Path.Combine(_cachedTempDir, $"netshift_core_temp_{currentPid}_{System.Guid.NewGuid().ToString().Substring(0, 8)}.dll");
            
            try
            {
                System.IO.File.Copy(originalDllPath, tempDllPath, true);
                _loadedTempPath = tempDllPath;
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[NetShift] Failed to copy native library to temp file: {ex.Message}. Falling back to original DLL.");
                tempDllPath = originalDllPath;
            }

            _dllHandle = LoadLibrary(tempDllPath);

            if (_dllHandle == IntPtr.Zero)
            {
                Debug.LogError($"[NetShift] Failed to load native library at {tempDllPath}");
                return;
            }

            BindDelegatesInternal();
            Debug.Log($"[NetShift] LoadNativeLibrary completed. Handle: {_dllHandle}, Dispatch Null? {netshift_dispatch_command == null}");
        }

        private static void CheckAbiVersion()
        {
            if (netshift_get_abi_version == null) return;
            int actual = netshift_get_abi_version();
            if (actual != ExpectedAbiVersion)
            {
                Debug.LogError($"[FFI] netshift_core.dll ABI version mismatch! C# expects {ExpectedAbiVersion}, native reports {actual}. " +
                    "The loaded DLL was built from a different version of ffi/bus.rs than this managed code was written against - " +
                    "rebuild and redeploy netshift_core.dll before trusting any FFI call.");
            }
        }

        private static void BindDelegatesInternal()
        {
            netshift_dispatch_command = GetDelegate<netshift_dispatch_command_delegate>(_dllHandle, "netshift_dispatch_command");
            netshift_security_set_config = GetDelegate<netshift_security_set_config_delegate>(_dllHandle, "netshift_security_set_config");
            netshift_security_check_packet = GetDelegate<netshift_security_check_packet_delegate>(_dllHandle, "netshift_security_check_packet");
            netshift_security_peer_connected = GetDelegate<netshift_security_peer_connected_delegate>(_dllHandle, "netshift_security_peer_connected");
            netshift_security_peer_disconnected = GetDelegate<netshift_security_peer_disconnected_delegate>(_dllHandle, "netshift_security_peer_disconnected");
            netshift_destroy_all_contexts = GetDelegate<netshift_destroy_all_contexts_delegate>(_dllHandle, "netshift_destroy_all_contexts");
            netshift_create_context = GetDelegate<netshift_create_context_delegate>(_dllHandle, "netshift_create_context");
            netshift_destroy_context = GetDelegate<netshift_destroy_context_delegate>(_dllHandle, "netshift_destroy_context");
            netshift_context_count = GetDelegate<netshift_context_count_delegate>(_dllHandle, "netshift_context_count");
            netshift_poll_event = GetDelegate<netshift_poll_event_delegate>(_dllHandle, "netshift_poll_event");
            netshift_register_log_callback = GetDelegate<netshift_register_log_callback_delegate>(_dllHandle, "netshift_register_log_callback");
            netshift_query_connection_quality = GetDelegate<netshift_query_connection_quality_delegate>(_dllHandle, "netshift_query_connection_quality");
            netshift_query_asserted_identity = GetDelegate<netshift_query_asserted_identity_delegate>(_dllHandle, "netshift_query_asserted_identity");
            netshift_authority_generation_get = GetDelegate<netshift_authority_generation_get_delegate>(_dllHandle, "netshift_authority_generation_get");
            netshift_authority_generation_raise = GetDelegate<netshift_authority_generation_raise_delegate>(_dllHandle, "netshift_authority_generation_raise");
            netshift_authority_next_generation = GetDelegate<netshift_authority_next_generation_delegate>(_dllHandle, "netshift_authority_next_generation");
            netshift_authority_evaluate_inbound = GetDelegate<netshift_authority_evaluate_inbound_delegate>(_dllHandle, "netshift_authority_evaluate_inbound");
            netshift_authority_plan_transfer = GetDelegate<netshift_authority_plan_transfer_delegate>(_dllHandle, "netshift_authority_plan_transfer");
            netshift_reset_replication_state = GetDelegate<netshift_reset_replication_state_delegate>(_dllHandle, "netshift_reset_replication_state");
            netshift_prune_peer_replication = GetDelegate<netshift_prune_peer_replication_delegate>(_dllHandle, "netshift_prune_peer_replication");
            netshift_prune_entity_replication = GetDelegate<netshift_prune_entity_replication_delegate>(_dllHandle, "netshift_prune_entity_replication");
            netshift_query_delta_record_mix = GetDelegate<netshift_query_delta_record_mix_delegate>(_dllHandle, "netshift_query_delta_record_mix");
            netshift_query_policy_counters = GetDelegate<netshift_query_policy_counters_delegate>(_dllHandle, "netshift_query_policy_counters");
            netshift_stress_codec_reentrancy = GetDelegate<netshift_stress_codec_reentrancy_delegate>(_dllHandle, "netshift_stress_codec_reentrancy");
            netshift_get_abi_version = GetDelegate<netshift_get_abi_version_delegate>(_dllHandle, "netshift_get_abi_version");
            CheckAbiVersion();
            netshift_generate_connect_token = GetDelegate<netshift_generate_connect_token_delegate>(_dllHandle, "netshift_generate_connect_token");

            netshift_push_hitbox = GetDelegate<netshift_push_hitbox_delegate>(_dllHandle, "netshift_push_hitbox");
            netshift_raycast_historical = GetDelegate<netshift_raycast_historical_delegate>(_dllHandle, "netshift_raycast_historical");
            netshift_clear_lag_compensator = GetDelegate<netshift_clear_lag_compensator_delegate>(_dllHandle, "netshift_clear_lag_compensator");
            netshift_configure_lag_compensator = GetDelegate<netshift_configure_lag_compensator_delegate>(_dllHandle, "netshift_configure_lag_compensator");
            netshift_set_interpolation_stride = TryGetDelegate<netshift_set_interpolation_stride_delegate>(_dllHandle, "netshift_set_interpolation_stride");
            netshift_remove_hitbox_entity = GetDelegate<netshift_remove_hitbox_entity_delegate>(_dllHandle, "netshift_remove_hitbox_entity");
            netshift_raycast_all_historical = GetDelegate<netshift_raycast_all_historical_delegate>(_dllHandle, "netshift_raycast_all_historical");
            netshift_overlap_sphere_historical = GetDelegate<netshift_overlap_sphere_historical_delegate>(_dllHandle, "netshift_overlap_sphere_historical");
            netshift_sphere_cast_historical = GetDelegate<netshift_sphere_cast_historical_delegate>(_dllHandle, "netshift_sphere_cast_historical");
            netshift_capsule_cast_historical = GetDelegate<netshift_capsule_cast_historical_delegate>(_dllHandle, "netshift_capsule_cast_historical");

            netshift_clock_configure = GetDelegate<netshift_clock_configure_delegate>(_dllHandle, "netshift_clock_configure");
            netshift_clock_reset = GetDelegate<netshift_clock_reset_delegate>(_dllHandle, "netshift_clock_reset");
            netshift_clock_update = GetDelegate<netshift_clock_update_delegate>(_dllHandle, "netshift_clock_update");
            netshift_rtt_clear = GetDelegate<netshift_rtt_clear_delegate>(_dllHandle, "netshift_rtt_clear");
            netshift_rtt_remove_connection = GetDelegate<netshift_rtt_remove_connection_delegate>(_dllHandle, "netshift_rtt_remove_connection");
            netshift_rtt_set_default = GetDelegate<netshift_rtt_set_default_delegate>(_dllHandle, "netshift_rtt_set_default");
            netshift_rtt_get = GetDelegate<netshift_rtt_get_delegate>(_dllHandle, "netshift_rtt_get");
            netshift_rtt_should_send_ping = GetDelegate<netshift_rtt_should_send_ping_delegate>(_dllHandle, "netshift_rtt_should_send_ping");
            netshift_rtt_record_ping_sent = GetDelegate<netshift_rtt_record_ping_sent_delegate>(_dllHandle, "netshift_rtt_record_ping_sent");
            netshift_rtt_record_pong = GetDelegate<netshift_rtt_record_pong_delegate>(_dllHandle, "netshift_rtt_record_pong");
            netshift_input_cursor_configure = GetDelegate<netshift_input_cursor_configure_delegate>(_dllHandle, "netshift_input_cursor_configure");
            netshift_input_cursor_reset = GetDelegate<netshift_input_cursor_reset_delegate>(_dllHandle, "netshift_input_cursor_reset");
            netshift_input_cursor_remove_peer = GetDelegate<netshift_input_cursor_remove_peer_delegate>(_dllHandle, "netshift_input_cursor_remove_peer");
            netshift_input_cursor_record_input = GetDelegate<netshift_input_cursor_record_input_delegate>(_dllHandle, "netshift_input_cursor_record_input");
            netshift_input_cursor_advance = GetDelegate<netshift_input_cursor_advance_delegate>(_dllHandle, "netshift_input_cursor_advance");
            netshift_rewind_clamp_configure = GetDelegate<netshift_rewind_clamp_configure_delegate>(_dllHandle, "netshift_rewind_clamp_configure");
            netshift_resolve_rewind_tick = GetDelegate<netshift_resolve_rewind_tick_delegate>(_dllHandle, "netshift_resolve_rewind_tick");
            netshift_wire_append = GetDelegate<netshift_wire_append_delegate>(_dllHandle, "netshift_wire_append");
            netshift_wire_parse_datagram = GetDelegate<netshift_wire_parse_datagram_delegate>(_dllHandle, "netshift_wire_parse_datagram");
            netshift_wire_message_ids = GetDelegate<netshift_wire_message_ids_delegate>(_dllHandle, "netshift_wire_message_ids");
            netshift_wire_limits = GetDelegate<netshift_wire_limits_delegate>(_dllHandle, "netshift_wire_limits");
            netshift_wire_read_varint = GetDelegate<netshift_wire_read_varint_delegate>(_dllHandle, "netshift_wire_read_varint");
            netshift_recording_start = GetDelegate<netshift_recording_start_delegate>(_dllHandle, "netshift_recording_start");
            netshift_recording_stop = GetDelegate<netshift_recording_stop_delegate>(_dllHandle, "netshift_recording_stop");
            netshift_recording_is_active = GetDelegate<netshift_recording_is_active_delegate>(_dllHandle, "netshift_recording_is_active");
            netshift_recording_entry_count = GetDelegate<netshift_recording_entry_count_delegate>(_dllHandle, "netshift_recording_entry_count");
            netshift_recording_note_tick = GetDelegate<netshift_recording_note_tick_delegate>(_dllHandle, "netshift_recording_note_tick");
            netshift_recording_note_state_hash = GetDelegate<netshift_recording_note_state_hash_delegate>(_dllHandle, "netshift_recording_note_state_hash");
            netshift_recording_dump = GetDelegate<netshift_recording_dump_delegate>(_dllHandle, "netshift_recording_dump");
            netshift_hash_world_state = GetDelegate<netshift_hash_world_state_delegate>(_dllHandle, "netshift_hash_world_state");
            netshift_recording_load = GetDelegate<netshift_recording_load_delegate>(_dllHandle, "netshift_recording_load");
            netshift_recording_unload = GetDelegate<netshift_recording_unload_delegate>(_dllHandle, "netshift_recording_unload");
            netshift_recording_loaded_header = GetDelegate<netshift_recording_loaded_header_delegate>(_dllHandle, "netshift_recording_loaded_header");
            netshift_recording_loaded_validate = GetDelegate<netshift_recording_loaded_validate_delegate>(_dllHandle, "netshift_recording_loaded_validate");
            netshift_recording_loaded_entry_count = GetDelegate<netshift_recording_loaded_entry_count_delegate>(_dllHandle, "netshift_recording_loaded_entry_count");
            netshift_recording_loaded_get_entry = GetDelegate<netshift_recording_loaded_get_entry_delegate>(_dllHandle, "netshift_recording_loaded_get_entry");
            netshift_recording_loaded_state_hash_count = GetDelegate<netshift_recording_loaded_state_hash_count_delegate>(_dllHandle, "netshift_recording_loaded_state_hash_count");
            netshift_recording_loaded_copy_state_hashes = GetDelegate<netshift_recording_loaded_copy_state_hashes_delegate>(_dllHandle, "netshift_recording_loaded_copy_state_hashes");
        }

        private static T GetDelegate<T>(IntPtr hModule, string procName) where T : class
        {
            IntPtr ptr = GetProcAddress(hModule, procName);
            if (ptr == IntPtr.Zero)
            {
                Debug.LogError($"[FFI] Failed to bind native function '{procName}'. The DLL might be outdated or corrupt.");
                return null;
            }
            return Marshal.GetDelegateForFunctionPointer<T>(ptr);
        }

        /// <summary>
        /// Binds an OPTIONAL export: absent is a legitimate outcome, not a corrupt DLL, so this is
        /// silent where <see cref="GetDelegate{T}"/> logs an error.
        ///
        /// Reserved for exports whose absence changes tuning rather than correctness. Everything the
        /// managed side genuinely cannot run without must go through GetDelegate, where a missing
        /// symbol is loud.
        /// </summary>
        private static T TryGetDelegate<T>(IntPtr hModule, string procName) where T : class
        {
            IntPtr ptr = GetProcAddress(hModule, procName);
            if (ptr == IntPtr.Zero) return null;
            return Marshal.GetDelegateForFunctionPointer<T>(ptr);
        }

        /// <summary>
        /// Hands the native lag compensator the tick stride its Catmull-Rom control points must be
        /// sampled at, and reports whether the running core accepted it.
        ///
        /// Split out so the two binding models present one call site. It is a no-op returning false
        /// against a core built before the export existed — which is the state of the shipped DLL at
        /// the time of writing: <c>get_interpolated_state</c> documents the stride conditional as
        /// not yet implemented and asks for the value to be plumbed from configuration first. This
        /// is that plumbing. Nothing regresses while it is unimplemented; the server keeps striding
        /// by 1, which is what it does today.
        /// </summary>
        public static bool TrySetInterpolationStride(ulong ctx, int strideTicks)
        {
            if (netshift_set_interpolation_stride == null) return false;
            netshift_set_interpolation_stride(ctx, strideTicks);
            return true;
        }

        public static void UnloadNativeLibrary()
        {
            if (_dllHandle != IntPtr.Zero)
            {
                if (netshift_register_log_callback != null)
                {
                    try { netshift_register_log_callback(IntPtr.Zero); } catch { }
                }

                if (netshift_destroy_all_contexts != null)
                {
                    // Every managed handle is about to become unreachable, so anything still live
                    // has to go with it or its socket stays bound for the rest of the process.
                    try { netshift_destroy_all_contexts(); } catch { }
                }

                System.Threading.Thread.Sleep(300);

                FreeLibrary(_dllHandle);
                _dllHandle = IntPtr.Zero;

                netshift_dispatch_command = null;
                netshift_security_set_config = null;
                netshift_security_check_packet = null;
                netshift_security_peer_connected = null;
                netshift_security_peer_disconnected = null;
                netshift_destroy_all_contexts = null;
                netshift_create_context = null;
                netshift_destroy_context = null;
                netshift_context_count = null;
                netshift_poll_event = null;
                netshift_register_log_callback = null;
                netshift_query_connection_quality = null;
                netshift_query_asserted_identity = null;
                netshift_authority_generation_get = null;
                netshift_authority_generation_raise = null;
                netshift_authority_next_generation = null;
                netshift_authority_evaluate_inbound = null;
                netshift_authority_plan_transfer = null;
                netshift_reset_replication_state = null;
                netshift_prune_peer_replication = null;
                netshift_prune_entity_replication = null;
                netshift_query_delta_record_mix = null;
                netshift_query_policy_counters = null;
                netshift_stress_codec_reentrancy = null;
                netshift_generate_connect_token = null;
                netshift_get_abi_version = null;

                netshift_push_hitbox = null;
                netshift_raycast_historical = null;
                netshift_clear_lag_compensator = null;
                netshift_configure_lag_compensator = null;
                netshift_set_interpolation_stride = null;
                netshift_remove_hitbox_entity = null;
                netshift_raycast_all_historical = null;
                netshift_overlap_sphere_historical = null;
                netshift_sphere_cast_historical = null;
                netshift_capsule_cast_historical = null;

                netshift_clock_configure = null;
                netshift_clock_reset = null;
                netshift_clock_update = null;
                netshift_rtt_clear = null;
                netshift_rtt_remove_connection = null;
                netshift_rtt_set_default = null;
                netshift_rtt_get = null;
                netshift_rtt_should_send_ping = null;
                netshift_rtt_record_ping_sent = null;
                netshift_rtt_record_pong = null;
                netshift_input_cursor_configure = null;
                netshift_input_cursor_reset = null;
                netshift_input_cursor_remove_peer = null;
                netshift_input_cursor_record_input = null;
                netshift_input_cursor_advance = null;
                netshift_rewind_clamp_configure = null;
                netshift_resolve_rewind_tick = null;
                netshift_wire_append = null;
                netshift_wire_parse_datagram = null;
                netshift_wire_message_ids = null;
                netshift_wire_limits = null;
                netshift_wire_read_varint = null;
                netshift_recording_start = null;
                netshift_recording_stop = null;
                netshift_recording_is_active = null;
                netshift_recording_entry_count = null;
                netshift_recording_note_tick = null;
                netshift_recording_note_state_hash = null;
                netshift_recording_dump = null;
                netshift_hash_world_state = null;
                netshift_recording_load = null;
                netshift_recording_unload = null;
                netshift_recording_loaded_header = null;
                netshift_recording_loaded_validate = null;
                netshift_recording_loaded_entry_count = null;
                netshift_recording_loaded_get_entry = null;
                netshift_recording_loaded_state_hash_count = null;
                netshift_recording_loaded_copy_state_hashes = null;

                if (!string.IsNullOrEmpty(_loadedTempPath))
                {
                    try
                    {
                        if (System.IO.File.Exists(_loadedTempPath))
                        {
                            System.IO.File.Delete(_loadedTempPath);
                        }
                    }
                    catch { }
                    _loadedTempPath = null;
                }
            }
        }
#else
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static unsafe extern int netshift_poll_event(
            ulong ctx,
            int* eventType,
            uint* connectionId,
            byte* channelId,
            byte* dataPtr,
            int dataCapacity,
            int* dataLen
        );

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static unsafe extern int netshift_dispatch_command(ulong ctx, FfiCommandType cmdType, void* payloadPtr, int len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_security_set_config(
            ulong ctx,
            byte edge_enabled, uint max_packets_per_sec, uint max_bytes_per_sec, uint edge_strikes,
            byte content_enabled, uint max_payload_input, uint max_inputs_sec, uint content_strikes);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static unsafe extern int netshift_security_check_packet(ulong ctx, uint connection_id, byte* payload_ptr, int len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_security_peer_connected(ulong ctx, uint connection_id);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_security_peer_disconnected(ulong ctx, uint connection_id);

        /// <summary>See the Editor branch's copy for what this is and why it takes no handle.</summary>
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_destroy_all_contexts();

        /// <summary>See the Editor branch's copy.</summary>
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern ulong netshift_create_context();

        /// <summary>See the Editor branch's copy.</summary>
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_destroy_context(ulong ctx);

        /// <summary>See the Editor branch's copy.</summary>
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_context_count();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_register_log_callback(IntPtr callback);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static unsafe extern int netshift_query_connection_quality(ulong ctx, uint connectionId, float* outRtt, float* outPacketLoss);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static unsafe extern int netshift_query_asserted_identity(ulong ctx, uint connectionId, ulong* outValue, int* outProvenance);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint netshift_authority_generation_get(ulong ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_authority_generation_raise(ulong ctx, uint candidate);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint netshift_authority_next_generation(ulong ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_authority_evaluate_inbound(ulong ctx, uint senderGeneration, int isAuthority);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint netshift_authority_plan_transfer(ulong ctx, ulong targetPeerId, int targetIsReady);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_reset_replication_state(ulong ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_prune_peer_replication(ulong ctx, uint connectionId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_prune_entity_replication(ulong ctx, uint entityId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static unsafe extern void netshift_query_delta_record_mix(ulong ctx, ulong* outAgainstAck, ulong* outWithAge);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static unsafe extern void netshift_query_policy_counters(ulong ctx, ulong* outDormant, ulong* outElided, ulong* outBudgetBound);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static unsafe extern int netshift_stress_codec_reentrancy(
            ulong ctx, void* payload, uint iterations,
            ulong* outInvocations, ulong* outMismatches, uint* outPeakConcurrency, uint* outEntities);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static unsafe extern int netshift_generate_connect_token(
            byte* privateKeyPtr, ulong protocolId, ulong clientId, ulong expireSeconds,
            byte* serverAddrPtr, int serverAddrLen,
            byte* outBuf, int outBufCapacity, int* outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_get_abi_version();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_push_hitbox(
            ulong ctx,
            uint entity_id, uint server_tick, 
            float pos_x, float pos_y, float pos_z, 
            float rot_x, float rot_y, float rot_z, float rot_w, 
            byte shape_type, 
            float ext_x, float ext_y, float ext_z,
            byte part_type);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_raycast_historical(
            ulong ctx,
            float origin_x, float origin_y, float origin_z,
            float dir_x, float dir_y, float dir_z,
            float distance,
            float server_tick,
            [MarshalAs(UnmanagedType.U1)] bool use_catmull,
            out HistoricalHit out_hit);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_clear_lag_compensator(ulong ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_configure_lag_compensator(ulong ctx, int historyTicks);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_remove_hitbox_entity(ulong ctx, uint entityId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_set_interpolation_stride(ulong ctx, int strideTicks);

        // Latched after the first EntryPointNotFoundException. A DllImport binds lazily and throws
        // per call, so without this a core that predates the export would pay a thrown exception on
        // every server start rather than once.
        private static bool _interpolationStrideUnavailable;

        /// <summary>See the Editor branch's copy for what this is and why it may legitimately fail.</summary>
        public static bool TrySetInterpolationStride(ulong ctx, int strideTicks)
        {
            if (_interpolationStrideUnavailable) return false;
            try
            {
                netshift_set_interpolation_stride(ctx, strideTicks);
                return true;
            }
            catch (EntryPointNotFoundException)
            {
                _interpolationStrideUnavailable = true;
                return false;
            }
        }

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_raycast_all_historical(
            ulong ctx,
            float origin_x, float origin_y, float origin_z,
            float dir_x, float dir_y, float dir_z,
            float distance,
            float server_tick,
            [MarshalAs(UnmanagedType.U1)] bool use_catmull,
            int max_hits,
            uint[] out_entity_ids,
            byte[] out_part_types,
            float[] out_distances);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_overlap_sphere_historical(
            ulong ctx,
            float origin_x, float origin_y, float origin_z,
            float radius,
            float server_tick,
            [MarshalAs(UnmanagedType.U1)] bool use_catmull,
            int max_hits,
            uint[] out_entity_ids,
            byte[] out_part_types);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_sphere_cast_historical(
            ulong ctx,
            float origin_x, float origin_y, float origin_z,
            float radius,
            float dir_x, float dir_y, float dir_z,
            float distance,
            float server_tick,
            [MarshalAs(UnmanagedType.U1)] bool use_catmull,
            out HistoricalHit out_hit);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_capsule_cast_historical(
            ulong ctx,
            float origin_x, float origin_y, float origin_z,
            float radius, float height,
            float dir_x, float dir_y, float dir_z,
            float distance,
            float server_tick,
            [MarshalAs(UnmanagedType.U1)] bool use_catmull,
            out HistoricalHit out_hit);

        // --- Timing core (NetShiftCore/src/timing) ---
        // See the Editor branch's copies for what each of these means and the contracts they carry.

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_clock_configure(
            ulong ctx,
            float secondsPerTick, float targetInputLeadTicks, float estimateAlpha,
            float maxTickRateCorrection, float hardSnapTicks, float correctionGain);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_clock_reset(ulong ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte netshift_clock_update(
            ulong ctx, uint serverTick, uint clientTick, float rttSeconds, out ClockUpdate update);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_rtt_clear(ulong ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_rtt_remove_connection(ulong ctx, uint connectionId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_rtt_set_default(ulong ctx, uint connectionId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern float netshift_rtt_get(ulong ctx, uint connectionId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte netshift_rtt_should_send_ping(ulong ctx, uint connectionId, float nowSeconds);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint netshift_rtt_record_ping_sent(ulong ctx, uint connectionId, float nowSeconds);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte netshift_rtt_record_pong(
            ulong ctx, uint connectionId, uint sequence, float nowSeconds, float maxRttSeconds);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_input_cursor_configure(
            ulong ctx, uint serverInputBufferTicks, uint maxInputBufferSize,
            int maxConsecutiveInputMisses, int maxExtrapolatedInputTicks);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_input_cursor_reset(ulong ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_input_cursor_remove_peer(ulong ctx, uint peerId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_input_cursor_record_input(ulong ctx, uint peerId, uint inputTick, int payloadLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte netshift_input_cursor_advance(
            ulong ctx, uint peerId, uint newestInputTick, uint serverTick, out InputCursorResult result);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_rewind_clamp_configure(
            ulong ctx, float secondsPerTick, uint maxHitboxHistoryTicks,
            float maxCompensatedRttSeconds, float leniencySeconds);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte netshift_resolve_rewind_tick(
            ulong ctx, uint serverTick, float requestedRenderTick, float rttSeconds, out RewindResolution result);

        // --- Wire protocol (NetShiftCore/src/wire) ---
        // See the Editor branch's copies for what each of these means and the contracts they carry.

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int netshift_wire_append(
            byte* buffer, uint capacity, uint currentLen, uint mtu,
            uint frame, uint ackFrame, uint authorityGeneration, ushort msgType, byte* payload, uint payloadLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int netshift_wire_parse_datagram(
            byte* data, uint len, out uint frame, out uint ackFrame, out uint authorityGeneration,
            WireSubMessage* outSubMessages, uint capacity);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int netshift_wire_message_ids(ushort* outIds, uint capacity);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_wire_limits(
            out uint envelopeBytes, out uint maxPayloadSize, out uint maxSubMessages);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int netshift_wire_read_varint(
            byte* data, uint len, uint offset, out uint value);

        // --- Recording and the desync gate ---
        // See the Editor branch's copies for what each of these means and the contracts they carry.

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_recording_start(ulong ctx, float ringWindowSeconds, uint prefabManifestHash);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_recording_stop(ulong ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_recording_is_active(ulong ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_recording_entry_count(ulong ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_recording_note_tick(ulong ctx, uint tick);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_recording_note_state_hash(ulong ctx, uint tick, ulong hash);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int netshift_recording_dump(ulong ctx, byte* pathPtr, int pathLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int netshift_hash_world_state(FfiEntityStateBytes* entitiesPtr, int entityCount, ulong* outHash);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe ulong netshift_recording_load(byte* pathPtr, int pathLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void netshift_recording_unload(ulong handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int netshift_recording_loaded_header(
            ulong handle, uint* outFormatVersion, int* outAbiVersion, uint* outPrefabManifestHash, ulong* outCreatedUnixMillis);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int netshift_recording_loaded_validate(
            ulong handle, int runningAbiVersion, uint runningPrefabManifestHash, byte* outErrorBuf, int outErrorCapacity);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_recording_loaded_entry_count(ulong handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int netshift_recording_loaded_get_entry(
            ulong handle, int index,
            byte* outDirection, uint* outTick, ulong* outWallTimeMicros, uint* outConnectionId, byte* outChannelId,
            byte* outPayloadBuf, int outPayloadCapacity, int* outRequiredPayloadLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int netshift_recording_loaded_state_hash_count(ulong handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe int netshift_recording_loaded_copy_state_hashes(
            ulong handle, uint* outTicksBuf, ulong* outHashesBuf, int capacity);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void LogCallbackDelegate(int level, [MarshalAs(UnmanagedType.LPStr)] string message);

        // Player builds resolve exports through DllImport, so there is no LoadLibrary/FreeLibrary
        // pair to manage and loading is a no-op. Unloading is NOT: the native side still owns a
        // bound UDP socket and a running tokio loop, and netshift_destroy_all_contexts releases them.
        public static void LoadNativeLibrary() { }

        public static void UnloadNativeLibrary()
        {
            // Every managed handle dies with the process, so anything still live has to be torn
            // down here or its socket stays bound until the OS reclaims it.
            try { netshift_destroy_all_contexts(); } catch { }
        }

        /// <summary>
        /// Installs the process-exit hook for player builds.
        ///
        /// The Editor gets this from NativeHotReloadHelper, which is the ONLY caller of
        /// UnloadNativeLibrary anywhere — so a shipped build previously never tore the native side
        /// down at all, and the socket stayed bound until the process died.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void InstallNativeShutdownHook()
        {
            Application.quitting += UnloadNativeLibrary;
        }
#endif

        /// <summary>
        /// Cumulative counts of the two delta record encodings the native packer has written since
        /// process start: <paramref name="againstAck"/> for records whose baseline is the frame the
        /// packet's ack hint names and which therefore carry no baseline field, and
        /// <paramref name="withAge"/> for records carrying a LEB128 baseline age.
        ///
        /// <para>Both zero if the native library is not bound, so a caller can read them
        /// unconditionally. Cumulative, so measuring a window means subtracting a reading taken at
        /// its start — there is deliberately no reset, because a reset is a second piece of state
        /// two callers can disagree about.</para>
        /// </summary>
        /// <summary>
        /// Creates a native context, or returns 0 if the native library is not bound or the table
        /// is full. One per <see cref="NetShiftPeer"/>; pair with <see cref="DestroyContext"/>.
        /// </summary>
        public static ulong CreateContext()
        {
            if (!IsBound) return 0;
            return netshift_create_context();
        }

        /// <summary>
        /// Destroys a context. Safe to call with 0 or with a handle already destroyed - both report
        /// false rather than throwing, because peer teardown runs from OnDestroy and OnApplicationQuit
        /// and can legitimately arrive twice.
        /// </summary>
        public static bool DestroyContext(ulong ctx)
        {
            if (!IsBound || ctx == 0) return false;
            return netshift_destroy_context(ctx) != 0;
        }

        /// <summary>How many native contexts are live, or -1 if the library is not bound.</summary>
        public static int LiveContextCount()
        {
            if (!IsBound) return -1;
            return netshift_context_count();
        }

        public static unsafe void QueryDeltaRecordMix(ulong ctx, out ulong againstAck, out ulong withAge)
        {
            againstAck = 0;
            withAge = 0;
            if (!IsBound || ctx == 0) return;
            ulong a = 0, w = 0;
            netshift_query_delta_record_mix(ctx, &a, &w);
            againstAck = a;
            withAge = w;
        }

        /// <summary>
        /// Cumulative counters for the native bandwidth policy layer.
        ///
        /// <para><paramref name="dormant"/> and <paramref name="elided"/> are the two ways it
        /// decides a (peer, entity) pair costs nothing on a tick. <paramref name="dormant"/>: the
        /// state this peer already holds for that entity IS the current state, so no codec ran at
        /// all. <paramref name="elided"/>: the codec ran and reported an empty change mask, which
        /// is the per-peer case the entity-level test cannot see.</para>
        ///
        /// <para><paramref name="peerTicksBudgetBound"/> IS NOT A RECORD COUNT. It counts
        /// (peer, tick) pairs whose record loop stopped at the size bound — once per peer per tick,
        /// because the packer breaks there and never walks the pairs behind it. Those held-back
        /// pairs typically outnumber this by an order of magnitude, so read it against
        /// <c>ticks × peers</c>: the ratio is the fraction of peer-ticks the budget bound on, and
        /// 1.0 means every peer hit its cap on every tick. Hitting the bound is normal under a cap;
        /// the deferral it causes is bounded, which is what makes the starvation property testable —
        /// and that property is asserted natively, in
        /// <c>NetShiftCore/src/core/policy_tests.rs</c>, where the per-(peer, entity) send history
        /// is readable.</para>
        ///
        /// <para>All zero if the native library is not bound. Cumulative, so measuring a window
        /// means subtracting a reading taken at its start.</para>
        /// </summary>
        public static unsafe void QueryPolicyCounters(ulong ctx, out ulong dormant, out ulong elided, out ulong peerTicksBudgetBound)
        {
            dormant = 0;
            elided = 0;
            peerTicksBudgetBound = 0;
            if (!IsBound || ctx == 0) return;
            ulong d = 0, e = 0, b = 0;
            netshift_query_policy_counters(ctx, &d, &e, &b);
            dormant = d;
            elided = e;
            peerTicksBudgetBound = b;
        }

        /// <summary>
        /// What one run of <see cref="StressCodecReentrancy"/> found.
        /// </summary>
        public struct CodecStressReport
        {
            /// <summary>Codec calls made on worker threads, excluding the single-threaded reference pass.</summary>
            public ulong Invocations;
            /// <summary>Calls whose byte count or bytes differed from the single-threaded reference.</summary>
            public ulong Mismatches;
            /// <summary>
            /// The most threads observed inside a codec call at the same time. <b>1 means the run
            /// proved nothing</b> — no two calls overlapped, so re-entrancy was never exercised and
            /// a zero mismatch count is meaningless. Assert on this.
            /// </summary>
            public uint PeakConcurrency;
            /// <summary>Entities that carried both function pointers and a usable state ring.</summary>
            public uint EntitiesExercised;
        }

        /// <summary>
        /// Hammers every codec function pointer in <paramref name="payload"/> from several native
        /// worker threads at once and reports whether any answered differently than it did
        /// single-threaded.
        ///
        /// <para>This is the evidence the native packer's parallel per-peer loop stands on. That
        /// loop invokes <c>SerializeKeyframeRaw</c> / <c>SerializeDeltaRaw</c> from N rayon workers
        /// simultaneously, and "a Burst static that allocates nothing managed should be re-entrant"
        /// is an argument rather than a measurement — and not unconditionally true, because
        /// <c>BurstCompiler.CompileFunctionPointer</c> falls back to
        /// <c>Marshal.GetFunctionPointerForDelegate</c> when Burst compilation is off, turning each
        /// call into a reverse P/Invoke into Mono from a foreign thread.</para>
        ///
        /// <para>Returns false if the native library is not bound or the call failed; the report is
        /// then all zeroes.</para>
        /// </summary>
        public static unsafe bool StressCodecReentrancy(
            ulong ctx, void* payload, uint iterations, out CodecStressReport report)
        {
            report = default;
            if (!IsBound || ctx == 0 || payload == null) return false;
            ulong invocations = 0, mismatches = 0;
            uint peak = 0, entities = 0;
            int rc = netshift_stress_codec_reentrancy(
                ctx, payload, iterations, &invocations, &mismatches, &peak, &entities);
            if (rc != 0) return false;
            report = new CodecStressReport
            {
                Invocations = invocations,
                Mismatches = mismatches,
                PeakConcurrency = peak,
                EntitiesExercised = entities
            };
            return true;
        }

        public static unsafe int SafeDispatch(ulong ctx, FfiCommandType cmd, void* payload, int len, string context = "")
        {
            if (!IsBound)
            {
#if UNITY_EDITOR
                if (UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    Debug.LogWarning($"[FFI] netshift_dispatch_command is NULL! Attempting auto-recovery by calling LoadNativeLibrary...");
                    LoadNativeLibrary();
                }
#endif
                if (!IsBound)
                {
#if UNITY_EDITOR
                    if (UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode)
                    {
                        Debug.LogWarning($"[FFI] netshift_dispatch_command is NULL! Cannot dispatch {cmd} ({context})");
                    }
#endif
                    return -1;
                }
            }
            if (ctx == 0)
            {
                Debug.LogError($"[FFI] {cmd} ({context}) dispatched with a null context handle - the caller has no native context, so this call could only ever have been a no-op.");
                return -1;
            }
            int result = netshift_dispatch_command(ctx, cmd, payload, len);
            if (result < 0)
            {
                Debug.LogError($"[FFI] netshift_dispatch_command failed for {cmd} ({context}) with code {result}");
            }
            return result;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ResimulatePayload
        {
            public uint entityId;
            public uint tick;
        }

        /// <summary>
        /// Payload for <see cref="FfiCommandType.SendPacket"/>.
        ///
        /// <para><c>IsServer</c> used to sit behind <see cref="ChannelId"/> and chose which of the
        /// two native transport globals to send through. There is one transport per context now, so
        /// the field is gone and its byte is spelled as explicit padding - the struct is still 24
        /// bytes, so the guard above cannot see the change.</para>
        /// </summary>
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public unsafe struct SendPacketEventPayload
        {
            public uint ConnectionId;
            public byte ChannelId;
            private byte _pad0;
            private ushort _pad1;
            public byte* DataPtr;
            public int DataLen;
        }

        [StructLayout(LayoutKind.Sequential)]
        public unsafe struct StartTokioServerPayload
        {
            public byte* BindAddr;
            public int BindAddrLen;
            // renetcode NETCODE_KEY_BYTES == 32. All-zero is rejected natively (see
            // lib.rs's StartTokioServer handler) - Unsecure mode is not reachable
            // through this payload.
            public fixed byte PrivateKey[32];
            public ulong ProtocolId;
            /// <summary>Netcode connection slots; previously hardcoded to 64 natively.</summary>
            public uint MaxClients;
            /// <summary>Explicit tail padding, mirroring _pad0 in the Rust struct.</summary>
            public uint Pad0;
        }

        [StructLayout(LayoutKind.Sequential)]
        public unsafe struct ConnectTokioClientPayload
        {
            // A serialized renetcode ConnectToken (see netshift_generate_connect_token),
            // issued by a trusted login/matchmaker service and delivered to the client
            // out of band. The destination server address is embedded in the token, so
            // there is no separate address field here.
            public byte* ConnectTokenPtr;
            public int ConnectTokenLen;
        }

        /// <summary>
        /// Payload for <see cref="FfiCommandType.DisconnectPeer"/> and
        /// <see cref="FfiCommandType.StopTransport"/>. <c>StopTransport</c> ignores
        /// <see cref="ConnectionId"/> - a context has exactly one transport.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct PeerEventPayload
        {
            public uint ConnectionId;
        }

        /// <summary>Payload for <see cref="FfiCommandType.StartSteamServer"/>.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct StartSteamServerPayload
        {
            public int VirtualPort;
            public uint AppId;
        }

        /// <summary>Payload for <see cref="FfiCommandType.ConnectSteamClient"/>.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct ConnectSteamClientPayload
        {
            public ulong RemoteSteamId;
            public int VirtualPort;
            public uint AppId;
        }

        [StructLayout(LayoutKind.Sequential)]
        public unsafe struct TestSerializationPayload
        {
            public byte* buffer;
            public uint len;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public unsafe struct TestAoiPayload
        {
            public Vector3* positionsPtr;
            public uint positionsLen;
            private uint _pad0;
            public uint* outVisiblePtr;
            public uint outVisibleLen;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TestPushSnapshotPayload
        {
            public uint entityId;
            public uint tick;
            public Vector3 position;
        }

        [StructLayout(LayoutKind.Sequential)]
        public unsafe struct TestQuerySnapshotPayload
        {
            public uint entityId;
            public float exactTick;
            public Vector3* outPos;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TestPredictionReconcilePayload
        {
            public uint entityId;
            public uint serverSnapshotTick;
            public uint currentClientTick;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RegisterEntityPredictionPayload
        {
            public uint entityId;
            public PredictionMode mode;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct FfiEntityStateHistoryInfo
        {
            public uint EntityId;
            public uint DomainId;
            public Vector3 Position;
            public int Capacity;
            public unsafe void* StateBufferPtr;
            public int Stride;
            /// <summary>
            /// The prefab's index in the GUID-sorted manifest (see
            /// <see cref="NetShiftPrefabManifest"/>), which native code copies into the keyframe
            /// record as a varint without interpreting it. 0 means "no prefab".
            ///
            /// Declared uint rather than the ushort the wire needs because it exactly fills the slot
            /// the explicit ushort padding used to occupy alongside <see cref="Stride"/> - so the
            /// struct is still 72 bytes and every field after it keeps its offset.
            /// </summary>
            public uint PrefabId;
            public Unity.Burst.FunctionPointer<SerializeKeyframeRawDelegate> SerializeKeyframeRaw;
            public Unity.Burst.FunctionPointer<SerializeDeltaRawDelegate> SerializeDeltaRaw;
            public ulong OwnerId;
            public ulong ControllerId;
            /// <summary>
            /// Newest tick at which this entity's captured state actually DIFFERED from the capture
            /// before it. 0 = unknown, which native code reads as "always send".
            ///
            /// <para>This is the dormancy signal. It is computed ONCE PER ENTITY PER TICK in
            /// <c>NetShiftPredictedBehaviour.GetOrCaptureServerState</c> using the generated
            /// <c>HasChanged_*</c>, never once per (peer, entity) pair — at 5,000 entities and 100
            /// peers the packer would otherwise ask the question ~102,000 times a tick to get 5,000
            /// distinct answers. And it could not ask it at all: the obvious core-side memcmp of
            /// current against baseline can never compare equal, because <c>IStateData.Tick</c>
            /// differs on every capture and native code does not know its offset.</para>
            ///
            /// <para>The packer skips a pair entirely — no codec call, no record, no bytes — when
            /// this is at or before the tick that peer's baseline names, because then the state the
            /// peer already holds IS the current state.</para>
            /// </summary>
            public uint LastChangeTick;
            /// <summary>Explicit tail padding, so the 80-byte size is identical under both toolchains.</summary>
            private uint _pad0;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct FfiPeerInfo
        {
            public uint ConnectionId;
            /// <summary>
            /// Newest snapshot tick this peer has told us it applied. No longer a baseline in its
            /// own right: the native packer resolves a PER-ENTITY baseline from it, because an
            /// entity that was not in that snapshot has no state at that tick for a delta to be
            /// encoded against.
            /// </summary>
            public uint BaseTick;
            public float CloseRange;
            public float FarRange;
            public int ObserverCount;
            public int ObservedDomainCount;
            public unsafe uint* ObserverEntitiesPtr;
            public unsafe uint* ObservedDomainsPtr;
            public int VisibleOutCapacity;
            public uint LastExecutedInputTick;
            public unsafe uint* VisibleOutPtr;
            public unsafe int* VisibleOutCount;
            /// <summary>Entity ids this peer must be told to despawn. Memory is owned by the caller for the duration of the dispatch.</summary>
            public unsafe uint* DespawnIdsPtr;
            public int DespawnCount;
            /// <summary>Capacity, in uints, of <see cref="VisibilityChangesPtr"/>. Occupies what used to be explicit tail padding.</summary>
            public int VisibilityChangesCapacity;
            /// <summary>
            /// Written by BroadcastSnapshotsFiltered: which entities entered and left this peer's
            /// view this tick, packed as a bare id for an enter and <c>id | AoiVisibility.LodBit</c>
            /// for an exit. Replaces the managed merge-walk against
            /// <c>PeerConnection.PreviousVisibleEntities</c> - the per-(peer, entity) table the
            /// native side needs for per-entity baselines already produces both halves.
            /// </summary>
            public unsafe uint* VisibilityChangesPtr;
            public unsafe int* VisibilityChangesCount;
            /// <summary>
            /// How many bytes of snapshot payload this peer may receive on this tick, snapshot
            /// header included. 0 = uncapped, which is the default and reproduces the pre-2.2
            /// behaviour exactly. The transport's own ~11-byte message header sits outside it.
            ///
            /// <para><b>This is what replaced a hard <c>break</c>.</b> The packer used to walk the
            /// visible set in ascending entity id order and stop dead when its 64 KB staging buffer
            /// filled, so on a saturated connection every entity above some id threshold stopped
            /// updating — permanently, because the same ids won the race every tick, and silently,
            /// because nothing measured it. With a budget the loop packs in priority order and
            /// DEFERS the remainder with their send history intact, so a deferred entity's priority
            /// grows on every tick it is skipped until it overtakes.</para>
            /// </summary>
            public int SnapshotByteBudget;
            /// <summary>
            /// Explicit padding ahead of the pointer below, so the 112-byte size is identical under
            /// both toolchains rather than depending on either one's alignment choices.
            /// </summary>
            private int _pad0;
            /// <summary>
            /// Written by <c>ComputeAoi</c>: how many entities this peer's AOI found and then threw
            /// away because the result did not fit — AOI backpressure. A peer under its caps gets a
            /// written 0; a non-zero value means this peer is being shown a strict subset of what it
            /// should see, and the entities missing are the FURTHEST ones.
            ///
            /// <para>Covers both the <see cref="BroadcastSnapshotsPayload.MaxVisibleEntitiesPerPeer"/>
            /// cap and a <see cref="VisibleOutCapacity"/> too small to take the survivors. It does
            /// NOT count far-range LOD throttling, which is not starvation — a throttled entity is
            /// still visible and still tracked, it just skips serialization this tick.</para>
            ///
            /// <para>Not the packing stage's <c>peerTicksBudgetBound</c>, and not a deferral at all:
            /// the visibility diff is built from the TRUNCATED visible set, so a discarded entity is
            /// emitted to the client as an exit and its replica despawns. The symptom is
            /// spawn/despawn churn rather than lateness.</para>
            ///
            /// <para>Feeds the <c>[AOI Backpressure]</c> warning in
            /// <see cref="ServerSnapshotBroadcaster"/>. The native side computed this number from the
            /// start but had no way to return it, so that warning summed a buffer nothing ever wrote
            /// and could not fire; this pointer is what ended that. The broadcaster seeds the slot
            /// behind it with -1 each tick so "never written" stays distinguishable from "wrote 0".</para>
            /// </summary>
            public unsafe int* DiscardedOutPtr;
        }

        // --- Timing core (NetShiftCore/src/timing) -----------------------------------------
        //
        // The client clock controller, the RTT estimator and the server's input playout cursor all
        // live in Rust. What stays here is the engine glue that cannot: the FixedUpdate tick pump,
        // the ring that holds the input payloads themselves, and everything that APPLIES a result.

        /// <summary>
        /// One tick of client clock-controller output, written by <c>netshift_clock_update</c>.
        /// Field-for-field mirror of <c>timing::clock::ClockUpdate</c>, 24 bytes, padding explicit
        /// on both sides.
        ///
        /// <see cref="OffsetTicks"/>, <see cref="DesiredLeadTicks"/> and <see cref="ErrorTicks"/>
        /// are the controller's internals and exist purely to be logged. That is the agreed
        /// mitigation for the debuggability this migration costs an integrator who cannot read the
        /// core's source: a studio must still be able to see WHY its client drifts.
        /// </summary>
        /// <summary>
        /// One sub-message located inside a received datagram, written by
        /// <c>netshift_wire_parse_datagram</c>. Mirror of <c>wire::SubMessage</c>: three uints, no
        /// padding on either side.
        /// </summary>
        /// <remarks>
        /// <see cref="PayloadOffset"/> is relative to the start of the datagram that was handed to
        /// the parser, so a router slices its own received buffer and copies nothing.
        /// </remarks>
        [StructLayout(LayoutKind.Sequential)]
        public struct WireSubMessage
        {
            public uint MsgType;
            public uint PayloadOffset;
            public uint PayloadLen;
        }

        /// <summary>
        /// One entity's replicated-state bytes for <c>netshift_hash_world_state</c>. Field order
        /// and layout must match <c>ffi::bus::FfiEntityStateBytes</c> exactly. Declared outside
        /// the Editor/player conditional (like <see cref="WireSubMessage"/>) because both binding
        /// paths reference it.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public unsafe struct FfiEntityStateBytes
        {
            public uint EntityId;
            public uint DataLen;
            public byte* DataPtr;
        }

        /// <summary><c>netshift_wire_append</c>: does not fit under the MTU. Flush, then retry with currentLen 0.</summary>
        public const int WireNeedsFlush = -1;
        /// <summary><c>netshift_wire_append</c>: will not fit in an empty datagram either. Drop it.</summary>
        public const int WireTooLarge = -2;
        /// <summary><c>netshift_wire_append</c>: a null pointer, an over-long payload, or a buffer smaller than the MTU.</summary>
        public const int WireBadArgs = -3;

        [StructLayout(LayoutKind.Sequential)]
        public struct ClockUpdate
        {
            /// <summary>Multiplier the client's tick pump should apply to its accumulator. 1 is neutral.</summary>
            public float TickRateScale;
            /// <summary>Filtered offset in ticks: how far ahead of the client the server's clock is believed to be. Negative once the client is correctly leading.</summary>
            public float OffsetTicks;
            /// <summary>The lead the controller is currently aiming for, in ticks.</summary>
            public float DesiredLeadTicks;
            /// <summary>Signed error in ticks; negative means the client is behind its target and must speed up.</summary>
            public float ErrorTicks;
            /// <summary>Tick to jump the clock to. Only meaningful when <see cref="HardSnap"/> is 1.</summary>
            public uint HardSnapTarget;
            /// <summary>1 when the caller must set its clock to <see cref="HardSnapTarget"/> and zero its pump accumulator.</summary>
            public byte HardSnap;
            private byte _reserved0;
            private byte _reserved1;
            private byte _reserved2;
        }

        /// <summary>
        /// What the server should do with one peer's input this tick, written by
        /// <c>netshift_input_cursor_advance</c>. Mirror of <c>timing::input_cursor::InputCursorResult</c>,
        /// 20 bytes, no padding on either side.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct InputCursorResult
        {
            /// <summary>A <see cref="CursorAction"/> discriminant.</summary>
            public int Action;
            /// <summary>The input tick this result is about. Only meaningful for <see cref="CursorAction.Execute"/>.</summary>
            public uint CursorTick;
            /// <summary>Input ticks received but not yet executed, after any cursor movement this tick.</summary>
            public uint BufferedTicks;
            /// <summary>Consecutive ticks this peer's buffer has come up empty, after this tick.</summary>
            public int ConsecutiveMisses;
            /// <summary><c>CURSOR_FLAG_*</c> bitfield. Diagnostic only; no correctness depends on it.</summary>
            public uint Flags;
        }

        /// <summary>
        /// Discriminants of <see cref="InputCursorResult.Action"/>. Values are fixed by the Rust
        /// <c>CursorAction</c> enum's <c>#[repr(i32)]</c> and must not be renumbered here alone.
        /// </summary>
        public enum CursorAction : int
        {
            /// <summary>Nothing has ever been received from this peer. Execute nothing.</summary>
            Idle = 0,
            /// <summary>Waiting to place the cursor. Execute nothing.</summary>
            Buffering = 1,
            /// <summary>Execute the input stored at <see cref="InputCursorResult.CursorTick"/>.</summary>
            Execute = 2,
            /// <summary>No input at the cursor; replay this peer's last known input, flagged extrapolated.</summary>
            Extrapolate = 3,
            /// <summary>Starved past the extrapolation cap. Execute nothing so the character comes to rest.</summary>
            Hold = 4,
            /// <summary>Starved past the miss cap; buffering re-armed. Execute nothing.</summary>
            Rearm = 5,
        }

        /// <summary>The cursor was placed by a bootstrap this tick.</summary>
        public const uint CURSOR_FLAG_BOOTSTRAPPED = 1u << 0;
        /// <summary>The bootstrap's derived cursor was outside the ring's window around server time and was clamped onto the server's own timeline.</summary>
        public const uint CURSOR_FLAG_CLAMPED = 1u << 1;
        /// <summary>The cursor skipped forward over a stretch of the ring a burst had already overwritten.</summary>
        public const uint CURSOR_FLAG_SKIPPED = 1u << 2;

        /// <summary>
        /// One resolution of the RTT-bounded rewind clamp, written by
        /// <c>netshift_resolve_rewind_tick</c>. Field-for-field mirror of
        /// <c>timing::rewind::RewindResolution</c>, 16 bytes, no padding on either side.
        ///
        /// <see cref="RenderTick"/> is the only field needed to perform the rewind.
        /// <see cref="RewindTicks"/>, <see cref="FloorTick"/> and <see cref="Flags"/> are returned
        /// so the behaviour of a bound that is no longer open source stays observable. They turn
        /// "the anti-lag-switch floor fired on this peer, at this depth, against this floor" into
        /// something an integrator can read and count, rather than something inferable only by
        /// comparing two floats and guessing which term produced the answer.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct RewindResolution
        {
            /// <summary>The tick to rewind hitboxes to: the peer's request, clamped between <see cref="FloorTick"/> and the executing tick. Carries the request's sub-tick fraction when the clamp did not bind.</summary>
            public float RenderTick;
            /// <summary>How deep this rewind actually is, in ticks: executing tick minus <see cref="RenderTick"/>. Never negative.</summary>
            public float RewindTicks;
            /// <summary>The oldest tick this peer was permitted to reach, before the request was clamped to it.</summary>
            public float FloorTick;
            /// <summary><c>REWIND_FLAG_*</c> bitfield. Diagnostic; nothing about the rewind depends on it.</summary>
            public uint Flags;

            /// <summary>
            /// Whether the anti-lag-switch floor moved the request. False for an honest peer at any
            /// latency - so a non-zero rate of this on a live server is the signal, not noise.
            /// </summary>
            public bool FloorBound => (Flags & REWIND_FLAG_FLOOR_BOUND) != 0;

            /// <summary>Whether the clamp moved the request at all, in either direction, for any reason.</summary>
            public bool Clamped => Flags != 0;
        }

        /// <summary>The floor moved the request forward: the peer claimed a render tick older than its own measured latency can explain. This is the anti-lag-switch bound binding.</summary>
        public const uint REWIND_FLAG_FLOOR_BOUND = 1u << 0;
        /// <summary>The request was pulled back to the executing tick: the peer claimed to have drawn an instant the server has not simulated yet.</summary>
        public const uint REWIND_FLAG_FUTURE_BOUND = 1u << 1;
        /// <summary>The request was NaN or infinite and was replaced with the executing tick, i.e. no rewind. Normal before a peer's first input has been executed, where <c>PeerConnection.LastKnownRenderTick</c> is still NaN.</summary>
        public const uint REWIND_FLAG_NOT_FINITE = 1u << 2;
        /// <summary>The floor was formed by the history-depth term rather than the RTT term - the peer is limited by how much history exists, not by what its latency permits.</summary>
        public const uint REWIND_FLAG_HISTORY_LIMITED = 1u << 3;

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct BroadcastSnapshotsPayload
        {
            public uint CurrentTick;
            /// <summary>
            /// Ticks between sends for each rung of the distance ladder. <c>FarRangeLodRate</c> used
            /// to sit here as a single uint, which could only ever express "close range, and
            /// everything else" — a boolean wearing a number. Index 0 is the close-range rung.
            ///
            /// <para>Three parallel scalars rather than a <c>fixed</c> buffer, so this mirror cannot
            /// disagree with the Rust <c>[u32; 3]</c> about element size or padding. Rust asserts
            /// <c>MAX_RATE_TIERS == 3</c> against exactly this shape.</para>
            /// </summary>
            public uint TierInterval0;
            public uint TierInterval1;
            public uint TierInterval2;
            /// <summary>
            /// Outer radius of each rung, as a fraction of the span between the peer's close and far
            /// ranges. Index 0 is ignored (rung 0 ends at <c>CloseRange</c>) and the last live index
            /// is forced to 1.0 by native code, because the last rung always ends at
            /// <c>FarRange</c>.
            /// </summary>
            public float TierSplit0;
            public float TierSplit1;
            public float TierSplit2;
            /// <summary>How many rungs are live, 1..3.</summary>
            public uint TierCount;
            /// <summary>
            /// Fraction of <c>FarRange</c> by which the AOI ENTRY radius sits inside the exit
            /// radius. 0 disables hysteresis and reproduces the pre-2.2 visible set exactly.
            /// </summary>
            public float AoiHysteresis;
            public int MaxVisibleEntitiesPerPeer;
            public byte UseOctree;
            // `IsKeyframe` used to sit here and was set on every tick divisible by ticksPerSnapshot,
            // which made the packer send EVERY peer a full keyframe for EVERY entity on that tick.
            // Per-entity baselines replace it: a record is a keyframe when that entity has no
            // baseline this peer can decode against, which staggers itself.
            private byte _pad1a;
            private ushort _pad1b;
            // No pad between PeerCount and PeersPtr: the ladder above moved PeerCount to offset 44,
            // so it already ends on the 8-byte boundary the pointer needs. One here would push the
            // pointer to 52 and make the compiler insert four bytes anyway — which is the shape
            // that makes a padding field a lie rather than a guarantee.
            public int PeerCount;
            public unsafe FfiPeerInfo* PeersPtr;
            public int EntityCount;
            private int _pad3;
            public unsafe FfiEntityStateHistoryInfo* EntitiesPtr;
            public int MaxFragmentChunkSize;
            public UnityEngine.Vector3 WorldBoundsMin;
            public UnityEngine.Vector3 WorldBoundsMax;
            /// <summary>Explicit tail padding, so the 104-byte size is identical under both toolchains.</summary>
            private uint _pad4;
        }
    }
}
