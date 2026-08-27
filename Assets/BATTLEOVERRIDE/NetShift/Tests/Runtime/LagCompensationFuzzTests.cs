using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using Unity.Mathematics;
using System.Collections.Generic;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class LagCompensationFuzzTests
    {
        private HitboxRewinder rewinder;
        private GameObject rewinderGo;
        private NetShiftClient client;
        private NetShiftClientConfig config;
        private MemoryTransport transport;
        private List<GameObject> entityGos = new List<GameObject>();
        
        [SetUp]
        public void Setup()
        {
            rewinderGo = new GameObject();
            rewinder = rewinderGo.AddComponent<HitboxRewinder>();
            typeof(HitboxRewinder).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(rewinder, null);

            transport = rewinderGo.AddComponent<MemoryTransport>();
            config = new NetShiftClientConfig();
            client = rewinderGo.AddComponent<NetShiftClient>();
        }

        [TearDown]
        public void Teardown()
        {
            typeof(HitboxRewinder).GetMethod("OnDestroy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(rewinder, null);
            GameObject.DestroyImmediate(rewinderGo);
            foreach (var go in entityGos)
            {
                if (go != null) GameObject.DestroyImmediate(go);
            }
            entityGos.Clear();
        }

        [Test]
        public void FuzzSubTickQueries_LinearMode_NoExceptionsThrown()
        {
            RunFuzz(false);
        }

        [Test]
        public void FuzzSubTickQueries_CatmullRomMode_NoExceptionsThrown()
        {
            RunFuzz(true);
        }

        private void RunFuzz(bool useCatmullRom)
        {
            config.UseCatmullRomInterpolation = useCatmullRom;
            client.Initialize(transport, config);

            const int numEntities = 20;
            const int numTicks = 50;
            const int queriesPerTick = 10;
            
            Unity.Mathematics.Random rng = new Unity.Mathematics.Random(0xDEADBEEF);

            // Spawn entities
            for (uint i = 1; i <= numEntities; i++)
            {
                var entityGo = new GameObject($"Player_{i}");
                var timeline = entityGo.AddComponent<HitboxTimeline>();
                timeline.EntityId = i;

                var partGo = new GameObject($"Torso_{i}");
                partGo.transform.SetParent(entityGo.transform);
                partGo.transform.localPosition = Vector3.zero;
                
                var box = partGo.AddComponent<BoxCollider>();
                box.size = new Vector3(1, 1, 1);
                
                var part = partGo.AddComponent<HitboxPart>();
                part.Type = HitboxType.Torso;

                typeof(HitboxPart).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(part, null);
                typeof(HitboxTimeline).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(timeline, null);

                rewinder.Register(timeline);
                entityGos.Add(entityGo);
            }

            // Simulate frames with random jittery movement
            for (uint tick = 1; tick <= numTicks; tick++)
            {
                for (int e = 0; e < entityGos.Count; e++)
                {
                    if (entityGos[e] == null) continue;

                    // Randomly destroy some entities to fuzz the NextObbIndex/PrevObbIndex fallback
                    if (rng.NextFloat() < 0.02f)
                    {
                        GameObject.DestroyImmediate(entityGos[e]);
                        entityGos[e] = null;
                        continue;
                    }

                    entityGos[e].transform.position += new Vector3(rng.NextFloat(-1f, 1f), rng.NextFloat(-1f, 1f), rng.NextFloat(-1f, 1f));
                    entityGos[e].transform.rotation = Quaternion.Euler(rng.NextFloat(0, 360), rng.NextFloat(0, 360), rng.NextFloat(0, 360));
                }

                Physics.SyncTransforms();
                rewinder.RecordTick(tick);
                rewinder.CompleteJobs();

                // Fuzz queries at random fractional ticks in the past
                for (int q = 0; q < queriesPerTick; q++)
                {
                    float exactTick = rng.NextFloat(1f, tick + 0.99f); // Can be anywhere from tick 1 up to slightly ahead of current tick
                    Vector3 origin = new Vector3(rng.NextFloat(-50f, 50f), rng.NextFloat(-50f, 50f), rng.NextFloat(-50f, 50f));
                    Vector3 dir = math.normalize(new Vector3(rng.NextFloat(-1f, 1f), rng.NextFloat(-1f, 1f), rng.NextFloat(-1f, 1f)));
                    float dist = rng.NextFloat(1f, 100f);
                    float radius = rng.NextFloat(0.1f, 5f);

                    int queryType = rng.NextInt(0, 4);
                    try
                    {
                        switch (queryType)
                        {
                            case 0:
                                rewinder.Raycast(origin, dir, dist, exactTick, out HitResult _);
                                break;
                            case 1:
                                rewinder.SphereCast(origin, radius, dir, dist, exactTick, out HitResult _);
                                break;
                            case 2:
                                rewinder.OverlapSphereAll(origin, radius, exactTick);
                                break;
                            case 3:
                                rewinder.RaycastAll(origin, dir, dist, exactTick);
                                break;
                        }
                    }
                    catch (System.Exception ex)
                    {
                        Assert.Fail($"Exception thrown during fuzzing at tick {exactTick} with query {queryType} (useCatmullRom={useCatmullRom}): {ex.Message}\n{ex.StackTrace}");
                    }
                }
            }
        }
    }
}
