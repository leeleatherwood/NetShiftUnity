// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;

using UnityEngine.Jobs;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Entities
{


    public sealed class NetShiftEntityRegistry : System.IDisposable
    {
        private readonly Dictionary<uint, INetShiftEntity> entitiesById = new Dictionary<uint, INetShiftEntity>();
        private readonly Dictionary<string, List<INetShiftEntity>> entitiesByType = new Dictionary<string, List<INetShiftEntity>>();
        private readonly List<INetShiftEntity> _sortedEntities = new List<INetShiftEntity>();
        private uint nextNetShiftEntityId = 1;

        /// <summary>
        /// The owning peer's native context handle, or 0 for a registry with no native state behind
        /// it (which is what the id-allocation unit tests construct).
        ///
        /// Required rather than defaulted: a registry that silently pruned nothing because it was
        /// built without a handle would look identical to one that pruned correctly, and the thing
        /// being pruned is per-(peer, entity) send history that grows without bound.
        /// </summary>
        private readonly ulong _nativeContext;

        private TransformAccessArray _transforms;
        private NativeList<uint> _netShiftEntityIds;
        private NativeList<ulong> _ControllerIds;
        private bool _isDirty;

        internal TransformAccessArray Transforms
        {
            get
            {
                RebuildIfDirty();
                return _transforms;
            }
        }

        internal NativeList<uint> NetShiftEntityIds
        {
            get
            {
                RebuildIfDirty();
                return _netShiftEntityIds;
            }
        }

        /// <summary>
        /// A parallel native array of 64-bit Platform IDs representing Input Authority for each entity.
        /// </summary>
        internal NativeList<ulong> ControllerIds
        {
            get
            {
                RebuildIfDirty();
                return _ControllerIds;
            }
        }

        public int Count => entitiesById.Count;

        // Concrete type, not IEnumerable<T>: the interface form boxes Dictionary's struct enumerator on every
        // foreach, and this is iterated per tick when gathering controlled entities.
        public Dictionary<uint, INetShiftEntity>.ValueCollection All => entitiesById.Values;

        /// <summary>
        /// Returns entities pre-sorted by NetShiftEntityId (ascending).
        /// Maintained incrementally via binary-search insertion — zero per-tick sort cost.
        /// </summary>
        public IReadOnlyList<INetShiftEntity> AllSorted => _sortedEntities;

        public NetShiftEntityRegistry(ulong nativeContext)
        {
            _nativeContext = nativeContext;
            _transforms = new TransformAccessArray(0);
            _netShiftEntityIds = new NativeList<uint>(64, Allocator.Persistent);
            _ControllerIds = new NativeList<ulong>(64, Allocator.Persistent);
            _isDirty = false;
        }

        public event Action<INetShiftEntity> OnNetShiftEntityRegistered;
        public event Action<INetShiftEntity> OnNetShiftEntityUnregistered;

        public uint AllocateId()
        {
            return nextNetShiftEntityId++;
        }

        /// <summary>
        /// Moves the id allocator above every id currently registered, and returns the new floor.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>Required on promotion, and the failure without it is silent.</b> A peer taking over as
        /// authority (see <c>NetShiftServer.PromoteToAuthority</c>) inherits a world whose entity ids
        /// were issued by the previous host. Its own allocator still sits wherever its local
        /// allocations left it — for a peer that was only ever a client, at 1. The very next spawn
        /// would then reissue an id that is already in use, and two different entities would share
        /// one identity on the wire: state for one applied to the other, on every peer, with nothing
        /// logging anything.
        /// </para>
        /// <para>
        /// Derived by scanning rather than taken as a parameter deliberately. The caller knows it is
        /// promoting; it does not reliably know the highest id the old host ever issued, and a
        /// caller-supplied floor that was one too low would produce exactly the collision this
        /// exists to prevent. The registry does know, because it holds the entities.
        /// </para>
        /// <para>
        /// Entity ids are per-authority and are NOT globally unique across servers — see §3.1 of
        /// docs/NetShift_Migration_And_Transfer_Plan.md, which defers global ids deliberately. That
        /// is why this is safe for migration (one world, one id space, continuing) and is not a
        /// solution for server transfer (two worlds, two id spaces).
        /// </para>
        /// </remarks>
        public uint ReseedIdAllocatorAboveRegistered()
        {
            uint highest = 0;
            foreach (var id in entitiesById.Keys)
            {
                if (id > highest) highest = id;
            }

            // Never move backwards: a promoting peer may already have allocated ids of its own
            // above anything it received, and lowering the floor would reissue those instead.
            uint floor = highest + 1;
            if (floor > nextNetShiftEntityId) nextNetShiftEntityId = floor;
            return nextNetShiftEntityId;
        }

        public void Register(INetShiftEntity identity)
        {
            if (identity.NetShiftEntityId == 0)
                throw new ArgumentException("NetShiftEntity ID must be non-zero. Call AllocateId() first.");

            entitiesById[identity.NetShiftEntityId] = identity;

            string typeKey = identity.NetShiftEntityType;
            if (!string.IsNullOrEmpty(typeKey))
            {
                if (!entitiesByType.ContainsKey(typeKey))
                    entitiesByType[typeKey] = new List<INetShiftEntity>();
                entitiesByType[typeKey].Add(identity);
            }

            // Insert into sorted list at the correct position via binary search.
            // Since IDs are monotonically increasing, this typically appends at the end.
            int lo = 0, hi = _sortedEntities.Count;
            uint targetId = identity.NetShiftEntityId;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (_sortedEntities[mid].NetShiftEntityId < targetId)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            _sortedEntities.Insert(lo, identity);
            
            _isDirty = true;

            OnNetShiftEntityRegistered?.Invoke(identity);
        }

        public void Unregister(uint entityId)
        {
            if (entitiesById.TryGetValue(entityId, out var identity))
            {
                entitiesById.Remove(entityId);

                string typeKey = identity.NetShiftEntityType;
                if (!string.IsNullOrEmpty(typeKey) && entitiesByType.ContainsKey(typeKey))
                    entitiesByType[typeKey].Remove(identity);

                // Remove from sorted list via binary search.
                int lo = 0, hi = _sortedEntities.Count;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (_sortedEntities[mid].NetShiftEntityId < entityId)
                        lo = mid + 1;
                    else
                        hi = mid;
                }
                if (lo < _sortedEntities.Count && _sortedEntities[lo].NetShiftEntityId == entityId)
                    _sortedEntities.RemoveAt(lo);
                    
                _isDirty = true;

                OnNetShiftEntityUnregistered?.Invoke(identity);

#if UNITY_EDITOR
                if (NetShiftCoreNative.netshift_prune_entity_replication != null)
#endif
                {
                    if (_nativeContext != 0)
                    {
                        NetShiftCoreNative.netshift_prune_entity_replication(_nativeContext, entityId);
                    }
                }
            }
        }

        public INetShiftEntity Get(uint entityId)
        {
            entitiesById.TryGetValue(entityId, out var identity);
            return identity;
        }

        public bool TryGet(uint entityId, out INetShiftEntity identity)
        {
            return entitiesById.TryGetValue(entityId, out identity);
        }

        public IReadOnlyList<INetShiftEntity> GetByType(string entityType)
        {
            if (entitiesByType.TryGetValue(entityType, out var list))
                return list;
            return Array.Empty<INetShiftEntity>();
        }

        public bool Exists(uint entityId) => entitiesById.ContainsKey(entityId);

        public void Clear()
        {
            entitiesById.Clear();
            entitiesByType.Clear();
            _sortedEntities.Clear();
            _isDirty = true;
        }

        private void RebuildIfDirty()
        {
            if (_isDirty)
            {
                RebuildNativeArrays();
                _isDirty = false;
            }
        }

        private void RebuildNativeArrays()
        {
            if (_transforms.isCreated)
                _transforms.Dispose();

            var transformArray = new Transform[entitiesById.Count];
            _netShiftEntityIds.Clear();
            _ControllerIds.Clear();

            int i = 0;
            foreach (var kvp in entitiesById)
            {
                transformArray[i] = kvp.Value.transform;
                _netShiftEntityIds.Add(kvp.Value.NetShiftEntityId);
                _ControllerIds.Add(kvp.Value.ControllerId);
                i++;
            }

            _transforms = new TransformAccessArray(transformArray);
        }

        public void Dispose()
        {
            if (_transforms.isCreated) _transforms.Dispose();
            if (_netShiftEntityIds.IsCreated) _netShiftEntityIds.Dispose();
            if (_ControllerIds.IsCreated) _ControllerIds.Dispose();
        }
    }
}
