using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using System.Collections.Generic;
using System;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    [TestFixture]
    public class AdvancedNetworkScenariosTests
    {
        private List<GameObject> _spawnedGameObjects = new List<GameObject>();

        [TearDown]
        public void Teardown()
        {
            foreach (var go in _spawnedGameObjects)
            {
                if (go != null)
                {
                    GameObject.DestroyImmediate(go);
                }
            }
            _spawnedGameObjects.Clear();
        }

        private GameObject CreateGameObject(string name)
        {
            var go = new GameObject(name);
            _spawnedGameObjects.Add(go);
            return go;
        }

        private (MemoryTransport server, MemoryTransport client) CreateMemoryTransportPair()
        {
            var pair = MemoryTransport.CreatePair();
            _spawnedGameObjects.Add(pair.server.gameObject);
            _spawnedGameObjects.Add(pair.client.gameObject);
            return pair;
        }

        // Deterministic test-only netcode private key. Never all-zero (that is renetcode's
        // Unsecure key, which StartServer now refuses outright) and never reused outside
        // this test process.
        private static readonly byte[] TestNetcodePrivateKey = BuildTestPrivateKey();
        private const ulong TestProtocolId = 0xC0FFEE;

        private static byte[] BuildTestPrivateKey()
        {
            var key = new byte[32];
            for (int i = 0; i < key.Length; i++) key[i] = (byte)(i + 1);
            return key;
        }

        /// <summary>
        /// Mints a real ConnectToken via the native netshift_generate_connect_token
        /// export, exactly as a login/matchmaker service would, so
        /// RealSocketConnectionTest exercises the actual Secure-mode handshake rather
        /// than a stand-in.
        /// </summary>
        private static unsafe byte[] GenerateTestConnectToken(ulong clientId, string serverAddr)
        {
            byte[] addrBytes = System.Text.Encoding.UTF8.GetBytes(serverAddr);
            byte[] outBuf = new byte[2048];
            fixed (byte* keyPtr = TestNetcodePrivateKey)
            fixed (byte* addrPtr = addrBytes)
            fixed (byte* outPtr = outBuf)
            {
                int outLen;
                int result = NetShiftCoreNative.netshift_generate_connect_token(
                    keyPtr, TestProtocolId, clientId, 300,
                    addrPtr, addrBytes.Length,
                    outPtr, outBuf.Length, &outLen);
                Assert.AreEqual(1, result, "Failed to generate a test connect token.");
                var token = new byte[outLen];
                Array.Copy(outBuf, token, outLen);
                return token;
            }
        }

        [Test]
        public void RealSocketConnectionTest()
        {
            var serverGo = CreateGameObject("Server");
            var clientGo = CreateGameObject("Client");

            var server = serverGo.AddComponent<NetShiftServer>();
            var client = clientGo.AddComponent<NetShiftClient>();

            var serverTransport = serverGo.AddComponent<RustNativeTransport>();
            var clientTransport = clientGo.AddComponent<RustNativeTransport>();

            serverTransport.NetcodePrivateKey = TestNetcodePrivateKey;
            serverTransport.ProtocolId = TestProtocolId;
            clientTransport.ConnectToken = GenerateTestConnectToken(clientId: 1, $"127.0.0.1:{serverTransport.Port}");

            server.Initialize(serverTransport, new NetShiftServerConfig());
            client.Initialize(clientTransport, new NetShiftClientConfig());

            server.StartServer();
            client.ConnectToServer();

            bool connected = false;
            client.OnConnectedToServer += () => connected = true;

            float startTime = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - startTime < 3.0f && !connected)
            {
                server.PlaybackTick();
                client.PlaybackTick();
                System.Threading.Thread.Sleep(20);
            }

            Assert.IsTrue(connected, "Client failed to establish a real loopback socket connection with the server.");

            client.Shutdown();
            server.Shutdown();
        }

        [Test]
        public void DisconnectReconnectTest()
        {
            var serverGo = CreateGameObject("Server");
            var clientGo = CreateGameObject("Client");

            var server = serverGo.AddComponent<NetShiftServer>();
            var client = clientGo.AddComponent<NetShiftClient>();

            var (serverTransport, clientTransport) = CreateMemoryTransportPair();
            clientTransport.SetRemote(serverTransport);

            server.Initialize(serverTransport, new NetShiftServerConfig());
            client.Initialize(clientTransport, new NetShiftClientConfig());

            server.StartServer();
            client.ConnectToServer();

            // Tick once to establish connection
            server.PlaybackTick();
            client.PlaybackTick();

            // Client should be connected. Authenticate to establish connection manager entry.
            server.Connections.AddConnection(1, 0);
            server.Connections.Authenticate(1, "test-user");
            server.Players.TryAuthenticatePlayer(1, new AuthMessage { Role = AuthRole.Client, PlayerId = 1, SessionToken = System.Guid.NewGuid() }, out _);

            bool disconnectedEventFired = false;
            client.OnDisconnected += (reason) => disconnectedEventFired = true;

            // Trigger disconnect on Server
            server.Kick(1, "Test Kick");

            // Tick to process the disconnect event
            server.PlaybackTick();
            client.PlaybackTick();

            Assert.IsTrue(disconnectedEventFired, "Client should receive disconnection event");

            // Reconnect
            client.Shutdown();
            client.Initialize(clientTransport, new NetShiftClientConfig());
            client.ConnectToServer();

            server.PlaybackTick();
            client.PlaybackTick();

            Assert.IsTrue(client.IsRunning, "Client should be running again after reconnection");

            client.Shutdown();
            server.Shutdown();
        }

        [Test]
        public void PacketLossAndReorderingSimulation()
        {
            var serverGo = CreateGameObject("Server");
            var clientGo = CreateGameObject("Client");

            var server = serverGo.AddComponent<NetShiftServer>();
            var client = clientGo.AddComponent<NetShiftClient>();

            var (serverMem, clientMem) = CreateMemoryTransportPair();
            clientMem.SetRemote(serverMem);

            var simGo = CreateGameObject("Simulator");
            var conditionSimulator = simGo.AddComponent<NetworkConditionSimulator>();
            conditionSimulator.ApplyInbound = true;
            conditionSimulator.ApplyOutbound = true;
            conditionSimulator.PacketLossPercent = 10f; // 10% packet loss
            conditionSimulator.LatencyMs = 50f;        // 50ms base latency
            conditionSimulator.JitterMs = 20f;          // 20ms jitter (causes reordering)

            var serverSimulated = new NetworkConditionSimulatorTransport(serverMem, conditionSimulator);
            var clientSimulated = new NetworkConditionSimulatorTransport(clientMem, conditionSimulator);

            server.Initialize(serverSimulated, new NetShiftServerConfig());
            client.Initialize(clientSimulated, new NetShiftClientConfig());

            server.StartServer();
            client.ConnectToServer();

            // Authenticate client
            server.Connections.AddConnection(1, 0);
            server.Connections.Authenticate(1, "1");
            server.Players.TryAuthenticatePlayer(1, new AuthMessage { Role = AuthRole.Client, PlayerId = 1, SessionToken = System.Guid.NewGuid() }, out _);

            // Simulate ticks
            Assert.DoesNotThrow(() =>
            {
                for (int i = 0; i < 30; i++)
                {
                    server.PlaybackTick();
                    client.PlaybackTick();
                    System.Threading.Thread.Sleep(10);
                }
            }, "Simulation crashed under packet loss and reordering!");

            client.Shutdown();
            server.Shutdown();
        }

        [Test]
        public void TickWraparoundTest()
        {
            var serverGo = CreateGameObject("Server");
            var clientGo = CreateGameObject("Client");

            var server = serverGo.AddComponent<NetShiftServer>();
            var client = clientGo.AddComponent<NetShiftClient>();

            var (serverTransport, clientTransport) = CreateMemoryTransportPair();
            clientTransport.SetRemote(serverTransport);

            server.Initialize(serverTransport, new NetShiftServerConfig());
            client.Initialize(clientTransport, new NetShiftClientConfig());

            server.StartServer();
            client.ConnectToServer();

            // Set tick close to uint.MaxValue
            uint wrapStartTick = uint.MaxValue - 2;
            server.Tick.SetTick(wrapStartTick);
            client.Tick.SetTick(wrapStartTick);

            Assert.AreEqual(wrapStartTick, server.Tick.CurrentTick);

            // Advance multiple times to wrap around
            server.Tick.Advance(); // uint.MaxValue - 1
            server.Tick.Advance(); // uint.MaxValue
            server.Tick.Advance(); // 0
            server.Tick.Advance(); // 1

            Assert.AreEqual(1u, server.Tick.CurrentTick, "Tick manager failed to wrap around to 1");

            // Verify comparison functions correctly identify wrapped ticks
            Assert.IsTrue(TickManager.IsNewer(1, wrapStartTick), "Wrapped tick (1) should be recognized as newer than pre-wrapped tick");
            Assert.AreEqual(4, TickManager.TickDifference(1, wrapStartTick), "Incorrect TickDifference computed across wraparound boundary");

            client.Shutdown();
            server.Shutdown();
        }
    }
}
