// [NetShift LLAPI]
using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using System;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.LLAPI
{
    using System.Collections.Generic;
    using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;

    /// <summary>
    /// A headless worker node that connects to the Main Server with elevated 'Shard' privileges.
    /// It acts as the absolute Owner of any entities assigned to it, simulating their behavior
    /// and feeding authoritative state back to the Main Server.
    /// </summary>
    public class NetShiftShard : NetShiftClient
    {
        // Persistent buffer to avoid per-tick GC allocations and ArrayPool data corruption risks.
        // 64KB is chosen as a generous upper bound for a single shard's state payload tick.
        private byte[] _shardStateBuffer = new byte[64 * 1024];

        // Scratch for one entity's bit-packed state, so its length is known before it is appended
        // to the outgoing stream. Reused across entities and ticks; the per-entity cap is the
        // 1MB HandleShardStatePayload already enforces on the read side, and this is far under it.
        private readonly byte[] _entityScratch = new byte[8 * 1024];

        /// <summary>
        /// Authenticates with the Main Server, flagging this connection as a privileged Shard.
        /// Uses HMAC challenge-response (see ShardAuthUtility): rather than sending an
        /// AuthMessage unprompted, this waits for the server's ShardChallengeMessage
        /// (HandleShardChallenge) since the Mac can't be computed without the server's
        /// nonce.
        /// </summary>


        protected override void RegisterInternalHandlers()
        {
            base.RegisterInternalHandlers();
            Router.Register(MessageType.HitValidationRequest, HandleHitValidationRequest);
            Router.Register(MessageType.ShardChallenge, HandleShardChallenge);
        }

        private bool _hasSentShardAuth = false;

        public override void Authenticate(uint connectionId, byte[] unused)
        {
            // No-op: authentication is driven by HandleShardChallenge once the server's
            // nonce arrives, not by anything the base NetShiftClient flow would send here.
        }

        private void HandleShardChallenge(object senderToken, uint connectionId, System.ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            if (_hasSentShardAuth) return;

            var challenge = NetShiftSerializer.Deserialize<ShardChallengeMessage>(payload);
            if (challenge.Nonce == null || challenge.Nonce.Length != ShardAuthUtility.NonceLength)
            {
                LogShift.LogWarning("[NetShiftShard] Received a malformed ShardChallenge; cannot authenticate.");
                return;
            }

            _hasSentShardAuth = true;

            var authMsg = new AuthMessage
            {
                Role = AuthRole.Shard,
                PlayerId = ClientConfig.PlayerId, // The Shard's durable ID
                Mac = ShardAuthUtility.ComputeMac(Config.ShardSecret, challenge.Nonce, ClientConfig.PlayerId),
                ClientVersion = 1,
                // A shard resolves prefab ids off exactly the same wire a client does: it inherits
                // NetShiftClient's snapshot handlers, so StateReplicator reads a uint prefabId out
                // of a server snapshot and hands it to Prefabs.GetPooled. A shard built from
                // different content therefore spawns the wrong prefab in precisely the way a stale
                // client does, and is gated the same way.
                PrefabManifestHash = Prefabs != null ? Prefabs.ManifestHash : 0u,
            };
            SendMessage(ServerConnectionId, MessageType.Auth, authMsg, SendMode.Reliable);
            LogShift.Log($"[NetShiftShard] Sent ShardAuth (challenge-response) for PlayerId: {authMsg.PlayerId}");
        }

        private void HandleHitValidationRequest(object senderToken, uint connectionId, System.ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var msg = NetShiftSerializer.Deserialize<HitValidationRequestMessage>(payload);
            if (msg == null) return;

            bool isHit = false;
            UnityEngine.Vector3 hitPt = UnityEngine.Vector3.zero;
            UnityEngine.Vector3 hitNorm = UnityEngine.Vector3.zero;
            uint hitEntityId = 0;
            byte hitboxType = 0;

            if (Rewinder != null)
            {
                if (Rewinder.Raycast(msg.RayOrigin, msg.RayDirection, msg.MaxDistance, msg.ClientAckFrame, out HitResult hit))
                {
                    isHit = true;
                    hitPt = hit.HitPoint;
                    hitNorm = hit.HitNormal;
                    hitEntityId = hit.HitEntityId;
                    hitboxType = (byte)hit.HitboxType;
                }
            }

            var resp = new HitValidationResponseMessage
            {
                RequestId = msg.RequestId,
                IsHit = isHit,
                HitPoint = hitPt,
                HitNormal = hitNorm,
                HitEntityId = hitEntityId,
                HitboxType = hitboxType
            };

            SendMessage(ServerConnectionId, MessageType.HitValidationResponse, resp, SendMode.Reliable);
        }

        protected override void OnTick(uint tick)
        {
            base.OnTick(tick);

            if (!IsAuthenticated) return;
            
            Rewinder.RecordTick(tick);

            var writer = new Unity.Collections.DataStreamWriter(1024 * 64, Unity.Collections.Allocator.Temp);

            writer.WriteInt(0); // Reserve 4 bytes for entity count

            int entityCount = 0;
            foreach (var entity in NetShiftEntities.All)
            {
                if (entity.IsShardOwner)
                {
                    entityCount++;
                    writer.WriteUInt(entity.NetShiftEntityId);
                    // Cached accessor, not GetComponent: interface GetComponent on a per-message path.
                    var prediction = entity.EntityPrediction;

                    // The receiving side (NetShiftServer.HandleShardStatePayload) has always read
                    // [entityId][payloadLen][payload] per entity, but this loop never wrote the
                    // length - it appended the state inline, so the server parsed the first four
                    // bytes of state as a length and desynchronised on the first entity. The state
                    // is bit-packed now and lands in its own scratch buffer, so the length is both
                    // available and necessary.
                    int payloadLen = 0;
                    if (prediction != null)
                    {
                        unsafe
                        {
                            fixed (byte* scratch = _entityScratch)
                            {
                                var bits = new NetShiftBitWriter(scratch, _entityScratch.Length);
                                prediction.ServerCaptureKeyframe(ref bits, tick);
                                bits.Flush();
                                payloadLen = bits.IsFailed ? 0 : bits.BytesWritten;
                            }
                        }
                    }

                    writer.WriteInt(payloadLen);
                    if (payloadLen > 0)
                    {
                        writer.WriteBytes(new System.Span<byte>(_entityScratch, 0, payloadLen));
                    }
                }
            }
            
            if (entityCount == 0) return;
            
            unsafe
            {
                var ptr = (int*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(writer.AsNativeArray());
                *ptr = entityCount;
            }
            
            var nativeData = writer.AsNativeArray();
            if (_shardStateBuffer.Length < nativeData.Length)
            {
                _shardStateBuffer = new byte[nativeData.Length * 2];
            }
            Unity.Collections.NativeArray<byte>.Copy(nativeData, 0, _shardStateBuffer, 0, nativeData.Length);

            var msg = MessagePool<ShardStatePayloadMessage>.Get();
            msg.StateData = new System.ArraySegment<byte>(_shardStateBuffer, 0, nativeData.Length);

            SendMessage(ServerConnectionId, MessageType.ShardStatePayload, msg, SendMode.Unreliable);
        }
    }
}

