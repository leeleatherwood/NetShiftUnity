using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class HitboxRewinderTests
    {
        [Test]
        public void MathRaycast_HitsHistoricalPosition()
        {
            var rewinderGo = new GameObject();
            var rewinder = rewinderGo.AddComponent<HitboxRewinder>();
            
            // Force Awake to initialize references
            typeof(HitboxRewinder).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(rewinder, null);

            // Its own native context. The lag compensator used to be a process global, so a bare
            // rewinder with no NetShiftPeer beside it recorded into it happily; it is per context
            // now, and an unbound rewinder is a no-op that reports every shot as a miss. Binding one
            // here is also what makes these fixtures independent of each other's hitbox history.
            ulong nativeContext = NetShiftCoreNative.CreateContext();
            Assert.AreNotEqual(0UL, nativeContext, "could not create a native context");
            rewinder.BindNativeContext(nativeContext);

            // Setup Entity
            var entityGo = new GameObject("Player");
            var timeline = entityGo.AddComponent<HitboxTimeline>();
            timeline.EntityId = 100;

            // Setup Hitbox Part
            var partGo = new GameObject("Torso");
            partGo.transform.SetParent(entityGo.transform);
            partGo.transform.localPosition = Vector3.zero;
            
            var box = partGo.AddComponent<BoxCollider>();
            box.size = new Vector3(1, 1, 1);
            
            var part = partGo.AddComponent<HitboxPart>();
            part.Type = HitboxType.Torso;

            // Force Awake to initialize references
            typeof(HitboxPart).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(part, null);
            typeof(HitboxTimeline).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(timeline, null);

            Assert.IsNotNull(timeline.Parts, "timeline.Parts should not be null"); 
            Assert.AreEqual(1, timeline.Parts.Length, "timeline.Parts should have 1 item"); 
            rewinder.Register(timeline);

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

            // Shoot at (0,0,0) targeting Tick 10
            bool hit10 = rewinder.Raycast(new Vector3(0, 0, -5), Vector3.forward, 10f, 10f, out HitResult result10);
            Assert.IsTrue(hit10, "Should hit player at historical position");
            Assert.AreEqual(100u, result10.HitEntityId);
            Assert.AreEqual(HitboxType.Torso, result10.HitboxType);

            // Shoot at (0,0,0) targeting Tick 11 (Player moved away)
            bool hit11 = rewinder.Raycast(new Vector3(0, 0, -5), Vector3.forward, 10f, 11f, out HitResult result11);
            Assert.IsFalse(hit11, "Should miss, player moved to (10,0,0)");

            // Sub-tick Raycast at exactly 10.5f (halfway between (0,0,0) and (10,0,0), so (5,0,0))
            bool hit10_5 = rewinder.Raycast(new Vector3(5, 0, -5), Vector3.forward, 10f, 10.5f, out HitResult result10_5);
            Assert.IsTrue(hit10_5, "Should hit player at interpolated sub-tick position (5,0,0)");
            Assert.AreEqual(100u, result10_5.HitEntityId);

            // Cleanup properly since OnDestroy is not automatically called in edit mode tests
            typeof(HitboxRewinder).GetMethod("OnDestroy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(rewinder, null);
            NetShiftCoreNative.DestroyContext(nativeContext);

            GameObject.DestroyImmediate(rewinderGo);
            GameObject.DestroyImmediate(entityGo);
        }
    }
}





