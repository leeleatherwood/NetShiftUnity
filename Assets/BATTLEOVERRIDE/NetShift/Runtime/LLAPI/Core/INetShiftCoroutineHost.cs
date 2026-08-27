// [NetShift LLAPI]
using System.Collections;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    /// <summary>
    /// Somewhere to run work that has to be spread across frames - pool prewarming, pool decay,
    /// background growth. LLAPI needs this because Unity will only run a coroutine on a live
    /// MonoBehaviour, and the types that need one (the prefab registry) are plain objects.
    ///
    /// This exists as an interface rather than a hard reference to a runner because the prefab
    /// registry used to host its coroutines on the HLAPI <c>NetShiftRunner.Instance</c> singleton.
    /// That inverted the layering - the low layer could not prewarm a pool unless the facade
    /// happened to be in the scene - and it silently no-opped when it was not, leaving every pool
    /// unwarmed and every spawn a synchronous Instantiate.
    /// </summary>
    public interface INetShiftCoroutineHost
    {
        void StartRoutine(IEnumerator routine);
    }

    /// <summary>
    /// The LLAPI-owned default host, so a game that never touches HLAPI still gets working pools.
    /// HLAPI's runner is a perfectly good <see cref="INetShiftCoroutineHost"/> and callers that
    /// have one should pass it; this is the fallback for callers that do not.
    /// </summary>
    [AddComponentMenu("")]
    public sealed class NetShiftCoroutineHost : MonoBehaviour, INetShiftCoroutineHost
    {
        private static NetShiftCoroutineHost _instance;

        /// <summary>
        /// Creates the shared host on first use. Hidden and DontDestroyOnLoad: it is an
        /// implementation detail with no inspector value, and it has to outlive a scene load
        /// because pool decay runs for the lifetime of the peer, not of a scene.
        ///
        /// Returns null outside play mode - <c>Object.DontDestroyOnLoad</c> and coroutines are both
        /// meaningless there, and callers already treat a missing host as "do the work
        /// synchronously or not at all".
        /// </summary>
        public static INetShiftCoroutineHost Shared
        {
            get
            {
                if (!Application.isPlaying) return null;
                if (_instance == null)
                {
                    var go = new GameObject("[NetShift] CoroutineHost")
                    {
                        hideFlags = HideFlags.HideAndDontSave
                    };
                    DontDestroyOnLoad(go);
                    _instance = go.AddComponent<NetShiftCoroutineHost>();
                }
                return _instance;
            }
        }

        public void StartRoutine(IEnumerator routine)
        {
            if (routine == null) return;
            StartCoroutine(routine);
        }

        private void OnDestroy()
        {
            if (_instance == this) _instance = null;
        }
    }
}
