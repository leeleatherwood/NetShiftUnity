// [NetShift HLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.HLAPI
{
    /// <summary>
    /// Provides an ergonomic, Unity-like interface for server-authoritative, lag-compensated physics queries.
    /// </summary>
    public static class NetShiftPhysics
    {
        /// <summary>
        /// Performs a server-authoritative, lag-compensated raycast against historical hitboxes.
        /// Implicitly resolves the correct historical tick for the current executing client.
        /// </summary>
        public static bool Raycast(Vector3 origin, Vector3 direction, out NetShiftRaycastHit hitInfo, float maxDistance = Mathf.Infinity)
        {
            float tick = NetShiftServer.Instance != null ? NetShiftServer.RenderTick : 0f;
            return Raycast(origin, direction, out hitInfo, maxDistance, tick);
        }

        /// <summary>
        /// Performs a server-authoritative, lag-compensated raycast against historical hitboxes at a specific simulation tick.
        /// </summary>
        public static bool Raycast(Vector3 origin, Vector3 direction, out NetShiftRaycastHit hitInfo, float maxDistance, float tick)
        {
            hitInfo = default;
            HitResult hitResult;
            var rewinder = NetShiftServer.Instance != null ? NetShiftServer.Instance.Rewinder : HitboxRewinder.Instance;
            if (rewinder != null && rewinder.Raycast(origin, direction, maxDistance, tick, out hitResult))
            {
                hitInfo = new NetShiftRaycastHit(hitResult);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Performs a server-authoritative, lag-compensated raycast against historical hitboxes, resolving the tick for a specific player ID.
        /// </summary>
        public static bool Raycast(Vector3 origin, Vector3 direction, out NetShiftRaycastHit hitInfo, float maxDistance, ulong playerControllerId)
        {
            hitInfo = default;
            if (NetShiftServer.Instance == null) return false;

            if (NetShiftServer.Instance.Players.TryGetPlayerByPlayerId(playerControllerId, out var player))
            {
                var peer = NetShiftServer.Instance.Connections.GetByConnectionId(player.ConnectionId);
                if (peer != null)
                {
                    uint tick = NetShiftServer.Instance.Tick.CurrentTick;

                    // Read peer.LastKnownRenderTick rather than re-reading the input ring buffer.
                    // InputBuffer.Get reports RenderTick 0 for a miss and discards that fact in its
                    // return value, and 0 is a legitimate absolute tick - so a starved tick asked for
                    // tick 0 and the clamp resolved it to the oldest tick the anti-lag-switch bound
                    // permits, granting the maximum rewind precisely when the server has no idea what
                    // the client was looking at. ProcessPeerInputs maintains this field under the
                    // guard that fixed the same bug at its own call site (only an input actually
                    // present updates it) and it is NaN until the first one executes, which
                    // ResolveRewindTick reads as "unknown" and answers with no rewind.
                    // SubTickOffset is already folded in there - do not add it a second time.
                    float playerTick = NetShiftServer.Instance.ResolveRewindTick(peer, tick, peer.LastKnownRenderTick);

                    return Raycast(origin, direction, out hitInfo, maxDistance, playerTick);
                }
            }
            return false;
        }

        /// <summary>
        /// Performs a server-authoritative, lag-compensated piercing raycast against historical hitboxes.
        /// Implicitly resolves the correct historical tick for the current executing client.
        /// </summary>
        public static NetShiftRaycastHit[] RaycastAll(Vector3 origin, Vector3 direction, float maxDistance = Mathf.Infinity)
        {
            float tick = NetShiftServer.Instance != null ? NetShiftServer.RenderTick : 0f;
            return RaycastAll(origin, direction, maxDistance, tick);
        }

        /// <summary>
        /// Performs a server-authoritative, lag-compensated piercing raycast against historical hitboxes at a specific simulation tick.
        /// </summary>
        public static NetShiftRaycastHit[] RaycastAll(Vector3 origin, Vector3 direction, float maxDistance, float tick)
        {
            var rewinder = NetShiftServer.Instance != null ? NetShiftServer.Instance.Rewinder : HitboxRewinder.Instance;
            if (rewinder == null) return System.Array.Empty<NetShiftRaycastHit>();

            var hits = rewinder.RaycastAll(origin, direction, maxDistance, tick);
            if (hits == null || hits.Length == 0) return System.Array.Empty<NetShiftRaycastHit>();

            var results = new NetShiftRaycastHit[hits.Length];
            for (int i = 0; i < hits.Length; i++)
            {
                results[i] = new NetShiftRaycastHit(hits[i]);
            }
            return results;
        }
    }

    /// <summary>
    /// Represents the result of a NetShift lag-compensated physics query.
    /// </summary>
    public struct NetShiftRaycastHit
    {
        /// <summary>
        /// True if the raycast hit a historical hitbox.
        /// </summary>
        public bool DidHit { get; }

        /// <summary>
        /// The network ID of the hit entity.
        /// </summary>
        public uint HitEntityId { get; }

        /// <summary>
        /// The specific hitbox part classification that was hit (e.g., Head, Torso, Limb).
        /// </summary>
        public HitboxType HitboxType { get; }

        /// <summary>
        /// The distance from the ray origin to the impact point.
        /// </summary>
        public float Distance { get; }

        /// <summary>
        /// The world space point where the ray intersected the hitbox.
        /// </summary>
        public Vector3 Point { get; }

        /// <summary>
        /// The normal vector of the hit hitbox surface.
        /// </summary>
        public Vector3 Normal { get; }

        /// <summary>
        /// Resolves and returns the high-level NetShiftEntity interface corresponding to the hit entity ID.
        /// </summary>
        public INetShiftEntity Entity
        {
            get
            {
                if (NetShiftRunner.Instance != null && NetShiftRunner.Instance.Server != null)
                {
                    NetShiftRunner.Instance.Server.NetShiftEntities.TryGet(HitEntityId, out var entity);
                    return entity;
                }
                return null;
            }
        }

        internal NetShiftRaycastHit(HitResult res)
        {
            DidHit = res.DidHit;
            HitEntityId = res.HitEntityId;
            HitboxType = res.HitboxType;
            Distance = res.Distance;
            Point = res.HitPoint;
            Normal = res.HitNormal;
        }
    }
}
