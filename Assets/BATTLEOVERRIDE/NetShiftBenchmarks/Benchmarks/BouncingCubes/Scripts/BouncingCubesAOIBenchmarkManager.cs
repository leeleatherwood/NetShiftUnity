using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using System.Collections.Generic;
using NetShiftBenchmarks.Common;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace NetShiftBenchmarks.BouncingCubes
{
    public class BouncingCubesAOIBenchmarkManager : MonoBehaviour, IBenchmarkManager
    {
        [Header("Benchmark Info")]
        [SerializeField] private string benchmarkTitle = "Area of Interest (AOI) Benchmark";
        [SerializeField, TextArea(2, 5)] private string benchmarkDescription = "Demonstrates NetShift's spatial partitioning and Network LOD capabilities. Cubes are colored based on their distance to the Observer: White (Close Range, 60Hz), Yellow (Far Range, LOD Rate), Red (Culled).";

        public string BenchmarkTitle => benchmarkTitle;
        public string BenchmarkDescription => benchmarkDescription;
        public bool IsReady { get; private set; }

        [Header("Settings")]
        [SerializeField] private BenchmarkBootstrapper bootstrapper;
        [SerializeField] private GameObject cubePrefab;
        [SerializeField] private GameObject observerPrefab;
        [SerializeField] private Transform observerTransform;
        [SerializeField] private int cubeCount = 5000;
        [SerializeField] private int spawnBatchSize = 100;
        [SerializeField] private Vector3 bounds = new Vector3(250f, 20f, 250f);
        [SerializeField] private float speed = 4f;
        [SerializeField] private float rotationSpeed = 30f;

        [Header("AOI Settings")]
        [SerializeField] private float aoiCloseRange = 30f;
        [SerializeField] private float aoiFarRange = 100f;
        [SerializeField] private uint aoiFarRangeLodRate = 5;

        private Transform[] cubeTransforms;
        private Vector3[] velocities;
        private Vector3[] angularVelocities;
        
        private NetShiftEntity dummyObserverEntity;

        private void Awake()
        {
            if (bootstrapper == null)
            {
                bootstrapper = UnityEngine.Object.FindFirstObjectByType<BenchmarkBootstrapper>();
            }

            if (bootstrapper != null)
            {
                bootstrapper.OnServerStarted += HandleServerStarted;
                bootstrapper.OnClientStarted += HandleClientStarted;
            }
        }

        private void HandleServerStarted()
        {
            var config = bootstrapper.Server.Config as NetShiftServerConfig;
            if (config != null)
            {
                config.AoiCloseRange = aoiCloseRange;
                config.AoiFarRange = aoiFarRange;
                config.AoiFarRangeLodRate = aoiFarRangeLodRate;
            }

            bootstrapper.Server.OnClientReady += HandlePeerConnected;

            cubeTransforms = new Transform[cubeCount];
            velocities = new Vector3[cubeCount];
            angularVelocities = new Vector3[cubeCount];

            // Spawn the dummy observer entity
            if (observerPrefab != null && observerTransform != null)
            {
                GameObject obsObj = Instantiate(observerPrefab, observerTransform.position, Quaternion.identity);
                dummyObserverEntity = obsObj.GetComponent<NetShiftEntity>();
                dummyObserverEntity.ServerInitialize(bootstrapper.Server);
            }

            StartCoroutine(SpawnCubesRoutine());
        }
        
        private void HandlePeerConnected(PeerConnection peer)
        {
            // Assign the dummy observer to the connecting peer so AOI is centered around it
            if (dummyObserverEntity != null)
            {
                peer.ObserverEntityIds.Add(dummyObserverEntity.NetShiftEntityId);
            }
        }

        private void HandleClientStarted()
        {
            IsReady = true;
        }

        private System.Collections.IEnumerator SpawnCubesRoutine()
        {
            yield return new WaitForSeconds(1f);

            int spawnedCount = 0;
            while (spawnedCount < cubeCount)
            {
                int limit = Mathf.Min(spawnedCount + spawnBatchSize, cubeCount);
                for (int i = spawnedCount; i < limit; i++)
                {
                    Vector3 startPos = new Vector3(
                        UnityEngine.Random.Range(-bounds.x / 2, bounds.x / 2),
                        UnityEngine.Random.Range(-bounds.y / 2, bounds.y / 2),
                        UnityEngine.Random.Range(-bounds.z / 2, bounds.z / 2)
                    );

                    GameObject cubeObj = Instantiate(cubePrefab, startPos, UnityEngine.Random.rotation);
                    NetShiftEntity identity = cubeObj.GetComponent<NetShiftEntity>();
                    
                    identity.ServerInitialize(bootstrapper.Server);
                    cubeTransforms[i] = cubeObj.transform;
                    velocities[i] = UnityEngine.Random.onUnitSphere * speed;
                    angularVelocities[i] = UnityEngine.Random.onUnitSphere * rotationSpeed;
                }
                spawnedCount = limit;
                yield return null;
            }
            
            IsReady = true;
        }

        private void Update()
        {
            if (!IsReady) return;

            // Update Dummy Observer Position continuously if it's moved in Editor
            if (bootstrapper.Server != null && bootstrapper.Server.IsRunning && dummyObserverEntity != null && observerTransform != null)
            {
                dummyObserverEntity.transform.position = observerTransform.position;
            }

            // Client-side AOI Visualization Coloring
            if (bootstrapper.Client != null && bootstrapper.Client.IsRunning)
            {
                Vector3 currentObserverPos = observerTransform != null ? observerTransform.position : Vector3.zero;

                foreach (var identity in bootstrapper.Client.NetShiftEntities.All)
                {
                    // Don't color the observer itself if it has a mesh
                    if (dummyObserverEntity != null && identity.NetShiftEntityId == dummyObserverEntity.NetShiftEntityId) continue;

                    var renderer = identity.GetComponentInChildren<MeshRenderer>();
                    if (renderer != null)
                    {
                        float dist = Vector3.Distance(identity.transform.position, currentObserverPos);
                        Color targetColor;
                        if (dist <= aoiCloseRange) targetColor = Color.white;
                        else if (dist <= aoiFarRange) targetColor = Color.yellow;
                        else targetColor = Color.red;

                        renderer.material.color = targetColor;
                    }
                }
            }
        }

        private void FixedUpdate()
        {
            if (cubeTransforms == null || bootstrapper.Server == null || !bootstrapper.Server.IsRunning) return;

            float dt = Time.fixedDeltaTime;

            for (int i = 0; i < cubeCount; i++)
            {
                Transform t = cubeTransforms[i];
                if (t == null) continue;

                t.position += velocities[i] * dt;
                t.rotation *= Quaternion.Euler(angularVelocities[i] * dt);

                Vector3 pos = t.position;
                Vector3 vel = velocities[i];
                
                if (pos.x > bounds.x / 2 || pos.x < -bounds.x / 2) vel.x = -vel.x;
                if (pos.y > bounds.y / 2 || pos.y < -bounds.y / 2) vel.y = -vel.y;
                if (pos.z > bounds.z / 2 || pos.z < -bounds.z / 2) vel.z = -vel.z;

                velocities[i] = vel;
            }
        }

        private void OnDrawGizmosSelected()
        {
            Gizmos.color = Color.yellow;
            Gizmos.DrawWireCube(Vector3.zero, bounds);

            if (observerTransform != null)
            {
                Gizmos.color = Color.white;
                Gizmos.DrawWireSphere(observerTransform.position, aoiCloseRange);
                Gizmos.color = Color.red;
                Gizmos.DrawWireSphere(observerTransform.position, aoiFarRange);
            }
        }
    }
}
