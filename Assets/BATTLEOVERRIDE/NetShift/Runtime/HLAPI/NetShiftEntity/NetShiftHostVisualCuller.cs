// [NetShift HLAPI]
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.HLAPI
{
    /// <summary>
    /// Automatically disables client-only visual and audio components on the Server's instance
    /// when running in Host Client mode (same process running both client and server).
    /// </summary>
    [RequireComponent(typeof(NetShiftEntity))]
    [AddComponentMenu("NetShift/HLAPI/NetShift Host Visual Culler")]
    public class NetShiftHostVisualCuller : MonoBehaviour
    {
        private NetShiftEntity _entity;

        private void Awake()
        {
            _entity = GetComponent<NetShiftEntity>();
        }

        private void Start()
        {
            // If this is the server's authoritative entity and we are in a Host mode environment
            if (_entity.IsServerMainOwner && NetShiftRunner.Instance != null && NetShiftRunner.Instance.IsHost && NetShiftRunner.Instance.Client != null)
            {
                if (_entity.ControllerId == NetShiftRunner.Instance.Client.ClientConfig.PlayerId)
                {
                    CullClientComponents();
                }
            }
        }

        private void CullClientComponents()
        {
            // Disable Renderers (MeshRenderer, SkinnedMeshRenderer, etc.)
            foreach (var r in GetComponentsInChildren<Renderer>(true))
            {
                r.enabled = false;
            }

            // Disable AudioSources
            foreach (var audio in GetComponentsInChildren<AudioSource>(true))
            {
                audio.enabled = false;
            }

            // Disable Cameras
            foreach (var cam in GetComponentsInChildren<Camera>(true))
            {
                cam.enabled = false;
            }

            // Disable AudioListeners
            foreach (var listener in GetComponentsInChildren<AudioListener>(true))
            {
                listener.enabled = false;
            }

            // Disable Canvas components (UI overlays, nameplates)
            foreach (var canvas in GetComponentsInChildren<Canvas>(true))
            {
                canvas.enabled = false;
            }

            // Disable Light components
            foreach (var light in GetComponentsInChildren<Light>(true))
            {
                light.enabled = false;
            }
        }
    }
}
