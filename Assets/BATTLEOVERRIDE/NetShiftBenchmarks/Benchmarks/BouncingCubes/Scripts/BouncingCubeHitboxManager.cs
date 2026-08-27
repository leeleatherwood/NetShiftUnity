using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using UnityEngine;
using System.Collections.Generic;
using NetShiftBenchmarks.Common;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.HLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace NetShiftBenchmarks.BouncingCubes
{
    public class BouncingCubeHitboxManager : MonoBehaviour, IBenchmarkManager
    {
        [Header("Benchmark Info")]
        [SerializeField] private string benchmarkTitle = "1,000 Hitboxes Piercing Raycast Benchmark";
        [SerializeField, TextArea(2, 5)] private string benchmarkDescription = "Simulating 1,000 actively moving and rotating network entities at 60 ticks per second. This stress tests the 200,000 capacity history ring-buffer and 3D DDA spatial voxel hashing via Unity Burst. Click on the screen to perform a lag-compensated piercing RaycastAll against historical states, turning all hit cubes red!";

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
        
        private Dictionary<uint, float> clientHitTimers = new Dictionary<uint, float>();

        public struct CustomRaycastMessage : INetSerializable
        {
            public float Tick;
            public Vector3 Origin;
            public Vector3 Direction;

            public void Serialize(NetDataWriter writer)
            {
                writer.Put(Tick);
                writer.Put(Origin.x); writer.Put(Origin.y); writer.Put(Origin.z);
                writer.Put(Direction.x); writer.Put(Direction.y); writer.Put(Direction.z);
            }

            public void Deserialize(NetDataReader reader)
            {
                Tick = reader.GetFloat();
                Origin = new Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
                Direction = new Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
            }
        }

        public struct CustomHitMessage : INetSerializable
        {
            public uint[] HitEntityIds;

            public void Serialize(NetDataWriter writer)
            {
                if (HitEntityIds == null || HitEntityIds.Length == 0)
                {
                    writer.Put(0);
                    return;
                }
                writer.Put(HitEntityIds.Length);
                for (int i = 0; i < HitEntityIds.Length; i++)
                    writer.Put(HitEntityIds[i]);
            }

            public void Deserialize(NetDataReader reader)
            {
                int len = reader.GetInt();
                if (len > 0)
                {
                    HitEntityIds = new uint[len];
                    for (int i = 0; i < len; i++)
                        HitEntityIds[i] = reader.GetUInt();
                }
                else
                {
                    HitEntityIds = new uint[0];
                }
            }
        }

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

        private void HandleClientStarted()
        {
            bootstrapper.Client.Router.Register((MessageType)129, OnServerHitResponse);
            IsReady = true;
        }

        private void OnServerHitResponse(object senderToken, uint connectionId, System.ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var msg = NetShiftSerializer.Deserialize<CustomHitMessage>(payload);
            Debug.Log($"[BouncingCubeHitboxManager] Client received server hit response. Count={(msg.HitEntityIds != null ? msg.HitEntityIds.Length : 0)}");
            
            if (msg.HitEntityIds == null) return;

            for (int i = 0; i < msg.HitEntityIds.Length; i++)
            {
                clientHitTimers[msg.HitEntityIds[i]] = 3.0f; // 3 seconds total
            }
        }

        private void HandleServerStarted()
        {
            bootstrapper.Server.Router.Register(MessageType.UserDefined, OnClientRaycastRequest);

            cubeTransforms = new Transform[cubeCount];
            velocities = new Vector3[cubeCount];
            angularVelocities = new Vector3[cubeCount];

            if (HitboxRewinder.Instance != null)
            {

            }

            StartCoroutine(SpawnCubesRoutine());
        }

        private void OnClientRaycastRequest(object senderToken, uint connectionId, System.ArraySegment<byte> payload, uint tick, uint ackFrame)
        {
            var msg = NetShiftSerializer.Deserialize<CustomRaycastMessage>(payload);
            Debug.Log($"[BouncingCubeHitboxManager] Server received raycast request from ConnectionId={connectionId}, ClientTick={msg.Tick}, CurrentTick={bootstrapper.Server.Tick.CurrentTick}");
            
            var hits = NetShiftPhysics.RaycastAll(msg.Origin, msg.Direction, 1000f, msg.Tick);
            Debug.Log($"[BouncingCubeHitboxManager] Server NetShiftPhysics.RaycastAll returned: {(hits != null ? hits.Length : 0)} hits.");
            if (hits != null)
            {
                uint[] hitIds = new uint[hits.Length];
                for (int i = 0; i < hits.Length; i++)
                {
                    hitIds[i] = hits[i].HitEntityId;
                    Debug.Log($"[BouncingCubeHitboxManager] Hit entity: ID={hits[i].HitEntityId}, point={hits[i].Point}, distance={hits[i].Distance}");
                }

                var responseMsg = new CustomHitMessage { HitEntityIds = hitIds };
                bootstrapper.Server.BroadcastMessage((MessageType)129, responseMsg, SendMode.Reliable);
            }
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
                    if (bootstrapper.Client != null)
                    {
                        bootstrapper.Client.NetShiftEntities.Register(identity);
                    }
                    cubeTransforms[i] = cubeObj.transform;
                    velocities[i] = UnityEngine.Random.onUnitSphere * speed;
                    angularVelocities[i] = UnityEngine.Random.onUnitSphere * rotationSpeed;
                }
                spawnedCount = limit;
                yield return null; // Yield one frame between batches
            }
            
            IsReady = true;
        }
        
        private void Update()
        {
            if (!IsReady) return;
            if (Camera.main == null)
            {
                Debug.LogWarning("[HitboxManager] Camera.main is null!");
                return;
            }
            
            // Handle clicking (Client Side) using New Input System
            if (UnityEngine.InputSystem.Mouse.current != null && UnityEngine.InputSystem.Mouse.current.leftButton.wasPressedThisFrame)
            {
                Debug.Log("[BouncingCubeHitboxManager] Click detected!");
                if (bootstrapper.Client != null && bootstrapper.Client.IsRunning)
                {
                    Ray ray = Camera.main.ScreenPointToRay(UnityEngine.InputSystem.Mouse.current.position.ReadValue());
                    Debug.Log($"[BouncingCubeHitboxManager] Raycast origin={ray.origin}, direction={ray.direction}, tick={bootstrapper.Client.Tick.CurrentTick}");
                    var msg = new CustomRaycastMessage
                    {
                        Tick = bootstrapper.Client.Tick.CurrentTick,
                        Origin = ray.origin,
                        Direction = ray.direction
                    };
                    
                    bootstrapper.Client.SendMessage(
                        bootstrapper.Client.ServerConnectionId, 
                        MessageType.UserDefined, 
                        msg, 
                        SendMode.Reliable
                    );
                }
                else
                {
                    Debug.LogWarning($"[BouncingCubeHitboxManager] Click ignored: Client is null or not running. Client={(bootstrapper.Client != null ? "Not null" : "Null")}");
                }
            }

            // Handle color lerping
            if (bootstrapper.Client != null && bootstrapper.Client.IsRunning)
            {
                float dt = Time.deltaTime;
                var keys = new List<uint>(clientHitTimers.Keys);
                foreach (var id in keys)
                {
                    if (clientHitTimers[id] > 0)
                    {
                        clientHitTimers[id] -= dt;
                        if (clientHitTimers[id] < 0) clientHitTimers[id] = 0;
                        
                        if (bootstrapper.Client.NetShiftEntities.TryGet(id, out var identity))
                        {
                            var renderer = identity.GetComponentInChildren<MeshRenderer>();
                            if (renderer != null)
                            {
                                renderer.material.color = Color.Lerp(Color.white, Color.red, clientHitTimers[id]);
                            }
                        }
                        else
                        {
                            Debug.LogWarning($"[BouncingCubeHitboxManager] Client failed to find entity ID={id} in NetShiftEntities!");
                        }
                    }
                }
            }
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
