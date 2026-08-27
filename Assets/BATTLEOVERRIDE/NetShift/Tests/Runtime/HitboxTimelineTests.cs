using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class HitboxTimelineTests
    {
        [Test]
        public void HitboxTimeline_Component_CanBeAttached()
        {
            var go = new GameObject();
            var timeline = go.AddComponent<HitboxTimeline>();
            Assert.IsNotNull(timeline);
            GameObject.DestroyImmediate(go);
        }
    }
}

