using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using NetShiftBenchmarks.Common;

namespace NetShiftBenchmarks.CSP
{
    public class CSPBenchmarkManager : MonoBehaviour, IBenchmarkManager
    {
        [SerializeField] private BenchmarkBootstrapper bootstrapper;
        [SerializeField] private GameObject characterPrefab;
        [SerializeField] private Vector3 spawnPosition = new Vector3(0, 1, 0);

        private NetShiftEntity localCharacterIdentity;

        public string BenchmarkTitle => "Client-Side Prediction (CSP)";
        public string BenchmarkDescription => "Demonstrates 2D platforming with Instant Client-Side Prediction (Blue) and authoritative Server Reconciliation (Red Ghost).\n\nNOTE: A simulated latency of ~400ms is applied by default. To adjust or disable this latency, select the 'LiteNetLibTransport' GameObject in the scene hierarchy and modify the 'NetworkConditionSimulator' component.";

        public bool IsReady { get; private set; }
        public bool IsRunning => IsReady;
        public BenchmarkBootstrapper Bootstrapper => bootstrapper;

        private void Awake()
        {
            if (bootstrapper == null)
            {
                bootstrapper = FindFirstObjectByType<BenchmarkBootstrapper>();
            }

            if (bootstrapper != null)
            {
                bootstrapper.OnServerStarted += HandleServerStarted;
                bootstrapper.OnClientStarted += HandleClientStarted;
            }
        }

        private void HandleServerStarted()
        {
            // The Server doesn't need to do anything specific for this benchmark right now,
            // as NetShift naturally accepts connections and replicates entities.
            // But if we want the server to spawn the player, we must listen for connection events.
            bootstrapper.Server.OnClientReady += OnClientReady;
            IsReady = true;
        }

        private void OnClientReady(PeerConnection connection)
        {
            // Spawn the character prefab for this client and grant them ownership
            GameObject characterObj = Instantiate(characterPrefab, spawnPosition, Quaternion.identity);
            var identity = characterObj.GetComponent<NetShiftEntity>();
            
            // ServerInitialize grants ownership to the specified connection ID
            identity.ServerInitialize(bootstrapper.Server, connection.ConnectionId);
        }

        private void HandleClientStarted()
        {
            IsReady = true;
        }

        private void OnDestroy()
        {
            if (bootstrapper != null)
            {
                if (bootstrapper.Server != null)
                {
                    bootstrapper.Server.OnClientReady -= OnClientReady;
                }
                bootstrapper.OnServerStarted -= HandleServerStarted;
                bootstrapper.OnClientStarted -= HandleClientStarted;
            }
        }
    }
}
