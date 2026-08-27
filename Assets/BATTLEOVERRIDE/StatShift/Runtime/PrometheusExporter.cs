using System;
using System.Net;
using System.Text;
using System.Threading;
using UnityEngine;

namespace BATTLEOVERRIDE
{
    public class PrometheusExporter
    {
        private readonly int _port;
        private Thread _serverThread;
        private HttpListener _listener;
        private bool _isRunning;

        public PrometheusExporter(int port = 9000)
        {
            _port = port;
        }

        public void Start()
        {
            if (_isRunning) return;
            _isRunning = true;
            _serverThread = new Thread(RunServer);
            _serverThread.IsBackground = true;
            _serverThread.Name = "StatShift Prometheus Exporter";
            _serverThread.Start();
        }

        public void Stop()
        {
            _isRunning = false;
            if (_listener != null && _listener.IsListening)
            {
                _listener.Stop();
                _listener.Close();
            }
            if (_serverThread != null && _serverThread.IsAlive)
            {
                _serverThread.Join(1000);
            }
        }

        private void RunServer()
        {
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://localhost:{_port}/metrics/");
                _listener.Start();

                while (_isRunning)
                {
                    var contextTask = _listener.GetContextAsync();
                    
                    // Simple poll loop to allow clean shutdown
                    while (_isRunning && !contextTask.Wait(100))
                    {
                        // Wait for a request or shutdown
                    }

                    if (!_isRunning) break;

                    var context = contextTask.Result;

                    string payload = StatShift.GenerateMetricsPayload();
                    byte[] buffer = Encoding.UTF8.GetBytes(payload);

                    context.Response.ContentType = "text/plain; version=0.0.4";
                    context.Response.ContentLength64 = buffer.Length;
                    context.Response.OutputStream.Write(buffer, 0, buffer.Length);
                    context.Response.OutputStream.Close();
                }
            }
            catch (Exception ex)
            {
                if (_isRunning)
                {
                    Debug.LogWarning($"StatShift Prometheus Exporter Error: {ex.Message}");
                }
            }
            finally
            {
                _isRunning = false;
            }
        }
    }
}
