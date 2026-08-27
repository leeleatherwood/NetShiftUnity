using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI;

namespace BATTLEOVERRIDE.NetShiftDemo
{
    public class NetShiftDemoUI : MonoBehaviour
    {
        private NetShiftRunner _runner;
        private string _serverAddress = "127.0.0.1";

        private void Awake()
        {
            _runner = FindFirstObjectByType<NetShiftRunner>();
        }

        private void OnGUI()
        {
            if (_runner == null)
            {
                _runner = FindFirstObjectByType<NetShiftRunner>();
                if (_runner == null) return;
            }

            bool isServerRunning = _runner.Server != null && _runner.Server.IsRunning;
            bool isClientRunning = _runner.Client != null && _runner.Client.IsRunning;

            if (isServerRunning || isClientRunning)
            {
                NetShiftPeer peer = null;
                if (isClientRunning) peer = _runner.Client;
                else if (isServerRunning) peer = _runner.Server;

                DrawNetworkStats(peer);
                return;
            }

            GUILayout.BeginArea(new Rect(10, 10, 300, 100));
            GUILayout.Label("NetShift Demo - Server", new GUIStyle(GUI.skin.label) { fontSize = 24, fontStyle = FontStyle.Bold });

            if (GUILayout.Button("Start Server (Dedicated)"))
            {
                _runner.StartServer();
            }

            if (GUILayout.Button("Start Host (Server + Client)"))
            {
                var transport = _runner.GetComponent<NetShiftTransport>();
                if (transport is RustNativeTransport rustTransport)
                    rustTransport.Address = _serverAddress;
#if UNITY_TRANSPORT
                else if (transport is UnityRelayTransport relayTransport)
                    relayTransport.Address = _serverAddress;
#endif

                _runner.StartHost();
            }

            GUILayout.EndArea();

            GUILayout.BeginArea(new Rect(10, 120, 300, 150));
            GUILayout.Label("NetShift Demo - Client", new GUIStyle(GUI.skin.label) { fontSize = 24, fontStyle = FontStyle.Bold });

            _serverAddress = GUILayout.TextField(_serverAddress);
            
            if (GUILayout.Button("Connect Client"))
            {
                var transport = _runner.GetComponent<NetShiftTransport>();
                if (transport is RustNativeTransport rustTransport)
                    rustTransport.Address = _serverAddress;
#if UNITY_TRANSPORT
                else if (transport is UnityRelayTransport relayTransport)
                    relayTransport.Address = _serverAddress;
#endif

                _runner.StartClient();
            }
            GUILayout.EndArea();
        }

        private void DrawNetworkStats(NetShiftPeer peer)
        {
            if (peer == null || peer.Stats == null) return;

            GUILayout.BeginArea(new Rect(Screen.width - 260, 10, 250, 300));
            GUIStyle boxStyle = new GUIStyle(GUI.skin.box);
            boxStyle.normal.background = MakeTex(2, 2, new Color(0f, 0f, 0f, 0.7f));
            GUILayout.BeginVertical(boxStyle);

            GUIStyle titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 16, fontStyle = FontStyle.Bold, normal = { textColor = Color.white } };
            GUIStyle textStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, normal = { textColor = Color.white } };

            GUILayout.Label($"NetShift {(peer.IsServer ? "Server" : "Client")} Stats", titleStyle);
            GUILayout.Space(5);

            var stats = peer.Stats;
            GUILayout.Label($"Tick: {peer.Tick.CurrentTick}", textStyle);
            GUILayout.Label($"Ping (RTT): {stats.AverageRTT * 1000f:F0} ms", textStyle);
            if (peer.IsServer)
            {
                GUILayout.Label($"Connections: {stats.ConnectionCount}", textStyle);
            }
            GUILayout.Label($"Entities: {stats.NetShiftEntityCount}", textStyle);
            GUILayout.Space(5);
            GUILayout.Label($"Bytes Sent: {stats.BytesSentPerSecond / 1024} KB/s", textStyle);
            GUILayout.Label($"Bytes Recv: {stats.BytesReceivedPerSecond / 1024} KB/s", textStyle);
            GUILayout.Label($"Msgs Sent: {stats.MessagesSentPerSecond} /s", textStyle);
            GUILayout.Label($"Msgs Recv: {stats.MessagesReceivedPerSecond} /s", textStyle);
            
            GUILayout.EndVertical();
            GUILayout.EndArea();
        }

        private Texture2D MakeTex(int width, int height, Color col)
        {
            Color[] pix = new Color[width * height];
            for (int i = 0; i < pix.Length; ++i)
                pix[i] = col;
            Texture2D result = new Texture2D(width, height);
            result.SetPixels(pix);
            result.Apply();
            return result;
        }
    }
}
