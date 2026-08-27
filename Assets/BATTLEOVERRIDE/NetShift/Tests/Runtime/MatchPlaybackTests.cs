using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Recording;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class MatchPlaybackTests
    {
        [Test]
        public void MatchPlayback_Component_CanBeAttached()
        {
            var go = new GameObject();
            var playback = go.AddComponent<MatchPlayback>();
            Assert.IsNotNull(playback);
            GameObject.DestroyImmediate(go);
        }
    }
}

