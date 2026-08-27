// [NetShift LLAPI]
using BATTLEOVERRIDE;
using System.Collections.Generic;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    /// <summary>
    /// Resolves network prefab ids to prefabs, and pools their instances.
    ///
    /// A prefab's id is its index in the GUID-sorted manifest, stamped onto its NetShiftEntity by
    /// the editor scanner (see <see cref="NetShiftPrefabManifest"/>). The database array is written
    /// in that same order, so slot i does hold id i+1 - but everything here still resolves through
    /// <see cref="_idToIndex"/> rather than indexing the array with the id. The stamped id is what
    /// goes on the wire, so it is the authority; a database whose array order has drifted from the
    /// stamped ids (a stale .asset, a hand edit) then reports a duplicate id instead of quietly
    /// handing back the wrong prefab, which is the failure this whole scheme exists to prevent.
    /// </summary>
    public sealed class NetShiftPrefabRegistry : INetShiftPrefabRegistry
    {
        /// <summary>
        /// Where the prewarm, decay and growth routines run. Defaults to the LLAPI-owned shared
        /// host so the registry works with no facade present; HLAPI's runner passes itself.
        /// </summary>
        private readonly INetShiftCoroutineHost _coroutineHost;

        public NetShiftPrefabRegistry() : this(null) { }

        public NetShiftPrefabRegistry(INetShiftCoroutineHost coroutineHost)
        {
            _coroutineHost = coroutineHost;
        }

        private INetShiftCoroutineHost CoroutineHost => _coroutineHost ?? NetShiftCoroutineHost.Shared;

        // --- Static Lookup Functionality ---
        private static Dictionary<GameObject, uint> _prefabToIdMap;
        private static Dictionary<string, uint> _nameToIdMap;
        private static uint _manifestHash;
        private static bool _isStaticInitialized = false;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        public static void InitializeStaticMappings()
        {
            if (_isStaticInitialized) return;

            _prefabToIdMap = new Dictionary<GameObject, uint>();
            _nameToIdMap = new Dictionary<string, uint>();
            _manifestHash = 0u;

            var db = Resources.Load<NetShiftPrefabDatabase>("NetShiftPrefabDatabase");
            if (db == null || db.Prefabs == null)
            {
                LogShift.LogWarning("[NetShift] NetShiftPrefabDatabase not found in Resources. Prefab Registry mappings will be empty.");
                _isStaticInitialized = true;
                return;
            }

            for (int i = 0; i < db.Prefabs.Length; i++)
            {
                var prefab = db.Prefabs[i];
                if (prefab == null) continue;

                var entity = prefab.GetComponent<NetShiftEntity>();
                if (entity == null) continue;   // BuildManifest reports this

                uint id = entity.PrefabId;
                _prefabToIdMap[prefab] = id;

                if (!_nameToIdMap.ContainsKey(prefab.name))
                {
                    _nameToIdMap[prefab.name] = id;
                }
            }

            _manifestHash = NetShiftPrefabManifest.ComputeManifestHash(BuildManifest(db));

            _isStaticInitialized = true;
            LogShift.Log($"[NetShift] Prefab Registry mappings initialized with {db.Prefabs.Length} prefabs. Manifest hash 0x{_manifestHash:X8}.");
        }

        /// <summary>
        /// The manifest this build will be judged on at connect: for each prefab in the database,
        /// the id it is STAMPED with paired with the asset GUID the database records in the same
        /// slot.
        ///
        /// The stamped id and not the slot position, because the stamped id is what actually goes
        /// on the wire - hashing the position would describe a mapping this build does not use, and
        /// a stale database would then pass a gate it should fail.
        ///
        /// Public and taking the database explicitly so this is exercisable without a fixture asset
        /// in Resources. It is the only thing making an index mean the same prefab on two peers,
        /// which makes it the worst possible place for an untested line.
        /// </summary>
        public static List<PrefabManifestEntry> BuildManifest(NetShiftPrefabDatabase database)
        {
            var manifest = new List<PrefabManifestEntry>();
            if (database == null || database.Prefabs == null) return manifest;

            // A database that predates the GUID array cannot produce an honest hash: every id would
            // be paired with an empty string, and any two builds with the same prefab COUNT would
            // then agree with each other.
            bool guidsUsable = database.PrefabGuids != null
                && database.PrefabGuids.Length == database.Prefabs.Length;
            if (!guidsUsable)
            {
                LogShift.LogError($"[NetShift] The NetShiftPrefabDatabase has {database.PrefabGuids?.Length ?? 0} asset GUIDs for {database.Prefabs.Length} prefabs. The connect-time manifest hash identifies prefabs BY GUID, so until you re-run NetShift/Scan and Build Prefab Database it cannot tell this build apart from any other with the same number of prefabs.");
            }

            var seenIds = new HashSet<uint>();
            for (int i = 0; i < database.Prefabs.Length; i++)
            {
                var prefab = database.Prefabs[i];
                if (prefab == null) continue;

                var entity = prefab.GetComponent<NetShiftEntity>();
                if (entity == null)
                {
                    LogShift.LogError($"[NetShift] Prefab '{prefab.name}' is in the NetShiftPrefabDatabase but has no NetShiftEntity component. Re-run NetShift/Scan and Build Prefab Database.");
                    continue;
                }

                uint id = entity.PrefabId;

                // Two prefabs sharing an id means the database or the prefabs are stale: the scan
                // numbers them sequentially, so it cannot emit one. Report it loudly rather than
                // silently letting the second prefab shadow the first, which is exactly the
                // wrong-prefab-spawn symptom this scheme exists to eliminate.
                if (!seenIds.Add(id))
                {
                    LogShift.LogError($"[NetShift] Duplicate PrefabId {id} on '{prefab.name}' in the NetShiftPrefabDatabase. Re-run NetShift/Scan and Build Prefab Database - it numbers prefabs sequentially, so a duplicate means these assets were not rescanned after the prefab set changed.");
                }

                manifest.Add(new PrefabManifestEntry(id, guidsUsable ? database.PrefabGuids[i] : string.Empty));
            }

            return manifest;
        }

        /// <summary>
        /// The manifest hash for the prefab database in this build. Static because both peers in a
        /// host process, and any peer that never called <see cref="Initialize"/>, must report the
        /// same number - it describes the BUILD, not a particular registry instance.
        /// </summary>
        public static uint GetManifestHash()
        {
            if (!_isStaticInitialized) InitializeStaticMappings();
            return _manifestHash;
        }

        public static bool TryGetPrefabId(GameObject prefab, out uint id)
        {
            if (!_isStaticInitialized) InitializeStaticMappings();

            if (prefab != null && _prefabToIdMap != null && _prefabToIdMap.TryGetValue(prefab, out id))
            {
                return true;
            }
            id = 0u;
            return false;
        }

        public static bool TryGetPrefabId(string prefabName, out uint id)
        {
            if (!_isStaticInitialized) InitializeStaticMappings();

            if (!string.IsNullOrEmpty(prefabName) && _nameToIdMap != null && _nameToIdMap.TryGetValue(prefabName, out id))
            {
                return true;
            }
            id = 0u;
            return false;
        }

        // --- Instance Pooling Functionality ---
        private NetShiftPrefabDatabase _database;
        private Dictionary<uint, int> _idToIndex;
        private Queue<INetShiftEntity>[] _pools;
        private List<NetShiftEntity>[] _activeInstances;
        private bool[] _isGrowing;
        private int[] _prewarmCounts;
        private int[] _maxCapacities;
        private bool[] _evictWhenFull;
        private bool[] _quarantined;
        private int[] _quarantineFailCounts;

        /// <inheritdoc />
        public uint ManifestHash => GetManifestHash();

        public void Initialize()
        {
            var database = Resources.Load<NetShiftPrefabDatabase>("NetShiftPrefabDatabase");
            if (database == null || database.Prefabs == null)
            {
                LogShift.LogWarning("[NetShift] NetShiftPrefabDatabase not found in Resources. Run the Prefab Scanner in the Editor.");
                return;
            }
            Initialize(database);
        }

        /// <summary>
        /// Builds the pools and the id-to-slot map from an explicitly supplied database instead of
        /// the one in Resources.
        ///
        /// The seam exists so the id-to-slot mapping is testable. It is the part of this class that
        /// hashed ids depend on - every id arriving off the wire is resolved through it - and
        /// without an injectable database the only way to exercise it would be to ship a fixture
        /// prefab in Resources.
        /// </summary>
        public void Initialize(NetShiftPrefabDatabase database)
        {
            _database = database;
            if (_database == null || _database.Prefabs == null) return;

            int count = _database.Prefabs.Length;
            _idToIndex = new Dictionary<uint, int>(count);
            _pools = new Queue<INetShiftEntity>[count];
            _activeInstances = new List<NetShiftEntity>[count];
            _isGrowing = new bool[count];
            _prewarmCounts = new int[count];
            _maxCapacities = new int[count];
            _evictWhenFull = new bool[count];
            _quarantined = new bool[count];
            _quarantineFailCounts = new int[count];

            for (int i = 0; i < count; i++)
            {
                _pools[i] = new Queue<INetShiftEntity>();
                _activeInstances[i] = new List<NetShiftEntity>();

                var prefab = _database.Prefabs[i];
                if (prefab != null)
                {
                    var entity = prefab.GetComponent<NetShiftEntity>();
                    if (entity != null)
                    {
                        if (_idToIndex.TryGetValue(entity.PrefabId, out int existing))
                        {
                            LogShift.LogError($"[NetShift] Duplicate PrefabId {entity.PrefabId} shared by '{_database.Prefabs[existing]?.name}' and '{prefab.name}'. The second will never be spawnable. Re-run NetShift/Scan and Build Prefab Database.");
                        }
                        else
                        {
                            _idToIndex[entity.PrefabId] = i;
                        }

                        _prewarmCounts[i] = Mathf.Max(1, entity.PrewarmCount);
                        _maxCapacities[i] = _prewarmCounts[i] * 10;
                        _evictWhenFull[i] = entity.EvictOldestWhenFull;
                    }
                    else
                    {
                        _prewarmCounts[i] = 1;
                        _maxCapacities[i] = 10;
                        _evictWhenFull[i] = true;
                    }
                }
            }

            var host = CoroutineHost;
            if (host != null)
            {
                host.StartRoutine(PrewarmPoolsRoutine());
                host.StartRoutine(DecayPoolsRoutine());
            }
        }

        /// <summary>
        /// Wire id to database slot. A miss means this build's prefab database does not contain the
        /// prefab the server just asked for, i.e. the two builds disagree - which the manifest hash
        /// exchanged at connect is meant to catch first. Reaching here is the fallback for when
        /// that check is disabled, so it says so rather than logging a bare index error.
        /// </summary>
        private bool TryGetIndex(uint prefabId, out int index)
        {
            index = -1;
            if (_database == null || _idToIndex == null) return false;
            return _idToIndex.TryGetValue(prefabId, out index);
        }

        private System.Collections.IEnumerator PrewarmPoolsRoutine()
        {
            int instantiatesThisFrame = 0;
            for (int i = 0; i < _database.Prefabs.Length; i++)
            {
                if (_quarantined[i]) continue;
                int count = _prewarmCounts[i];
                for (int j = 0; j < count; j++)
                {
                    RecreateAtIndex(i);
                    instantiatesThisFrame++;
                    if (instantiatesThisFrame >= 2)
                    {
                        instantiatesThisFrame = 0;
                        yield return null;
                    }
                }
            }
        }

        private System.Collections.IEnumerator DecayPoolsRoutine()
        {
            var wait = new WaitForSeconds(5f);
            while (true)
            {
                yield return wait;
                for (int i = 0; i < _database.Prefabs.Length; i++)
                {
                    if (_isGrowing[i]) continue;
                    var queue = _pools[i];
                    // If pool has more than prewarm count, and there are no active instances, slowly shrink it
                    if (queue.Count > _prewarmCounts[i] && _activeInstances[i].Count == 0)
                    {
                        var entity = queue.Dequeue();
                        if (entity != null && entity.gameObject != null)
                        {
                            Object.Destroy(entity.gameObject);
                        }
                    }
                }
            }
        }

        private System.Collections.IEnumerator GrowPoolAsync(int index, int amount)
        {
            _isGrowing[index] = true;
            int instantiatesThisFrame = 0;
            for (int i = 0; i < amount; i++)
            {
                int totalCount = _pools[index].Count + _activeInstances[index].Count;
                if (totalCount >= _maxCapacities[index] || _quarantined[index])
                {
                    break;
                }

                RecreateAtIndex(index);
                instantiatesThisFrame++;
                if (instantiatesThisFrame >= 2)
                {
                    instantiatesThisFrame = 0;
                    yield return null;
                }
            }
            _isGrowing[index] = false;
        }

        public INetShiftEntity GetPooled(uint prefabId)
        {
            if (!TryGetIndex(prefabId, out int index))
            {
                LogShift.LogError($"[NetShift] Unknown PrefabId {prefabId}. This build's prefab database has no prefab with that id - it does not match the server's. Rebuild both sides from the same content, or re-run NetShift/Scan and Build Prefab Database. Database length: {_database?.Prefabs.Length ?? 0}");
                return null;
            }

            NetShiftEntity entityToUse = null;
            var queue = _pools[index];

            // 1. Try to fetch from pool queue
            while (queue.Count > 0)
            {
                var pooled = queue.Dequeue() as NetShiftEntity;
                if (pooled != null && pooled.gameObject != null)
                {
                    entityToUse = pooled;
                    break;
                }
            }

            // 2. If pool was empty, evaluate ceiling limits and evictions
            if (entityToUse == null)
            {
                int activeCount = _activeInstances[index].Count;
                int maxCap = _maxCapacities[index];

                if (activeCount >= maxCap)
                {
                    if (_evictWhenFull[index] && activeCount > 0)
                    {
                        // Eviction defense: forcefully evict the oldest active instance
                        var oldest = _activeInstances[index][0];
                        _activeInstances[index].RemoveAt(0);

                        LogShift.LogWarning($"[NetShift] Pool Cap Exceeded ({maxCap}) for PrefabId {prefabId} ({_database.Prefabs[index].name}). Force-evicting and recycling oldest active instance (Entity ID: {oldest.NetShiftEntityId}).");

                        oldest.gameObject.SetActive(false);
                        entityToUse = oldest;
                    }
                    else
                    {
                        LogShift.LogError($"[NetShift] Pool Cap Exceeded ({maxCap}) for PrefabId {prefabId} ({_database.Prefabs[index].name}) and eviction is disabled/unavailable. Spawn request refused.");
                        return null;
                    }
                }
                else
                {
                    // Under capacity limit, spawn a new one synchronously
                    if (_quarantined[index]) return null;

                    var prefab = _database.Prefabs[index];
                    if (prefab != null)
                    {
                        LogShift.LogWarning($"[NetShift] Pool Exhaustion! PrefabId {prefabId} ({prefab.name}) instantiated synchronously on the fly. Active count: {activeCount}. Consider increasing PrewarmCount to avoid runtime spikes.");
                        try
                        {
                            var go = Object.Instantiate(prefab);
                            entityToUse = go.GetComponent<NetShiftEntity>();
                            if (entityToUse == null)
                            {
                                Object.Destroy(go);
                                HandleInstantiationFailure(index, "Missing NetShiftEntity component");
                                return null;
                            }
                        }
                        catch (System.Exception ex)
                        {
                            HandleInstantiationFailure(index, ex.Message);
                            return null;
                        }
                    }
                }
            }

            // 3. Monitor capacity for proactive dynamic growth (async backpressure check)
            if (entityToUse != null)
            {
                int available = queue.Count;
                int active = _activeInstances[index].Count + 1; // include current
                int total = available + active;
                float availabilityRatio = total > 0 ? (float)available / total : 0f;

                if (availabilityRatio < 0.2f && !_isGrowing[index] && total < _maxCapacities[index] && !_quarantined[index])
                {
                    int growAmount = Mathf.Clamp(total / 2, 2, 10);
                    CoroutineHost?.StartRoutine(GrowPoolAsync(index, growAmount));
                }

                _activeInstances[index].Add(entityToUse);
                entityToUse.gameObject.SetActive(true);
            }

            return entityToUse;
        }

        public void ReturnPooled(uint prefabId, INetShiftEntity entity)
        {
            if (entity == null || !TryGetIndex(prefabId, out int index)) return;

            var nsEntity = entity as NetShiftEntity;
            if (nsEntity != null)
            {
                _activeInstances[index].Remove(nsEntity);
            }

            entity.gameObject.SetActive(false);
            _pools[index].Enqueue(entity);
        }

        public void RecreateInPool(uint prefabId)
        {
            if (!TryGetIndex(prefabId, out int index)) return;
            RecreateAtIndex(index);
        }

        private void RecreateAtIndex(int index)
        {
            if (_database == null || index < 0 || index >= _pools.Length || _quarantined[index]) return;
            var prefab = _database.Prefabs[index];
            if (prefab == null) return;

            try
            {
                var go = Object.Instantiate(prefab);
                var entity = go.GetComponent<NetShiftEntity>();
                if (entity != null)
                {
                    go.SetActive(false);
                    _pools[index].Enqueue(entity);
                    _quarantineFailCounts[index] = 0; // reset on success
                }
                else
                {
                    Object.Destroy(go);
                    HandleInstantiationFailure(index, "Missing NetShiftEntity component");
                }
            }
            catch (System.Exception ex)
            {
                HandleInstantiationFailure(index, ex.Message);
            }
        }

        private void HandleInstantiationFailure(int index, string reason)
        {
            _quarantineFailCounts[index]++;
            if (_quarantineFailCounts[index] >= 2)
            {
                _quarantined[index] = true;
                LogShift.LogError($"[NetShift] Prefab '{_database.Prefabs[index]?.name}' (slot {index}) has been QUARANTINED! Spawning repeatedly failed: {reason}. Dynamic growth disabled.");
            }
        }

        public void Clear()
        {
            if (_pools == null) return;
            for (int i = 0; i < _pools.Length; i++)
            {
                var queue = _pools[i];
                while (queue.Count > 0)
                {
                    var entity = queue.Dequeue();
                    if (entity != null) Object.Destroy(entity.gameObject);
                }
                _activeInstances[i].Clear();
            }
        }
    }
}

