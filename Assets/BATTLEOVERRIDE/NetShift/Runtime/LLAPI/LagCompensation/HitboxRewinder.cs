// [NetShift LLAPI]
using System.Collections.Generic;
using BATTLEOVERRIDE.NetShift.LLAPI;
using System.Runtime.InteropServices;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct HistoricalHit
    {
        public uint EntityId;
        public byte PartType;
        private byte _pad0;
        private ushort _pad1;
        public float Distance;
        public Vector3 HitPoint;
        public Vector3 HitNormal;
    }

    public struct HitResult
    {
        public bool DidHit;
        public uint HitEntityId;
        public HitboxType HitboxType;
        public Vector3 HitPoint;
        public Vector3 HitNormal;
        public float Distance;
    }

    public sealed class HitboxRewinder : MonoBehaviour
    {
        public static HitboxRewinder Instance { get; private set; }

        [Tooltip("Physics layer mask for hitbox colliders.")]
        [SerializeField]
        private LayerMask hitboxLayerMask = ~0;

        private readonly List<HitboxTimeline> registeredTimelines = new List<HitboxTimeline>();
        // Mirrors registeredTimelines index-for-index. RecordTick's stale-entry cleanup
        // branch runs after a HitboxTimeline's underlying GameObject is already destroyed
        // (Unity's fake-null), at which point the timeline reference itself can no longer
        // be trusted to read EntityId back off of - this side list captures it while the
        // timeline was still valid (at Register time) so that cleanup can still prune the
        // native hitbox history for the right entity.
        private readonly List<uint> registeredEntityIds = new List<uint>();

        public int RegisteredCount => registeredTimelines.Count;

        public void CompleteJobs()
        {
            // Deprecated, jobs are completed immediately during query
        }

        public LayerMask HitboxLayerMask
        {
            get => hitboxLayerMask;
            set => hitboxLayerMask = value;
        }

        private static bool _dllLoaded = true;

        static HitboxRewinder()
        {
            // Ensure native library handles are cached first
            NetShiftCoreNative.LoadNativeLibrary();

            try
            {
                // Trigger FFI resolution check.
                //
                // This used to call netshift_clear_lag_compensator, which is a per-context export
                // now and has no handle to be given here: a static constructor runs before any
                // NetShiftPeer exists. netshift_get_abi_version is the honest probe anyway - it
                // takes no handle by design and resolving it proves exactly the thing this branch
                // wants to know, which is whether the exports bound at all.
                if (NetShiftCoreNative.IsBound)
                {
                    NetShiftCoreNative.netshift_get_abi_version();
                }
                else
                {
                    _dllLoaded = false;
                }
            } 
            catch
            {
                _dllLoaded = false;
                Debug.LogError("[HitboxRewinder] netshift_core DLL not found or FFI binds failed! Lag compensation disabled.");
            }

            unsafe 
            {
                if (sizeof(HistoricalHit) != 36)
                {
                    Debug.LogError($"[FFI] HistoricalHit struct size mismatch! Expected 36, got {sizeof(HistoricalHit)}");
                }
            }
        }

        private static bool UseCatmullRomInterpolation
        {
            get
            {
                if (NetShiftServer.Instance != null && NetShiftServer.Instance.Config != null)
                {
                    return NetShiftServer.Instance.Config.UseCatmullRomInterpolation;
                }
                if (NetShiftClient.Instance != null && NetShiftClient.Instance.Config != null)
                {
                    return NetShiftClient.Instance.Config.UseCatmullRomInterpolation;
                }
                return false;
            }
        }

        // Mirrors NetShiftServerConfig.MaxHitboxHistoryTicks' own default. Used only when
        // this component's Awake runs before NetShiftServer.Initialize has a real config
        // available (Awake ordering between separate MonoBehaviours isn't guaranteed) -
        // NetShiftServer.Initialize reconfigures with the real value once it starts, so
        // this only matters for the brief window (if any) before that happens.
        private const int DefaultMaxHitboxHistoryTicks = 128;

        /// <summary>
        /// The native context this rewinder pushes hitboxes into and queries history out of.
        ///
        /// <para>0 until <see cref="BindNativeContext"/> is called, and every native call below is a
        /// no-op on a 0 - the same behaviour an unbound native library already produced. It is
        /// PUSHED by the owning peer rather than pulled with a <c>GetComponent</c>, because Awake
        /// ordering between separate MonoBehaviours is not guaranteed: this component's Awake can
        /// run before <see cref="NetShiftPeer.Initialize"/> has created the handle, so a pull would
        /// read 0 exactly when the answer matters and never look again.</para>
        /// </summary>
        public ulong NativeContext { get; private set; }

        /// <summary>
        /// Hands this rewinder the native context it records into, and configures the lag
        /// compensator behind it. Called by <see cref="NetShiftPeer.Initialize"/>.
        ///
        /// <para>The clear-and-configure that used to sit in <see cref="Awake"/> lives here now, for
        /// the reason above: at Awake there was nothing to configure. <c>NetShiftServer.Initialize</c>
        /// re-configures with the real <c>MaxHitboxHistoryTicks</c> immediately afterwards, so the
        /// depth chosen here only stands for a peer that is not a server.</para>
        /// </summary>
        public void BindNativeContext(ulong nativeContext)
        {
            NativeContext = nativeContext;
            if (!_dllLoaded || !NetShiftCoreNative.IsBound || nativeContext == 0) return;

            NetShiftCoreNative.netshift_clear_lag_compensator(nativeContext);

            int historyTicks = (NetShiftServer.Instance != null && NetShiftServer.Instance.ServerConfig != null)
                ? NetShiftServer.Instance.ServerConfig.MaxHitboxHistoryTicks
                : DefaultMaxHitboxHistoryTicks;
            NetShiftCoreNative.netshift_configure_lag_compensator(nativeContext, historyTicks);
        }

        private void Awake()
        {
            if (Instance == null) Instance = this;
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
            if (_dllLoaded && NetShiftCoreNative.IsBound && NativeContext != 0)
                NetShiftCoreNative.netshift_clear_lag_compensator(NativeContext);
            NativeContext = 0;
        }

        public void Register(HitboxTimeline timeline)
        {
            if (!registeredTimelines.Contains(timeline))
            {
                registeredTimelines.Add(timeline);
                registeredEntityIds.Add(timeline.EntityId);
            }
        }

        public void Unregister(HitboxTimeline timeline)
        {
            int index = registeredTimelines.IndexOf(timeline);
            if (index < 0) return;

            registeredTimelines.RemoveAt(index);
            registeredEntityIds.RemoveAt(index);

            // Safe to read timeline.EntityId here - OnDestroy (the only normal caller)
            // runs while the object is still valid, before Unity's fake-null kicks in.
            PruneHitboxEntity(timeline.EntityId);
        }

        // Instance rather than static since the lag compensator moved behind a context handle: the
        // entity whose history is being dropped belongs to THIS rewinder's peer, and a static method
        // has no way to name which one.
        private void PruneHitboxEntity(uint entityId)
        {
            if (!_dllLoaded) return;
#if UNITY_EDITOR
            if (NetShiftCoreNative.netshift_remove_hitbox_entity != null)
#endif
            {
                if (NativeContext != 0) NetShiftCoreNative.netshift_remove_hitbox_entity(NativeContext, entityId);
            }
        }

        public void RecordTick(uint tick)
        {
            using var _ = BATTLEOVERRIDE.StatShift.Measure("netshift_server_hitbox_capture");
            
            for (int i = registeredTimelines.Count - 1; i >= 0; i--)
            {
                var timeline = registeredTimelines[i];
                if (timeline == null || timeline.Parts == null)
                {
                    // timeline is already Unity-fake-null here (its GameObject was
                    // destroyed without going through OnDestroy -> Unregister), so its
                    // EntityId can no longer be read back off of it - use the id captured
                    // at Register time instead.
                    uint staleEntityId = registeredEntityIds[i];
                    registeredTimelines.RemoveAt(i);
                    registeredEntityIds.RemoveAt(i);
                    PruneHitboxEntity(staleEntityId);
                    continue;
                }

                for (int p = 0; p < timeline.Parts.Length; p++)
                {
                    var part = timeline.Parts[p];
                    if (part == null || part.Collider == null) continue;
                    
                    var t = part.transform;
                    Vector3 scale = t.lossyScale;
                    Vector3 pos = t.position;
                    Quaternion rot = t.rotation;
                    int shapeType = 0;
                    float extX = 0, extY = 0, extZ = 0;

                    if (part.Collider is BoxCollider box)
                    {
                        shapeType = 0; // OBB
                        pos = t.TransformPoint(box.center);
                        extX = box.size.x * scale.x * 0.5f;
                        extY = box.size.y * scale.y * 0.5f;
                        extZ = box.size.z * scale.z * 0.5f;
                    }
                    else if (part.Collider is SphereCollider sphere)
                    {
                        shapeType = 1; // Sphere
                        pos = t.TransformPoint(sphere.center);
                        extX = sphere.radius * Mathf.Max(scale.x, Mathf.Max(scale.y, scale.z));
                    }
                    else if (part.Collider is CapsuleCollider capsule)
                    {
                        // Native expects extY as the capsule's half-segment length (the distance
                        // from center to each hemisphere center), not the full collider height.
                        // CapsuleCollider.height is the FULL height including both rounded end
                        // caps, so it must be halved and then reduced by the radius.
                        shapeType = 2; // Capsule
                        pos = t.TransformPoint(capsule.center);
                        if (capsule.direction == 0) // X-Axis
                        {
                            extX = capsule.radius * Mathf.Max(scale.y, scale.z);
                            extY = Mathf.Max(0f, capsule.height * scale.x * 0.5f - extX);
                            rot *= Quaternion.Euler(0, 0, 90);
                        }
                        else if (capsule.direction == 2) // Z-Axis
                        {
                            extX = capsule.radius * Mathf.Max(scale.x, scale.y);
                            extY = Mathf.Max(0f, capsule.height * scale.z * 0.5f - extX);
                            rot *= Quaternion.Euler(90, 0, 0);
                        }
                        else // Y-Axis (Default)
                        {
                            extX = capsule.radius * Mathf.Max(scale.x, scale.z);
                            extY = Mathf.Max(0f, capsule.height * scale.y * 0.5f - extX);
                        }
                    }

                    if (NetShiftCoreNative.IsBound && NativeContext != 0)
                    {
                        NetShiftCoreNative.netshift_push_hitbox(
                            NativeContext,
                            timeline.EntityId, tick,
                            pos.x, pos.y, pos.z,
                            rot.x, rot.y, rot.z, rot.w,
                            (byte)shapeType,
                            extX, extY, extZ,
                            (byte)part.Type
                        );
                    }
                }
            }
        }
        

        public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, float tick, out HitResult hitResult)
        {
            using var _ = BATTLEOVERRIDE.StatShift.Measure("netshift_server_hitbox_rewind_query");

            hitResult = default;

            if (!NetShiftCoreNative.IsBound || NativeContext == 0)
            {
                return false;
            }

            int res = NetShiftCoreNative.netshift_raycast_historical(
                NativeContext,
                origin.x, origin.y, origin.z,
                direction.x, direction.y, direction.z,
                maxDistance,
                tick,
                UseCatmullRomInterpolation,
                out HistoricalHit hit
            );

            if (res == 1)
            {
                hitResult = new HitResult
                {
                    DidHit = true,
                    HitEntityId = hit.EntityId,
                    HitboxType = (HitboxType)hit.PartType,
                    Distance = hit.Distance,
                    HitPoint = hit.HitPoint,
                    HitNormal = hit.HitNormal
                };
                return true;
            }

            return false;
        }



        public bool Raycast(Vector3 origin, Vector3 direction, out RaycastHit hit, float maxDistance = Mathf.Infinity)
        {
            hit = default;
            if (Raycast(origin, direction, maxDistance, NetShiftServer.RenderTick, out HitResult res))
            {
                hit.point = res.HitPoint;
                hit.normal = res.HitNormal;
                hit.distance = res.Distance;
                return true;
            }
            return false;
        }

        public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, float tick, out RaycastHit hit)
        {
            hit = default;
            if (Raycast(origin, direction, maxDistance, tick, out HitResult res))
            {
                hit.point = res.HitPoint;
                hit.normal = res.HitNormal;
                hit.distance = res.Distance;
                return true;
            }
            return false;
        }

        public bool Raycast(Vector3 origin, Vector3 direction, out HitResult hit, float maxDistance = Mathf.Infinity)
        {
            return Raycast(origin, direction, maxDistance, NetShiftServer.RenderTick, out hit);
        }

        public HitResult[] RaycastAll(Vector3 origin, Vector3 direction, float maxDistance, float tick, int maxHits = -1, bool deduplicateEntities = false)
        {
            var buffer = new HitResult[maxHits > 0 ? maxHits : 1000];
            int count = RaycastNonAlloc(origin, direction, buffer, maxDistance, tick, maxHits, deduplicateEntities);
            if (count == 0) return System.Array.Empty<HitResult>();
            
            var res = new HitResult[count];
            System.Array.Copy(buffer, res, count);
            return res;
        }

        public HitResult[] RaycastAll(Vector3 origin, Vector3 direction, float maxDistance = Mathf.Infinity, int maxHits = -1, bool deduplicateEntities = false)
        {
            return RaycastAll(origin, direction, maxDistance, NetShiftServer.RenderTick, maxHits, deduplicateEntities);
        }
        
        public int RaycastNonAlloc(Vector3 origin, Vector3 direction, HitResult[] results, float maxDistance, float tick, int maxHits = -1, bool deduplicateEntities = false)
        {
            using var _ = BATTLEOVERRIDE.StatShift.Measure("netshift_server_hitbox_rewind_query_all");

            int capacity = maxHits > 0 ? Mathf.Min(maxHits, results.Length) : results.Length;
            if (capacity <= 0) return 0;

            uint[] entityIds = System.Buffers.ArrayPool<uint>.Shared.Rent(capacity);
            byte[] partTypes = System.Buffers.ArrayPool<byte>.Shared.Rent(capacity);
            float[] distances = System.Buffers.ArrayPool<float>.Shared.Rent(capacity);

            try
            {
                if (!NetShiftCoreNative.IsBound || NativeContext == 0)
                    return 0;

                int count = NetShiftCoreNative.netshift_raycast_all_historical(
                    NativeContext,
                    origin.x, origin.y, origin.z,
                    direction.x, direction.y, direction.z,
                    maxDistance,
                    tick,
                    UseCatmullRomInterpolation,
                    capacity,
                    entityIds,
                    partTypes,
                    distances
                );

                int writeIdx = 0;

                // The native side normalises the ray direction before marching, so the distances it
                // returns are in true world units. Reconstructing the hit point from the caller's
                // raw vector would scale it by |direction| - correct only when the caller happened
                // to pass a unit vector, and silently wrong (and non-unit for HitNormal) otherwise.
                Vector3 unitDirection = direction.sqrMagnitude > 0f ? direction.normalized : direction;

                if (deduplicateEntities)
                {
                    using var seenEntities = new Unity.Collections.NativeHashSet<uint>(count, Unity.Collections.Allocator.Temp);
                    for (int i = 0; i < count; i++)
                    {
                        if (!seenEntities.Add(entityIds[i]))
                            continue;

                        results[writeIdx++] = new HitResult
                        {
                            DidHit = true,
                            HitEntityId = entityIds[i],
                            HitboxType = (HitboxType)partTypes[i],
                            Distance = distances[i],
                            HitPoint = origin + unitDirection * distances[i],
                            HitNormal = -unitDirection
                        };
                    }
                }
                else
                {
                    for (int i = 0; i < count; i++)
                    {
                        results[writeIdx++] = new HitResult
                        {
                            DidHit = true,
                            HitEntityId = entityIds[i],
                            HitboxType = (HitboxType)partTypes[i],
                            Distance = distances[i],
                            HitPoint = origin + unitDirection * distances[i],
                            HitNormal = -unitDirection
                        };
                    }
                }

                return writeIdx;
            }
            finally
            {
                System.Buffers.ArrayPool<uint>.Shared.Return(entityIds);
                System.Buffers.ArrayPool<byte>.Shared.Return(partTypes);
                System.Buffers.ArrayPool<float>.Shared.Return(distances);
            }
        }

        public int RaycastNonAlloc(Vector3 origin, Vector3 direction, HitResult[] results, float maxDistance = Mathf.Infinity, int maxHits = -1, bool deduplicateEntities = false)
        {
            return RaycastNonAlloc(origin, direction, results, maxDistance, NetShiftServer.RenderTick, maxHits, deduplicateEntities);
        }



        public int OverlapSphereNonAlloc(Vector3 position, float radius, HitResult[] results, float tick, int maxHits = -1)
        {
            using var _ = BATTLEOVERRIDE.StatShift.Measure("netshift_server_hitbox_overlap_query");

            int capacity = maxHits > 0 ? Mathf.Min(maxHits, results.Length) : results.Length;
            if (capacity <= 0) return 0;

            uint[] entityIds = System.Buffers.ArrayPool<uint>.Shared.Rent(capacity);
            byte[] partTypes = System.Buffers.ArrayPool<byte>.Shared.Rent(capacity);

            try
            {
                if (!NetShiftCoreNative.IsBound || NativeContext == 0)
                    return 0;

                int count = NetShiftCoreNative.netshift_overlap_sphere_historical(
                    NativeContext,
                    position.x, position.y, position.z,
                    radius,
                    tick,
                    UseCatmullRomInterpolation,
                    capacity,
                    entityIds,
                    partTypes
                );

                for (int i = 0; i < count; i++)
                {
                    results[i] = new HitResult
                    {
                        DidHit = true,
                        HitEntityId = entityIds[i],
                        HitboxType = (HitboxType)partTypes[i],
                        Distance = 0f,
                        HitPoint = position,
                        HitNormal = Vector3.up
                    };
                }

                return count;
            }
            finally
            {
                System.Buffers.ArrayPool<uint>.Shared.Return(entityIds);
                System.Buffers.ArrayPool<byte>.Shared.Return(partTypes);
            }
        }

        public HitResult[] OverlapSphereAll(Vector3 position, float radius, float tick)
        {
            var buffer = new HitResult[100];
            int count = OverlapSphereNonAlloc(position, radius, buffer, tick, 100);
            if (count == 0) return System.Array.Empty<HitResult>();
            
            var res = new HitResult[count];
            System.Array.Copy(buffer, res, count);
            return res;
        }

        public HitResult[] OverlapSphereAll(Vector3 position, float radius)
        {
            return OverlapSphereAll(position, radius, NetShiftServer.RenderTick);
        }



        public bool SphereCast(Vector3 origin, float radius, Vector3 direction, float maxDistance, float tick, out HitResult hitResult)
        {
            using var _ = BATTLEOVERRIDE.StatShift.Measure("netshift_server_hitbox_spherecast_query");
            hitResult = default;

            if (!NetShiftCoreNative.IsBound || NativeContext == 0)
                return false;

            int res = NetShiftCoreNative.netshift_sphere_cast_historical(
                NativeContext,
                origin.x, origin.y, origin.z,
                radius,
                direction.x, direction.y, direction.z,
                maxDistance,
                tick,
                UseCatmullRomInterpolation,
                out HistoricalHit hit
            );

            if (res == 1)
            {
                hitResult = new HitResult
                {
                    DidHit = true,
                    HitEntityId = hit.EntityId,
                    HitboxType = (HitboxType)hit.PartType,
                    Distance = hit.Distance,
                    HitPoint = hit.HitPoint,
                    HitNormal = hit.HitNormal
                };
                return true;
            }
            return false;
        }

        public bool SphereCast(Vector3 origin, float radius, Vector3 direction, out HitResult hit, float maxDistance = Mathf.Infinity)
        {
            return SphereCast(origin, radius, direction, maxDistance, NetShiftServer.RenderTick, out hit);
        }

        public bool CapsuleCast(Vector3 origin, float radius, float height, Vector3 direction, float maxDistance, float tick, out HitResult hitResult)
        {
            using var _ = BATTLEOVERRIDE.StatShift.Measure("netshift_server_hitbox_capsulecast_query");
            hitResult = default;

            if (!NetShiftCoreNative.IsBound || NativeContext == 0)
                return false;

            int res = NetShiftCoreNative.netshift_capsule_cast_historical(
                NativeContext,
                origin.x, origin.y, origin.z,
                radius, height,
                direction.x, direction.y, direction.z,
                maxDistance,
                tick,
                UseCatmullRomInterpolation,
                out HistoricalHit hit
            );

            if (res == 1)
            {
                hitResult = new HitResult
                {
                    DidHit = true,
                    HitEntityId = hit.EntityId,
                    HitboxType = (HitboxType)hit.PartType,
                    Distance = hit.Distance,
                    HitPoint = hit.HitPoint,
                    HitNormal = hit.HitNormal
                };
                return true;
            }
            return false;
        }

        public bool CapsuleCast(Vector3 origin, float radius, float height, Vector3 direction, out HitResult hit, float maxDistance = Mathf.Infinity)
        {
            return CapsuleCast(origin, radius, height, direction, maxDistance, NetShiftServer.RenderTick, out hit);
        }
    }
}

