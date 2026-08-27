using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class HitboxRewinderInterpolationTests
    {
        private GameObject rewinderGo;
        private HitboxRewinder rewinder;
        private NetShiftClient client;
        private NetShiftClientConfig config;
        private MemoryTransport transport;

        private GameObject entityGo;
        private HitboxTimeline timeline;

        [SetUp]
        public void Setup()
        {
            rewinderGo = new GameObject();
            rewinder = rewinderGo.AddComponent<HitboxRewinder>();
            typeof(HitboxRewinder).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(rewinder, null);

            transport = rewinderGo.AddComponent<MemoryTransport>();
            config = new NetShiftClientConfig();
            client = rewinderGo.AddComponent<NetShiftClient>();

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
            GameObject.DestroyImmediate(rewinderGo);
            GameObject.DestroyImmediate(entityGo);
        }

        [Test]
        public void HitboxRewinder_Interpolation_LinearModeCorrectness()
        {
            config.UseCatmullRomInterpolation = false;
            client.Initialize(transport, config);

            // Record trajectory: straight line motion
            // Tick 9: (0, 0, 0)
            entityGo.transform.position = new Vector3(0, 0, 0);
            Physics.SyncTransforms();
            rewinder.RecordTick(9);
            rewinder.CompleteJobs();

            // Tick 10: (0, 0, 0)
            entityGo.transform.position = new Vector3(0, 0, 0);
            Physics.SyncTransforms();
            rewinder.RecordTick(10);
            rewinder.CompleteJobs();

            // Tick 11: (10, 0, 0)
            entityGo.transform.position = new Vector3(10, 0, 0);
            Physics.SyncTransforms();
            rewinder.RecordTick(11);
            rewinder.CompleteJobs();

            // Tick 12: (10, 0, 0)
            entityGo.transform.position = new Vector3(10, 0, 0);
            Physics.SyncTransforms();
            rewinder.RecordTick(12);
            rewinder.CompleteJobs();

            // Query at 10.5. Linear mode should yield exactly (5, 0, 0).
            bool hit = rewinder.Raycast(new Vector3(5, 5, 0), Vector3.down, 10f, 10.5f, out HitResult hitResult);
            
            Assert.IsTrue(hit);
            Assert.AreEqual(100, hitResult.HitEntityId);
            // Check that hit point X is approximately 5
            Assert.AreEqual(5.0f, hitResult.HitPoint.x, 0.01f);
        }

        [Test]
        public void HitboxRewinder_Interpolation_CatmullRomModeCorrectness()
        {
            config.UseCatmullRomInterpolation = true;
            client.Initialize(transport, config);

            // Record trajectory: curvilinear/sharp speed change
            // Tick 9: (-10, 0, 0)
            entityGo.transform.position = new Vector3(-10, 0, 0);
            Physics.SyncTransforms();
            rewinder.RecordTick(9);
            rewinder.CompleteJobs();

            // Tick 10: (0, 0, 0)
            entityGo.transform.position = new Vector3(0, 0, 0);
            Physics.SyncTransforms();
            rewinder.RecordTick(10);
            rewinder.CompleteJobs();

            // Tick 11: (10, 0, 0)
            entityGo.transform.position = new Vector3(10, 0, 0);
            Physics.SyncTransforms();
            rewinder.RecordTick(11);
            rewinder.CompleteJobs();

            // Tick 12: (40, 0, 0) -- Sharp acceleration at tick 12
            entityGo.transform.position = new Vector3(40, 0, 0);
            Physics.SyncTransforms();
            rewinder.RecordTick(12);
            rewinder.CompleteJobs();

            // At tick 10.5:
            // Linear lerp position: Lerp(0, 10, 0.5) = 5
            // Catmull-Rom position with P0=-10, P1=0, P2=10, P3=40:
            // formula: 0.5 * ( (2 * 0) + (-(-10) + 10) * 0.5 + (2*-10 - 5*0 + 4*10 - 40)*0.5^2 + (-(-10) + 3*0 - 3*10 + 40)*0.5^3 )
            // = 0.5 * ( 0 + 20 * 0.5 + (-20 + 40 - 40) * 0.25 + (10 - 30 + 40) * 0.125 )
            // = 0.5 * ( 0 + 10 - 5 + 2.5 ) = 0.5 * 7.5 = 3.75
            
            // Query at 10.5. Catmull-Rom should yield position X = 3.75.
            // Let's raycast down at X = 3.75
            bool hitCatmull = rewinder.Raycast(new Vector3(3.75f, 5, 0), Vector3.down, 10f, 10.5f, out HitResult hitResCatmull);
            Assert.IsTrue(hitCatmull);
            Assert.AreEqual(3.75f, hitResCatmull.HitPoint.x, 0.01f);

            // A raycast at X = 5 should miss (or hit different coordinates if extents are small)
            // Let's verify that the center of the hitbox is indeed at 3.75f.
        }
    }
}
