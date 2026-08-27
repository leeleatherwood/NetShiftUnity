// [NetShift Demo]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShiftDemo
{
    /// <summary>
    /// Optional interface that components on player entities can implement to supply custom 
    /// look position and look direction (view cone camera parameters) to the FOV filter.
    /// </summary>
    public interface IDemoViewConeProvider
    {
        Vector3 ViewPosition { get; }
        Vector3 ViewDirection { get; }
    }

    /// <summary>
    /// A demo helper component that implements View-Cone / FOV filtering.
    /// Attach this component to your NetShiftRunner GameObject to automatically filter replicated 
    /// state snapshots so players only receive state updates for entities they can see.
    /// </summary>
    [AddComponentMenu("NetShift/Demo/Demo FOV AOI Filter")]
    public class DemoFovAoiFilter : MonoBehaviour
    {
        [Header("View Cone Settings")]
        [Tooltip("The horizontal view angle/FOV in degrees (e.g. 90 degrees). Set to 360 to disable angle checks.")]
        [Range(1f, 360f)]
        public float ViewAngle = 90f; // 90 degrees represents standard human horizontal field of view

        [Tooltip("The maximum distance limit for visual checks (in meters).")]
        public float ViewDistance = 150f; // 150 meters represents the standard visual range limit for state prediction checks

        // One-element cache to avoid looking up player entities and components multiple times in the same batch
        private ulong _cachedPlayerId;
        private bool _hasCachedObserver;
        private Vector3 _cachedObserverPos;
        private Vector3 _cachedObserverForward;
        private uint _lastUpdateTick;

        private void OnEnable()
        {
            if (NetShiftRunner.Instance != null)
            {
                NetShiftRunner.Instance.AoiFilter = ShouldObserveEntity;
            }
        }

        private void OnDisable()
        {
            if (NetShiftRunner.Instance != null && NetShiftRunner.Instance.AoiFilter == ShouldObserveEntity)
            {
                NetShiftRunner.Instance.AoiFilter = null;
            }
        }

        private bool ShouldObserveEntity(ulong observerPlayerId, INetShiftEntity entity)
        {
            // If the entity itself is controlled by the observer, they must always see/track it!
            if (entity.ControllerId == observerPlayerId)
                return true;

            // Reset the cache at the start of a new simulation tick
            if (NetShiftRunner.Instance != null && NetShiftRunner.Instance.Server != null)
            {
                uint currentTick = NetShiftRunner.Instance.Server.Tick.CurrentTick;
                if (currentTick != _lastUpdateTick)
                {
                    _lastUpdateTick = currentTick;
                    _hasCachedObserver = false;
                }
            }

            Vector3 observerPos;
            Vector3 observerForward;

            if (_hasCachedObserver && _cachedPlayerId == observerPlayerId)
            {
                observerPos = _cachedObserverPos;
                observerForward = _cachedObserverForward;
            }
            else
            {
                // Find the observer player's primary controlled entity
                INetShiftEntity observerEntity = FindObserverEntity(observerPlayerId);
                if (observerEntity == null)
                {
                    // If the player doesn't control an entity in the scene (e.g. spectating or loading),
                    // default to showing everything to avoid blank screens.
                    return true;
                }

                var observerMb = observerEntity as MonoBehaviour;
                if (observerMb == null) return true;

                observerPos = observerMb.transform.position;
                observerForward = observerMb.transform.forward;

                // If the entity supports a custom camera/view provider, retrieve parameters from it.
                if (observerMb.TryGetComponent<IDemoViewConeProvider>(out var provider))
                {
                    observerPos = provider.ViewPosition;
                    observerForward = provider.ViewDirection;
                }

                // Cache the observer details for subsequent calls inside the same tick batch
                _cachedPlayerId = observerPlayerId;
                _cachedObserverPos = observerPos;
                _cachedObserverForward = observerForward;
                _hasCachedObserver = true;
            }

            var targetMb = entity as MonoBehaviour;
            if (targetMb == null) return false;

            Vector3 targetPos = targetMb.transform.position;
            Vector3 toTarget = targetPos - observerPos;
            
            // 1. Distance check
            float sqrDist = toTarget.sqrMagnitude;
            if (sqrDist > ViewDistance * ViewDistance)
                return false;

            // 2. View angle check (FOV cone)
            if (ViewAngle < 360f) // 360 degrees represents full spherical view (no angle check needed)
            {
                toTarget.Normalize();
                float dot = Vector3.Dot(observerForward, toTarget);
                float angle = Mathf.Acos(Mathf.Clamp(dot, -1f, 1f)) * Mathf.Rad2Deg;
                
                // Compare against half-angle to see if target falls inside the horizontal cone boundary
                if (angle > ViewAngle * 0.5f) 
                    return false;
            }

            return true;
        }

        private INetShiftEntity FindObserverEntity(ulong playerId)
        {
            if (NetShiftRunner.Instance != null && NetShiftRunner.Instance.Server != null)
            {
                var server = NetShiftRunner.Instance.Server;
                if (server.Players != null && server.Players.TryGetPlayerByPlayerId(playerId, out var player))
                {
                    if (player.ControlledEntityId != 0)
                    {
                        if (server.NetShiftEntities.TryGet(player.ControlledEntityId, out var entity))
                        {
                            return entity;
                        }
                    }
                }
            }
            return null;
        }
    }
}
