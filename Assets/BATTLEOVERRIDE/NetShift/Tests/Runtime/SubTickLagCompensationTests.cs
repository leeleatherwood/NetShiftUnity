using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using Unity.Mathematics;
using System.Collections.Generic;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class SubTickLagCompensationTests
    {
        private HitboxRewinder rewinder;
        private GameObject rewinderGo;
        private GameObject entityGo;
        private HitboxTimeline timeline;
        private ulong _nativeContext;
        
        [SetUp]
        public void Setup()
        {
            rewinderGo = new GameObject();
            rewinder = rewinderGo.AddComponent<HitboxRewinder>();
            typeof(HitboxRewinder).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(rewinder, null);

            // Its own native context. The lag compensator used to be a process global, so a bare
            // rewinder with no NetShiftPeer beside it recorded into it happily; it is per context
            // now, and an unbound rewinder is a no-op that reports every shot as a miss. Binding one
            // per test is also what makes these cases independent of each other's hitbox history,
            // where they used to share one compensator and rely on Clear.
            _nativeContext = NetShiftCoreNative.CreateContext();
            Assert.AreNotEqual(0UL, _nativeContext, "could not create a native context");
            rewinder.BindNativeContext(_nativeContext);

            entityGo = new GameObject("Player");
            timeline = entityGo.AddComponent<HitboxTimeline>();
            timeline.EntityId = 100;

            var partGo = new GameObject("Torso");
            partGo.transform.SetParent(entityGo.transform);
            partGo.transform.localPosition = Vector3.zero;
            
            var box = partGo.AddComponent<BoxCollider>();
            box.size = new Vector3(1, 1, 1);
            
            var part = partGo.AddComponent<HitboxPart>();
            part.Type = HitboxType.Torso;

            typeof(HitboxPart).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(part, null);
            typeof(HitboxTimeline).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(timeline, null);

            rewinder.Register(timeline);
        }

        [TearDown]
        public void Teardown()
        {
            typeof(HitboxRewinder).GetMethod("OnDestroy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(rewinder, null);
            NetShiftCoreNative.DestroyContext(_nativeContext);
            _nativeContext = 0;
            GameObject.DestroyImmediate(rewinderGo);
            GameObject.DestroyImmediate(entityGo);
        }

        private void SimulateFrames()
        {
            // Frame 10: Player is at (0, 0, 0)
            entityGo.transform.position = new Vector3(0, 0, 0); 
            Physics.SyncTransforms();
            rewinder.RecordTick(10); 
            rewinder.CompleteJobs();

            // Frame 11: Player moves to (10, 0, 0)
            entityGo.transform.position = new Vector3(10, 0, 0); 
            Physics.SyncTransforms();
            rewinder.RecordTick(11); 
            rewinder.CompleteJobs();
        }

        [Test]
        public void SubTickSphereCast_HitsInterpolatedPosition()
        {
            SimulateFrames();
            // Sub-tick exactly 10.5f (halfway between (0,0,0) and (10,0,0), so (5,0,0))
            bool hit = rewinder.SphereCast(new Vector3(5, 0, -5), 0.5f, Vector3.forward, 10f, 10.5f, out HitResult result);
            Assert.IsTrue(hit, "SphereCast should hit player at interpolated sub-tick position (5,0,0)");
            Assert.AreEqual(100u, result.HitEntityId);
        }

        [Test]
        public void SubTickOverlapSphere_FindsInterpolatedPosition()
        {
            SimulateFrames();
            // Sub-tick exactly 10.25f (quarterway, so (2.5,0,0))
            var hits = rewinder.OverlapSphereAll(new Vector3(2.5f, 0, 0), 1f, 10.25f);
            Assert.AreEqual(1, hits.Length, "OverlapSphere should hit player at interpolated sub-tick position (2.5,0,0)");
            Assert.AreEqual(100u, hits[0].HitEntityId);
        }

        [Test]
        public void SubTickRaycastAll_PiercesInterpolatedPosition()
        {
            // Add a second entity
            var entityGo2 = new GameObject("Player2");
            var timeline2 = entityGo2.AddComponent<HitboxTimeline>();
            timeline2.EntityId = 101;
            var partGo2 = new GameObject("Torso2");
            partGo2.transform.SetParent(entityGo2.transform);
            partGo2.transform.localPosition = Vector3.zero;
            var box2 = partGo2.AddComponent<BoxCollider>();
            box2.size = new Vector3(1, 1, 1);
            var part2 = partGo2.AddComponent<HitboxPart>();
            part2.Type = HitboxType.Torso;
            typeof(HitboxPart).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(part2, null);
            typeof(HitboxTimeline).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(timeline2, null);
            rewinder.Register(timeline2);

            // Record Frame 10: Player1 is at (0, 0, 0), Player2 is at (0, 0, 5)
            entityGo.transform.position = new Vector3(0, 0, 0); 
            entityGo2.transform.position = new Vector3(0, 0, 5); 
            Physics.SyncTransforms();
            rewinder.RecordTick(10); 
            rewinder.CompleteJobs();
            
            // Record Frame 11: Player1 moves to (10, 0, 0), Player2 moves to (10, 0, 5)
            entityGo.transform.position = new Vector3(10, 0, 0); 
            entityGo2.transform.position = new Vector3(10, 0, 5); 
            Physics.SyncTransforms();
            rewinder.RecordTick(11); 
            rewinder.CompleteJobs();

            // Sub-tick exactly 10.75f (three-quarters way, so X=7.5)
            // Player1 is at (7.5, 0, 0), Player2 is at (7.5, 0, 5)
            // Shoot ray down Z axis from (7.5, 0, -5) to pierce both
            var hits = rewinder.RaycastAll(new Vector3(7.5f, 0, -5), Vector3.forward, 20f, 10.75f);
            Assert.AreEqual(2, hits.Length, "RaycastAll should pierce both players at interpolated sub-tick positions");
            
            GameObject.DestroyImmediate(entityGo2);
        }

        [Test]
        public void RaycastAll_PiercesThousandTargets()
        {
            // Unregister the default entity created in Setup() so we only test our 1000 specific targets
            rewinder.Unregister(timeline);

            const int targetCount = 1000;
            var entities = new List<GameObject>(targetCount);

            for (int i = 0; i < targetCount; i++)
            {
                var go = new GameObject($"Target_{i}");
                var t = go.AddComponent<HitboxTimeline>();
                t.EntityId = (uint)(200 + i);
                
                var partGo = new GameObject("Torso");
                partGo.transform.SetParent(go.transform);
                partGo.transform.localPosition = Vector3.zero;
                
                var box = partGo.AddComponent<BoxCollider>();
                box.size = new Vector3(1, 1, 1);
                
                var part = partGo.AddComponent<HitboxPart>();
                part.Type = HitboxType.Torso;
                
                typeof(HitboxPart).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(part, null);
                typeof(HitboxTimeline).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(t, null);
                
                rewinder.Register(t);
                
                // Position targets in a line along the Z axis, 1 unit apart
                go.transform.position = new Vector3(0, 0, i * 1.0f);
                entities.Add(go);
            }
            
            Physics.SyncTransforms();
            rewinder.RecordTick(20);
            rewinder.CompleteJobs();
            
            // Raycast starting from Z = -5, going along Z axis, max distance 2000 to cover all 1000 units
            var hits = rewinder.RaycastAll(new Vector3(0, 0, -5), Vector3.forward, 2000f, 20f);
            
            Assert.AreEqual(targetCount, hits.Length, $"RaycastAll should pierce exactly {targetCount} targets");
            
            foreach (var go in entities)
            {
                GameObject.DestroyImmediate(go);
            }
        }

        [Test]
        public void SubTickFallback_WhenTickBIsMissing()
        {
            // Record Frame 10: Player is at (0, 0, 0)
            entityGo.transform.position = new Vector3(0, 0, 0); 
            Physics.SyncTransforms();
            rewinder.RecordTick(10); 
            rewinder.CompleteJobs();

            // DO NOT RECORD FRAME 11, mimicking the most recent tick
            
            // Query 10.5f, since 11 doesn't exist, it should fallback gracefully to (0,0,0)
            bool hit = rewinder.Raycast(new Vector3(0, 0, -5), Vector3.forward, 10f, 10.5f, out HitResult result);
            Assert.IsTrue(hit, "Should fallback to Tick 10 position if Tick 11 is missing");
            Assert.AreEqual(100u, result.HitEntityId);
        }
    }
}
