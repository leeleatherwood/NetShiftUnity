using UnityEngine;

namespace BATTLEOVERRIDE
{
    public class StatShiftManager : MonoBehaviour
    {
        private void Update()
        {
            StatShift.Tick();
        }

        private void OnDisable()
        {
            StatShift.DisablePrometheusEndpoint();
        }
    }
}
