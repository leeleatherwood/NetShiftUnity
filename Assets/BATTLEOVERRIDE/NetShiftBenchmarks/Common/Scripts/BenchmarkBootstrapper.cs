using BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using System;

namespace NetShiftBenchmarks.Common
{
    public class BenchmarkBootstrapper : MonoBehaviour
    {
        // Trigger domain reload
        [Header("Prefabs")]
        [SerializeField] private GameObject[] networkPrefabs;

        [Header("Networking Configuration")]
        [SerializeField] private ushort port = 7777;
        [SerializeField] private NetShiftServerConfig serverConfig;
        [SerializeField] private NetShiftClientConfig clientConfig;
        [SerializeField] private NetShiftTransport transportComponent;

        public NetShiftServer Server { get; private set; }
        public NetShiftClient Client { get; private set; }

        public event Action OnServerStarted;
        public event Action OnClientStarted;

        private void Awake()
        {
            Application.runInBackground = true;

            if (serverConfig == null) serverConfig = new NetShiftServerConfig();
            serverConfig.TimeoutTicks = 6000;

            if (clientConfig == null) clientConfig = new NetShiftClientConfig();
        }

        public string ServerAddress = "127.0.0.1";

        public void StartServer()
        {
            var go = new GameObject("NetShiftServer");
            go.transform.SetParent(transform);
            
            Server = go.AddComponent<NetShiftServer>();
            ITransport transport = InstantiateTransport(go.transform);

            var simulator = GetComponent<NetworkConditionSimulator>();
            if (simulator == null && transport is MonoBehaviour monoTransport)
            {
                simulator = monoTransport.GetComponent<NetworkConditionSimulator>();
            }

            if (simulator != null)
            {
                transport = simulator.WrapTransport(transport);
            }
            
            if (transport == null)
            {
                Debug.LogError("No NetShiftTransport component assigned to BenchmarkBootstrapper!");
                return;
            }

            Server.Initialize(transport, serverConfig);

            if (transport is RustNativeTransport rustTransport)
                rustTransport.Port = port;
#if UNITY_TRANSPORT
            else if (transport is UnityRelayTransport relayTransport)
                relayTransport.Port = port;
#endif

            Server.StartServer();
            
            StatShift.EnablePrometheusEndpoint(9000);

            Debug.Log($"[BenchmarkServer] Started on port {port}");
            OnServerStarted?.Invoke();
        }

        public void StartClient()
        {
            var go = new GameObject("NetShiftClient");
            go.transform.SetParent(transform);
            
            Client = go.AddComponent<NetShiftClient>();
            ITransport transport = InstantiateTransport(go.transform);

            var simulator = GetComponent<NetworkConditionSimulator>();
            if (simulator == null && transport is MonoBehaviour monoTransport)
            {
                simulator = monoTransport.GetComponent<NetworkConditionSimulator>();
            }

            if (simulator != null)
            {
                transport = simulator.WrapTransport(transport);
            }
            
            if (transport == null)
            {
                Debug.LogError("No NetShiftTransport component assigned to BenchmarkBootstrapper!");
                return;
            }

            Client.Initialize(transport, clientConfig);


            Client.OnConnectedToServer += () =>
            {
                Debug.Log("[BenchmarkClient] Transport connected. Authenticating...");
                Client.Authenticate(Client.ServerConnectionId, null);
            };

            if (transport is RustNativeTransport rustTransport)
            {
                rustTransport.Port = port;
                rustTransport.Address = ServerAddress;
            }
#if UNITY_TRANSPORT
            else if (transport is UnityRelayTransport relayTransport)
            {
                relayTransport.Port = port;
                relayTransport.Address = ServerAddress;
            }
#endif

            Client.ConnectToServer();
            
            Debug.Log($"[BenchmarkClient] Connecting to {ServerAddress}:{port}");
            OnClientStarted?.Invoke();
        }



        private ITransport InstantiateTransport(Transform parent)
        {
            if (transportComponent != null)
            {
                if (transportComponent.gameObject == this.gameObject)
                {
                    var newTransportGo = new GameObject(transportComponent.GetType().Name);
                    newTransportGo.transform.SetParent(parent);
                    return newTransportGo.AddComponent(transportComponent.GetType()) as ITransport;
                }
                return Instantiate(transportComponent, parent);
            }
            return null;
        }

        private void OnDestroy()
        {
            if (Server != null) Server.Shutdown();
            if (Client != null) Client.Shutdown();
        }
    }
}
