using UnityEngine;
using NetShiftBenchmarks.Common;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace NetShiftBenchmarks.BouncingCubes
{
    public class BouncingCubeServerManager : MonoBehaviour, IBenchmarkManager
    {
        [Header("Benchmark Info")]
        [SerializeField] private string benchmarkTitle = "1,000 Networked Objects Stress Test";
        [SerializeField, TextArea(2, 5)] private string benchmarkDescription = "Simulating 1,000 actively moving and rotating network entities at 60 ticks per second. This benchmark demonstrates NetShift's ability to maintain strict server authority and seamlessly synchronize massive data payloads—operating entirely free of frame drops, GC allocation, and bandwidth bloat.";

        public string BenchmarkTitle => benchmarkTitle;
        public string BenchmarkDescription => benchmarkDescription;
        public bool IsReady { get; private set; }

        [Header("Settings")]
        [SerializeField] private BenchmarkBootstrapper bootstrapper;
        [SerializeField] private GameObject cubePrefab;
        [SerializeField] private int cubeCount = 1000;
        [SerializeField] private int spawnBatchSize = 100;
        [SerializeField] private Vector3 bounds = new Vector3(20f, 20f, 20f);
        [SerializeField] private float speed = 4f;
        [SerializeField] private float rotationSpeed = 30f;

        private Transform[] cubeTransforms;
        private Vector3[] velocities;
        private Vector3[] angularVelocities;

        private void Awake()
        {
            if (bootstrapper == null)
            {
                bootstrapper = UnityEngine.Object.FindFirstObjectByType<BenchmarkBootstrapper>();
            }

            if (bootstrapper != null)
            {
                bootstrapper.OnServerStarted += HandleServerStarted;
            }
        }

        private void HandleServerStarted()
        {
            cubeTransforms = new Transform[cubeCount];
            velocities = new Vector3[cubeCount];
            angularVelocities = new Vector3[cubeCount];

            StartCoroutine(SpawnCubesRoutine());
        }

        private System.Collections.IEnumerator SpawnCubesRoutine()
        {
            // Delay spawning by 1 second to ensure both Client and Server are fully booted and connected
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
                    
                    // Initialize as server-owned entity
                    identity.ServerInitialize(bootstrapper.Server);
                    cubeTransforms[i] = cubeObj.transform;
                    velocities[i] = UnityEngine.Random.onUnitSphere * speed;
                    angularVelocities[i] = UnityEngine.Random.onUnitSphere * rotationSpeed;
                }
                spawnedCount = limit;
                yield return null; // Yield one frame between batches
            }
            
            IsReady = true;
        }

        private void FixedUpdate()
        {
            if (cubeTransforms == null) return;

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
        }
    }
}
