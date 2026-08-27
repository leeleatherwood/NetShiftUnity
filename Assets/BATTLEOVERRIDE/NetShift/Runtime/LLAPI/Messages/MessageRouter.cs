// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Security.Content;
using System;
using System.Collections.Generic;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{

    public sealed class MessageRouter
    {

        public delegate void MessageHandler(object senderToken, uint senderConnectionId, ArraySegment<byte> payload, uint frame, uint ackFrame);

        private readonly Dictionary<MessageType, MessageHandler> handlers = new Dictionary<MessageType, MessageHandler>();
        private readonly Dictionary<ushort, MessageHandler> userHandlers = new Dictionary<ushort, MessageHandler>();
        private ContentFilterConfig _contentFilterConfig;

        // The sub-message table `netshift_wire_parse_datagram` fills is stack-allocated per call,
        // not held as a field. 128 entries x 12 bytes is 1.5 KB of stack and no GC allocation, and
        // it means a handler that routes another datagram from inside a handler cannot overwrite
        // the table its caller is still walking. A shared instance buffer would have been cheaper
        // by nothing and re-entrant by luck.

        // Called once from NetShiftPeer.Initialize with Config.ContentFilter. Left
        // unconfigured (null), per-type payload-size checks and unknown-type rejection
        // are both skipped, matching the pre-existing unrestricted behavior.
        public void Configure(ContentFilterConfig contentFilterConfig)
        {
            _contentFilterConfig = contentFilterConfig;
        }

        private int GetMaxPayloadSize(MessageType type)
        {
            switch (type)
            {
                case MessageType.Auth:
                    return _contentFilterConfig.MaxPayloadSizeForAuth;
                case MessageType.Input:
                    return _contentFilterConfig.MaxPayloadSizeForInput;
                // Snapshot/fragment traffic is sized by ServerConfig.MaxFragmentChunkSize,
                // not this config, and can legitimately be far larger than the small
                // MaxPayloadSizeForGeneral default meant for system messages (Welcome,
                // Ping, EntitySpawn, etc.). MessageHeader.MAX_PAYLOAD_SIZE already caps
                // every sub-message on the wire regardless, so reuse that ceiling here
                // instead of falsely dropping legitimate large snapshots.
                case MessageType.StateSnapshot:
                case MessageType.StateSnapshotDelta:
                case MessageType.StateSnapshotDeltaFragment:
                case MessageType.ShardStatePayload:
                    return MessageHeader.MAX_PAYLOAD_SIZE;
                default:
                    return _contentFilterConfig.MaxPayloadSizeForGeneral;
            }
        }

        public void Register(MessageType type, MessageHandler handler)
        {
            handlers[type] = handler;
        }

        public void RegisterUser(ushort userType, MessageHandler handler)
        {
            if (userType < (ushort)MessageType.UserDefined)
                throw new ArgumentException($"User message types must be >= {(ushort)MessageType.UserDefined}. Got: {userType}");

            userHandlers[userType] = handler;
        }

        public void Unregister(MessageType type)
        {
            handlers.Remove(type);
        }


        public void UnregisterUser(ushort userType)
        {
            userHandlers.Remove(userType);
        }

        public event Action<uint> OnFrameReceived;

        /// <summary>
        /// <c>(senderConnectionId, authorityGeneration)</c> from every datagram's envelope, raised
        /// before any of its sub-messages are dispatched.
        /// </summary>
        /// <remarks>
        /// The connection id travels with it because the generation alone does not say *who* is
        /// claiming it — and during a handoff a peer is briefly connected to two authorities at
        /// once, so "which connection said this" is the difference between learning of a promotion
        /// and being walked onto an attacker's server.
        /// </remarks>
        public event Action<uint, uint> OnAuthorityGenerationReceived;

        /// <summary>
        /// <c>(senderConnectionId, authorityGeneration) =&gt; drop the whole datagram</c>.
        /// </summary>
        /// <remarks>
        /// A delegate rather than an event, deliberately: this decides whether traffic is acted on
        /// at all, and a multicast event would let any subscriber veto — or, worse, let a
        /// subscriber that threw leave the decision half-made. There is exactly one fence and one
        /// thing entitled to operate it. Null means no fencing, which is the correct behaviour for
        /// a router with no peer attached (several tests, the playback transport).
        /// </remarks>
        public Func<uint, uint, bool> ShouldDropSupersededDatagram;

        public event Action<MessageType, Exception> OnHandlerException;
        // Fired when a sub-message's type matches neither a registered system handler nor
        // a registered user handler, and ContentFilterConfig.RejectUnknownMessageTypes is
        // true. Previously this config flag was declared but never read anywhere.
        public event Action<uint, MessageType> OnUnknownMessageType;

        /// <summary>
        /// Routes the FIRST sub-message of a datagram. <see cref="RouteAll"/> is what production
        /// polling uses; this exists for callers that know a datagram carries exactly one.
        /// </summary>
        public unsafe bool Route(object senderToken, uint senderConnectionId, ArraySegment<byte> rawData)
        {
            NetShiftCoreNative.WireSubMessage sub;
            int count = MessageHeader.Read(
                rawData, &sub, 1, out uint frame, out uint ackFrame, out uint authorityGeneration);
            if (count <= 0) return false;

            OnFrameReceived?.Invoke(frame);
            OnAuthorityGenerationReceived?.Invoke(senderConnectionId, authorityGeneration);
            return DispatchToHandler(
                senderToken, senderConnectionId, (MessageType)sub.MsgType, frame, ackFrame,
                new ArraySegment<byte>(rawData.Array, rawData.Offset + (int)sub.PayloadOffset, (int)sub.PayloadLen));
        }

        /// <summary>
        /// Routes every sub-message in a datagram, returning how many were dispatched.
        /// </summary>
        /// <remarks>
        /// <b>One FFI call per datagram, not per sub-message.</b> This used to walk the framing
        /// here — envelope, then a varint pair and a payload jump per sub-message — which was the
        /// managed half of a format implemented four times over. The walk belongs to the core now,
        /// and the shape it is exposed in was chosen for this method specifically: a datagram is
        /// parsed once into a table and dispatched from it, so the cost stays at roughly one
        /// boundary crossing per peer per tick rather than one per sub-message.
        /// <para>
        /// A short table is normal and means exactly what the old loop's <c>break</c> meant: the
        /// core stopped at the first malformed sub-message, or at the cap. Everything it did return
        /// is well-formed and safe to dispatch.
        /// </para>
        /// </remarks>
        public unsafe int RouteAll(object senderToken, uint senderConnectionId, ArraySegment<byte> rawData)
        {
            var table = stackalloc NetShiftCoreNative.WireSubMessage[MessageHeader.MAX_SUBMESSAGES_PER_DATAGRAM];
            int count = MessageHeader.Read(
                rawData, table, MessageHeader.MAX_SUBMESSAGES_PER_DATAGRAM,
                out uint frame, out uint ackFrame, out uint authorityGeneration);
            if (count < 0) return 0;

            // The fence, applied before ANYTHING else in this datagram is acted on - including
            // OnFrameReceived, which drives the client clock estimate. A superseded authority's
            // frame number belongs to a timeline nothing is on any more, and feeding it to the
            // clock would drag the estimate toward a host that has already stood down.
            //
            // See docs/NetShift_Migration_And_Transfer_Plan.md §2.2. A peer learns it has been
            // superseded from the same datagram that carries the traffic proving it, rather than
            // from a separate handshake it might never complete.
            if (ShouldDropSupersededDatagram != null
                && ShouldDropSupersededDatagram(senderConnectionId, authorityGeneration))
            {
                return 0;
            }

            OnFrameReceived?.Invoke(frame);
            OnAuthorityGenerationReceived?.Invoke(senderConnectionId, authorityGeneration);

            for (int i = 0; i < count; i++)
            {
                DispatchToHandler(
                    senderToken, senderConnectionId, (MessageType)table[i].MsgType, frame, ackFrame,
                    new ArraySegment<byte>(rawData.Array, rawData.Offset + (int)table[i].PayloadOffset, (int)table[i].PayloadLen));
            }

            return count;
        }

        private bool DispatchToHandler(object senderToken, uint senderConnectionId, MessageType type, uint frame, uint ackFrame, ArraySegment<byte> payload)
        {
            ushort rawType = (ushort)type;

            if (_contentFilterConfig != null && payload.Count > GetMaxPayloadSize(type))
            {
                // Oversized for this specific message type - drop without invoking any
                // handler, rather than let every handler defend against its own worst case.
                return false;
            }

            bool handlerFound = handlers.TryGetValue(type, out var handler);
            MessageHandler userHandler = null;
            if (!handlerFound && rawType >= (ushort)MessageType.UserDefined)
            {
                handlerFound = userHandlers.TryGetValue(rawType, out userHandler);
            }

            if (!handlerFound)
            {
                if (_contentFilterConfig != null && _contentFilterConfig.RejectUnknownMessageTypes)
                {
                    OnUnknownMessageType?.Invoke(senderConnectionId, type);
                }
                return false;
            }

            try
            {
                if (handler != null)
                {
                    handler(senderToken, senderConnectionId, payload, frame, ackFrame);
                }
                else
                {
                    userHandler(senderToken, senderConnectionId, payload, frame, ackFrame);
                }
                return true;
            }
            catch (Exception ex)
            {
                OnHandlerException?.Invoke(type, ex);
            }

            return false;
        }

        public bool HasHandler(MessageType type) => handlers.ContainsKey(type);
    }
}

