// [NetShift LLAPI]
using System;
using BATTLEOVERRIDE.NetShift.LLAPI;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.SceneManagement;
using System.Runtime.InteropServices;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    public class NetShiftPredictionManager : MonoBehaviour
    {
        public static NetShiftPredictionManager Instance { get; private set; }

        private PhysicsScene _localPhysicsScene;
        private Scene _localScene;

        // Per-client: a single shared cursor would let one client's snapshots suppress another's.
        private readonly Dictionary<NetShiftClient, uint> _lastReconciledTicks = new Dictionary<NetShiftClient, uint>();
        
        /// <summary>
        /// Maximum wall-clock time, in real seconds, the resimulation replay window can
        /// cover, to prevent CPU hitching/infinity cycles during massive network delays.
        /// Deliberately real seconds, not a fixed tick count: a hardcoded tick count
        /// (the previous value, 120, was derived assuming 60Hz -> ~2s) silently scales
        /// with whatever FixedUpdate rate a given server actually runs - a 20Hz project
        /// would get 120/20 = 6s of replay in one frame, a 12Hz one 10s. That is exactly
        /// the "replay a huge chunk of history in one frame" failure this limit exists to
        /// prevent, just reached through a different tick rate instead of a network
        /// delay. See HandleTick, where this is converted to a tick count using the
        /// client's actual TickRate.
        /// </summary>
        private const float MAX_RESIMULATION_SECONDS = 2f;
        // 64: Initial list capacity to cover expected local controllers (players + local vehicles) without dynamic C# heap resizing.
        private List<INativePredictableEntity> _activeControllers = new List<INativePredictableEntity>(64);

        // Persistent Native Buffers for zero-allocation prediction tracking
        private NativeList<IntPtr> _statePtrs;
        private NativeList<IntPtr> _serverPtrs;
        private NativeList<int> _bufferSizes;
        private NativeList<int> _stateStrides;
        private NativeList<int> _mispredictedIndices;
        private NativeList<Vector3> _transformsBeforePos;
        private NativeList<Quaternion> _transformsBeforeRot;
        private NativeList<Vector3> _serverPositions;

        [Tooltip("Log a warning when a reconciliation moves an entity by at least this many metres. 0 disables. " +
                 "Leave at 0 in normal play - Debug.LogWarning allocates and captures a stack trace, so logging " +
                 "on this path costs more frame time than the corrections it measures.")]
        public float LogCorrectionsOver = 0f;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;

            // 64: Persistent native list capacity to allocate space for buffer tracking upfront, avoiding native re-allocations on the fly.
            _statePtrs = new NativeList<IntPtr>(64, Allocator.Persistent);
            _serverPtrs = new NativeList<IntPtr>(64, Allocator.Persistent);
            _bufferSizes = new NativeList<int>(64, Allocator.Persistent);
            _stateStrides = new NativeList<int>(64, Allocator.Persistent);
            _mispredictedIndices = new NativeList<int>(64, Allocator.Persistent);
            _transformsBeforePos = new NativeList<Vector3>(64, Allocator.Persistent);
            _transformsBeforeRot = new NativeList<Quaternion>(64, Allocator.Persistent);
            _serverPositions = new NativeList<Vector3>(64, Allocator.Persistent);

            // The scene is created lazily by EnsureIsolatedScene, not here: whether it is wanted at
            // all is a per-client config decision, and no client exists yet at Awake. Creating it
            // unconditionally meant every client stepped an empty PhysicsScene once per replayed
            // tick — up to 120 wasted PhysX steps per reconcile at 60 Hz — while nothing was ever
            // moved into it.
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
            if (_localScene.isLoaded)
            {
                SceneManager.UnloadSceneAsync(_localScene);
            }

            if (_statePtrs.IsCreated) _statePtrs.Dispose();
            if (_serverPtrs.IsCreated) _serverPtrs.Dispose();
            if (_bufferSizes.IsCreated) _bufferSizes.Dispose();
            if (_stateStrides.IsCreated) _stateStrides.Dispose();
            if (_mispredictedIndices.IsCreated) _mispredictedIndices.Dispose();
            if (_transformsBeforePos.IsCreated) _transformsBeforePos.Dispose();
            if (_transformsBeforeRot.IsCreated) _transformsBeforeRot.Dispose();
            if (_serverPositions.IsCreated) _serverPositions.Dispose();
        }

        private HashSet<NetShiftClient> _registeredClients = new HashSet<NetShiftClient>();

        public void RegisterClient(NetShiftClient client)
        {
            if (_registeredClients.Add(client))
            {
                if (client.ClientConfig != null && client.ClientConfig.UseIsolatedPhysicsScene)
                {
                    EnsureIsolatedScene();
                }
                client.OnTickEvent += (tick) => HandleTick(client, tick);
            }
        }

        public void UnregisterClient(NetShiftClient client)
        {
            _registeredClients.Remove(client);
            _lastReconciledTicks.Remove(client);
        }

        private bool _isolatedSceneActive;

        /// <summary>
        /// True when prediction replay runs in a dedicated, populated PhysicsScene. Off unless a
        /// registered client asked for it via NetShiftClientConfig.UseIsolatedPhysicsScene.
        /// </summary>
        public bool IsolatedSceneActive => _isolatedSceneActive;

        /// <summary>
        /// Creates the isolated replay scene on first request. Idempotent.
        /// </summary>
        public void EnsureIsolatedScene()
        {
            if (_isolatedSceneActive) return;

            CreateSceneParameters parameters = new CreateSceneParameters(LocalPhysicsMode.Physics3D);
            _localScene = SceneManager.CreateScene("NetShift_LocalPhysicsScene", parameters);
            _localPhysicsScene = _localScene.GetPhysicsScene();
            _isolatedSceneActive = true;
        }

        /// <summary>
        /// Moves an entity into the isolated replay scene, so that replay actually integrates it
        /// and predicted entities still collide with one another. No-op when the isolated scene is
        /// not in use.
        /// </summary>
        public void MoveToLocalScene(GameObject go)
        {
            if (!_isolatedSceneActive || go == null || !_localScene.isLoaded) return;

            // SceneManager.MoveGameObjectToScene rejects non-root objects, so move the root.
            var root = go.transform.root != null ? go.transform.root.gameObject : go;
            SceneManager.MoveGameObjectToScene(root, _localScene);
        }

        public PhysicsScene LocalPhysicsScene => _localPhysicsScene;
        public Scene LocalScene => _localScene;




        private unsafe void HandleTick(NetShiftClient client, uint currentTick)
        {
            if (!client.IsAuthenticated)
                return;

            // Both values come from the same applied snapshot (see NetShiftClient.CommitSnapshotAck). Reading
            // LatestServerTickReceived here instead would pair a state tick with an ack from a different
            // snapshot, widening the replay window and making the client over-predict.
            uint latestServerTick = client.LatestSnapshotServerTick;
            uint latestAckTick = client.LatestSnapshotAckTick;

            if (latestServerTick == 0 || latestAckTick == 0)
                return; // No snapshot with a resolvable ack yet

            _lastReconciledTicks.TryGetValue(client, out uint lastReconciledTick);
            if (TickManager.IsOlderOrEqual(latestServerTick, lastReconciledTick))
            {
                return; // Nothing new to reconcile
            }

            // Wait until the client has actually simulated this tick before reconciling!
            if (TickManager.IsNewerOrEqual(latestAckTick, client.Tick.CurrentTick))
            {
                return;
            }



            _activeControllers.Clear();
            foreach (var entity in NativePredictableEntityRegistry.ActiveControllers)
            {
                if (entity.Peer == client)
                {
                    _activeControllers.Add(entity);
                }
            }

            if (_activeControllers.Count == 0)
                return;

            // Gather all Unconditional entities that received a new server snapshot on this tick
            _mispredictedIndices.Clear();
            _mispredictedIndices.Capacity = _activeControllers.Count;

            for (int j = 0; j < _activeControllers.Count; j++)
            {
                var entity = _activeControllers[j];
                if (entity.HasNewServerState(latestServerTick))
                {
                    if (entity.PredictionMode == NetShiftPredictionMode.Enabled)
                    {
                        if (entity.NeedsReconciliation(latestServerTick, latestAckTick))
                        {
                            _mispredictedIndices.Add(j);
                        }
                    }
                }
            }

            if (_mispredictedIndices.Length > 0)
            {
                _transformsBeforePos.Clear();
                _transformsBeforeRot.Clear();
                _transformsBeforePos.Capacity = _mispredictedIndices.Length;
                _transformsBeforeRot.Capacity = _mispredictedIndices.Length;

                // Capture pre-resimulation transforms for Temporal AA smoothing
                for (int i = 0; i < _mispredictedIndices.Length; i++)
                {
                    var entity = _activeControllers[_mispredictedIndices[i]];
                    if (entity is MonoBehaviour mb)
                    {
                        _transformsBeforePos.Add(mb.transform.position);
                        _transformsBeforeRot.Add(mb.transform.rotation);
                    }
                    else
                    {
                        _transformsBeforePos.Add(Vector3.zero);
                        _transformsBeforeRot.Add(Quaternion.identity);
                    }
                }

                // Restore Phase
                _serverPositions.Clear();
                _serverPositions.Capacity = _mispredictedIndices.Length;
                for (int i = 0; i < _mispredictedIndices.Length; i++)
                {
                    var entity = _activeControllers[_mispredictedIndices[i]];
                    entity.RestoreStateFromBuffer(latestServerTick);
                    _serverPositions.Add(entity is MonoBehaviour mbRestore ? mbRestore.transform.position : Vector3.zero);
                }

                // Global Sync exactly ONCE after all restores
                Physics.SyncTransforms();



                // Replay Phase
                uint startTick = latestAckTick + 1;

                // TickRate reflects this client's actual FixedUpdate rate (Mathf.RoundToInt(1f
                // / Time.fixedDeltaTime)), so the replay cap stays ~2 real seconds regardless of
                // whether this project runs at 60Hz, 20Hz, or anything else.
                uint maxResimulationTicks = (uint)Mathf.Max(1, Mathf.RoundToInt(MAX_RESIMULATION_SECONDS * client.Tick.TickRate));

                if (TickManager.IsNewer(currentTick, latestAckTick + maxResimulationTicks))
                {
                    startTick = currentTick - maxResimulationTicks + 1;
                }

                for (uint t = startTick; t < currentTick; t++)
                {
                    for (int i = 0; i < _mispredictedIndices.Length; i++)
                    {
                        var entity = _activeControllers[_mispredictedIndices[i]];
                        entity.ExecuteInputFromBuffer(t, true);
                    }

                    // Must sync transforms per tick because inputs (like CharacterController.Move) modify transforms
                    Physics.SyncTransforms();

                    // Step the local physics scene, but only when one is actually in use and
                    // populated. With the isolated scene off, immediate-mode movement
                    // (CharacterController.Move) has already resolved against the default scene
                    // during ExecuteInputFromBuffer above, and stepping an empty scene here was
                    // pure cost.
                    if (_isolatedSceneActive)
                    {
                        _localPhysicsScene.Simulate(Time.fixedDeltaTime);
                    }

                    // Capture state
                    for (int i = 0; i < _mispredictedIndices.Length; i++)
                    {
                        var entity = _activeControllers[_mispredictedIndices[i]];
                        entity.CaptureStateToBuffer(t);
                    }
                }

                // Calculate visual offsets / Temporal AA
                for (int i = 0; i < _mispredictedIndices.Length; i++)
                {
                    var entity = _activeControllers[_mispredictedIndices[i]];
                    if (entity is MonoBehaviour mb)
                    {
                        Vector3 posAfter = mb.transform.position;
                        Quaternion rotAfter = mb.transform.rotation;
                        Vector3 posBefore = _transformsBeforePos[i];
                        Quaternion rotBefore = _transformsBeforeRot[i];

                        Vector3 posError = posBefore - posAfter;
                        Quaternion rotError = Quaternion.Inverse(rotAfter) * rotBefore;

                        // 0.0001f / 0.01f: Error thresholds below which adjustments are ignored to avoid visual AA updates on negligible floating-point drift.
                        if (posError.sqrMagnitude > 0.0001f || Quaternion.Angle(rotBefore, rotAfter) > 0.01f)
                        {
                            var temporalAA = mb.GetComponent<ITemporalAA>();
                            if (temporalAA != null)
                            {
                                temporalAA.ApplyPredictionErrorOffset(posError, rotError);
                            }
                        }

                        // Diagnostics: only report corrections a player could actually see. Logging every
                        // reconcile costs more frame time than the corrections it is trying to measure.
                        if (LogCorrectionsOver > 0f && posError.magnitude >= LogCorrectionsOver)
                        {
                            Vector3 serverPos = _serverPositions[i];
                            Vector3 lead = posBefore - serverPos;
                            Debug.LogWarning(
                                $"[CSP-Correction] entity={entity.EntityId} err={posError.magnitude:F3}m " +
                                $"(h={new Vector2(posError.x, posError.z).magnitude:F3} v={posError.y:+0.000;-0.000}) " +
                                $"serverTick={latestServerTick} ackTick={latestAckTick} clientTick={currentTick} " +
                                $"replayed={(int)(currentTick - startTick)}ticks lead={lead.magnitude:F2}m " +
                                $"serverPos={serverPos.ToString("F2")} predicted={posBefore.ToString("F2")} corrected={posAfter.ToString("F2")}");
                        }
                    }
                }
            }

            _lastReconciledTicks[client] = latestServerTick;
        }
    }
}
