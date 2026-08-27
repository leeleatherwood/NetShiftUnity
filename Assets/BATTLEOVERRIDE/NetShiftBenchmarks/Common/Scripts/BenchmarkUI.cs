using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;

namespace NetShiftBenchmarks.Common
{
    public class BenchmarkUI : MonoBehaviour
    {
        private BenchmarkBootstrapper bootstrapper;
        private IBenchmarkManager activeManager;

        private void Awake()
        {
            bootstrapper = GetComponent<BenchmarkBootstrapper>();
            var allManagers = FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None);
            foreach (var b in allManagers)
            {
                if (b is IBenchmarkManager bm)
                {
                    activeManager = bm;
                    break;
                }
            }
        }

        private void OnGUI()
        {
            DrawHeader();

            bool isServerRunning = bootstrapper.Server != null && bootstrapper.Server.IsRunning;
            bool isClientRunning = bootstrapper.Client != null && bootstrapper.Client.IsRunning;

            if (isServerRunning || isClientRunning)
            {
                DrawNetworkStats();
                return;
            }

            GUILayout.BeginArea(new Rect(10, 10, 300, 100));
            GUILayout.Label("NetShift Benchmark - Server", new GUIStyle(GUI.skin.label) { fontSize = 20, fontStyle = FontStyle.Bold });

            if (GUILayout.Button("Start Server (Dedicated)"))
            {
                bootstrapper.StartServer();
            }

            if (GUILayout.Button("Start Host (Server + Client)"))
            {
                bootstrapper.StartServer();
                bootstrapper.StartClient();
            }
            GUILayout.EndArea();

            GUILayout.BeginArea(new Rect(10, 120, 300, 150));
            GUILayout.Label("NetShift Benchmark - Client", new GUIStyle(GUI.skin.label) { fontSize = 20, fontStyle = FontStyle.Bold });

            bootstrapper.ServerAddress = GUILayout.TextField(bootstrapper.ServerAddress);
            
            if (GUILayout.Button("Connect Client"))
            {
                bootstrapper.StartClient();
            }
            GUILayout.EndArea();
        }

        private void DrawHeader()
        {
            int width = 600;
            int height = 100;
            GUILayout.BeginArea(new Rect((Screen.width - width) / 2, 10, width, height));
            GUIStyle boxStyle = new GUIStyle(GUI.skin.box);
            boxStyle.normal.background = MakeTex(2, 2, new Color(0f, 0f, 0f, 0.7f));
            GUILayout.BeginVertical(boxStyle);

            GUIStyle titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 16, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } };
            GUIStyle descStyle = new GUIStyle(GUI.skin.label) { fontSize = 12, alignment = TextAnchor.MiddleCenter, wordWrap = true, normal = { textColor = new Color(0.8f, 0.8f, 0.8f) } };

            string title = activeManager?.BenchmarkTitle ?? "NetShift Benchmark";
            string desc = activeManager?.BenchmarkDescription ?? "No description provided.";

            GUILayout.Label(title, titleStyle);
            GUILayout.Space(5);
            GUILayout.Label(desc, descStyle);

            GUILayout.EndVertical();
            GUILayout.EndArea();
        }

        private void DrawNetworkStats()
        {
            int yOffset = 10;
            
            var server = bootstrapper.Server;
            if (server != null && server.IsRunning && server.Stats != null)
            {
                DrawStatsBox(server, yOffset);
                yOffset += 370;
            }
            
            var client = bootstrapper.Client;
            if (client != null && client.IsRunning && client.Stats != null)
            {
                DrawStatsBox(client, yOffset);
            }
        }

        private class RollingMax
        {
            private float[] _buckets = new float[60];
            private int _currentBucket;
            private float _lastTime;
            
            public void Update(float currentTime, float value)
            {
                int elapsedSeconds = Mathf.FloorToInt(currentTime - _lastTime);
                if (elapsedSeconds > 0)
                {
                    if (elapsedSeconds >= 60)
                    {
                        for (int i = 0; i < 60; i++) _buckets[i] = 0;
                        _currentBucket = 0;
                    }
                    else
                    {
                        for (int i = 0; i < elapsedSeconds; i++)
                        {
                            _currentBucket = (_currentBucket + 1) % 60;
                            _buckets[_currentBucket] = 0;
                        }
                    }
                    _lastTime = currentTime;
                }
                
                if (value > _buckets[_currentBucket])
                {
                    _buckets[_currentBucket] = value;
                }
            }
            
            public float GetMax()
            {
                float max = 0;
                for (int i = 0; i < 60; i++)
                {
                    if (_buckets[i] > max) max = _buckets[i];
                }
                return max;
            }

            public void Clear()
            {
                for (int i = 0; i < 60; i++) _buckets[i] = 0;
                _lastTime = Time.time;
            }
        }

        private readonly System.Collections.Generic.Dictionary<string, RollingMax> _rollingMaxes = new System.Collections.Generic.Dictionary<string, RollingMax>();

        private float TrackMax(string key, float value, bool isReady)
        {
            if (!_rollingMaxes.TryGetValue(key, out var rm))
            {
                rm = new RollingMax();
                _rollingMaxes[key] = rm;
            }
            
            if (!isReady)
            {
                rm.Clear();
                return 0f;
            }

            rm.Update(Time.time, value);
            return rm.GetMax();
        }

        private void DrawStatsBox(NetShiftPeer peer, int yOffset)
        {
            GUILayout.BeginArea(new Rect(Screen.width - 320, yOffset, 310, 360));
            GUIStyle boxStyle = new GUIStyle(GUI.skin.box);
            boxStyle.normal.background = MakeTex(2, 2, new Color(0f, 0f, 0f, 0.7f));
            GUILayout.BeginVertical(boxStyle);

            GUIStyle titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, fontStyle = FontStyle.Bold, normal = { textColor = Color.white } };
            GUIStyle textStyle = new GUIStyle(GUI.skin.label) { fontSize = 12, normal = { textColor = Color.white } };

            string prefix = peer.IsServer ? "server" : "client";

            GUILayout.Label($"NetShift Benchmark {(peer.IsServer ? "Server" : "Client")} Stats", titleStyle);
            GUILayout.Space(5);

            GUILayout.Label($"Tick: {peer.Tick.CurrentTick}", textStyle);
            GUILayout.Label($"Ping (RTT): {StatShift.GetGauge($"netshift_{prefix}_rtt_ms"):F0} ms", textStyle);
            if (peer.IsServer)
            {
                GUILayout.Label($"Connections: {StatShift.GetGauge("netshift_server_connections")}", textStyle);
            }
            GUILayout.Label($"Entities: {StatShift.GetGauge($"netshift_{prefix}_entities")}", textStyle);
            GUILayout.Space(5);
            
            bool isReady = activeManager == null || activeManager.IsReady;

            float bytesSent = (float)(StatShift.GetGauge($"netshift_{prefix}_bytes_sent_ps") / 1024.0);
            float bytesRecv = (float)(StatShift.GetGauge($"netshift_{prefix}_bytes_recv_ps") / 1024.0);
            float maxBytesSent = TrackMax($"{prefix}_bytes_sent", bytesSent, isReady);
            float maxBytesRecv = TrackMax($"{prefix}_bytes_recv", bytesRecv, isReady);

            GUILayout.Label($"Bytes Sent: {bytesSent:F2} KB/s (1m Max: {maxBytesSent:F2})", textStyle);
            GUILayout.Label($"Bytes Recv: {bytesRecv:F2} KB/s (1m Max: {maxBytesRecv:F2})", textStyle);
            GUILayout.Label($"Msgs Sent: {StatShift.GetGauge($"netshift_{prefix}_msgs_sent_ps")} /s", textStyle);
            GUILayout.Label($"Msgs Recv: {StatShift.GetGauge($"netshift_{prefix}_msgs_recv_ps")} /s", textStyle);
            
            GUILayout.Space(5);
            
            float tickCpu = (float)StatShift.GetTimingAverage($"netshift_{prefix}_tick_execution");
            float maxTickCpu = TrackMax($"{prefix}_tick_cpu", tickCpu, isReady);

            GUILayout.Label($"Tick CPU: {tickCpu:F2} ms (1m Max: {maxTickCpu:F2})", textStyle);

            if (peer.IsServer)
            {
                float bcastCpu = (float)StatShift.GetTimingAverage("netshift_server_snapshot_broadcast");
                float maxBcastCpu = TrackMax("server_bcast_cpu", bcastCpu, isReady);

                GUILayout.Label($"Bcast CPU: {bcastCpu:F2} ms (1m Max: {maxBcastCpu:F2})", textStyle);
            }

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
