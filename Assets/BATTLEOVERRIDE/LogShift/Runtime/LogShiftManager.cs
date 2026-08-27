using UnityEngine;

namespace BATTLEOVERRIDE
{
    [DefaultExecutionOrder(-100)] // Ensure this awakes early if placed in a scene
    public class LogShiftManager : MonoBehaviour
    {
        [Header("Performance Settings")]
        [Tooltip("If enabled, strips the stack trace from normal LogShift.Log calls to improve performance.")]
        public bool stripNormalStackTraces = true;
        
        [Tooltip("If enabled, strips the stack trace from normal LogShift.LogWarning calls to improve performance.")]
        public bool stripWarningStackTraces = true;

        [Tooltip("The maximum number of logs that can be queued before they are silently dropped. Prevents out of memory during massive log spam.")]
        public int maxQueueSize = 2000;

        private static LogShiftManager _instance;
        public static LogShiftManager Instance => _instance;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Initialize()
        {
            if (_instance == null)
            {
                var go = new GameObject("[LogShiftManager]");
                _instance = go.AddComponent<LogShiftManager>();
                DontDestroyOnLoad(go);
            }
        }

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                // If a manager already exists, and this is a new one loaded from a scene,
                // apply the scene's configured settings to the persistent instance and destroy this duplicate.
                _instance.stripNormalStackTraces = this.stripNormalStackTraces;
                _instance.stripWarningStackTraces = this.stripWarningStackTraces;
                _instance.maxQueueSize = this.maxQueueSize;
                Destroy(gameObject);
                return;
            }
            
            _instance = this;
            DontDestroyOnLoad(gameObject);
        }

        private void LateUpdate()
        {
            LogShift.FlushQueue();
        }
    }
}
