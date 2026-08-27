using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using System;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using System.Text;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class NetShiftServerLagCompensationTests
    {
        private GameObject _serverGo;
        private GameObject _clientGo;
        private NetShiftServer _server;
        private NetShiftClient _client;
        private MemoryTransport _serverTransport;
        private MemoryTransport _clientTransport;

        [SetUp]
        public void Setup()
        {
            _serverGo = new GameObject("Server");
            _clientGo = new GameObject("Client");

            _server = _serverGo.AddComponent<NetShiftServer>();
            _client = _clientGo.AddComponent<NetShiftClient>();

            var (sTrans, cTrans) = MemoryTransport.CreatePair();
            _serverTransport = sTrans;
            _clientTransport = cTrans;
            _clientTransport.SetRemote(_serverTransport);
        }

        [TearDown]
        public void Teardown()
        {
            if (_client != null) _client.Shutdown();
            if (_server != null) _server.Shutdown();

            GameObject.DestroyImmediate(_clientGo);
            GameObject.DestroyImmediate(_serverGo);
            if (_clientTransport != null) GameObject.DestroyImmediate(_clientTransport.gameObject);
            if (_serverTransport != null) GameObject.DestroyImmediate(_serverTransport.gameObject);
        }

        private void AuthenticateClient()
        {
            var serverConfig = new NetShiftServerConfig
            {
                MaxHitboxHistoryTicks = 128
            };
            serverConfig.EdgeFilter = null;
            
            var clientConfig = new NetShiftClientConfig();
            clientConfig.EdgeFilter = null;

            _server.Initialize(_serverTransport, serverConfig);
            _server.StartServer();

            _client.Initialize(_clientTransport, clientConfig);
            _client.ConnectToServer();


            for (int i = 0; i < 5; i++)
            {
                _server.PlaybackTick();
                _client.PlaybackTick();
            }

            Assert.IsTrue(_client.IsAuthenticated, "Client failed to authenticate for test.");
            
            // Advance server tick to 1000 to have a realistic timeline
            for (int i = 0; i < 1000; i++)
            {
                _server.PlaybackTick();
                _client.PlaybackTick();
            }
        }

        [Test]
        public void LagCompensation_ClampsFutureRenderTick()
        {
            AuthenticateClient();
            
            uint currentTick = _server.Tick.CurrentTick;
            float futureTick = currentTick + 50f;

            var msg = new InputBatchMessage
            {
                SubTickOffset = 0f,
                LastSnapshotTick = currentTick,
                HistoryCount = 10,
                History = new InputHistoryItem[64]
            };
            for (int i = 0; i < 10; i++)
            {
                msg.History[i] = new InputHistoryItem
                {
                    Tick = currentTick + 1 + (uint)i,
                    RenderTick = futureTick, // Malicious future tick
                    Payload = new ArraySegment<byte>(new byte[4])
                };
            }

            _client.SendMessage(0, MessageType.Input, msg, SendMode.Reliable);
            _client.PlaybackTick(); // Flush client output buffer to transport

            // Process message on server (loop to clear jitter buffer)
            for (int i = 0; i < 5; i++)
            {
                _server.PlaybackTick();
            }

            // The exact output should be clamped to the server's executing tick
            Assert.LessOrEqual(NetShiftServer.RenderTick, _server.Tick.CurrentTick, "Server accepted a RenderTick from the future!");
        }

        [Test]
        public void LagCompensation_ClampsPastRenderTick_BeyondLeniency()
        {
            AuthenticateClient();
            
            uint currentTick = _server.Tick.CurrentTick;
            
            // Expected timeline with MemoryTransport (0 RTT) is currentTick.
            // Max leniency is 20 ticks. So oldest dynamic is currentTick - 20.
            float pastTick = currentTick - 50f; 

            var msg = new InputBatchMessage
            {
                SubTickOffset = 0f,
                LastSnapshotTick = currentTick,
                HistoryCount = 10,
                History = new InputHistoryItem[64]
            };
            for (int i = 0; i < 10; i++)
            {
                msg.History[i] = new InputHistoryItem
                {
                    Tick = currentTick + 1 + (uint)i,
                    RenderTick = pastTick, // Malicious deep past tick
                    Payload = new ArraySegment<byte>(new byte[4])
                };
            }

            _client.SendMessage(0, MessageType.Input, msg, SendMode.Reliable);
            _client.PlaybackTick(); // Flush client output buffer to transport

            for (int i = 0; i < 5; i++)
            {
                _server.PlaybackTick();
            } 

            float oldestAllowed = currentTick - 20f;
            Assert.GreaterOrEqual(NetShiftServer.RenderTick, oldestAllowed, "Server accepted a RenderTick older than the secure leniency bounds (Lag Switch exploit allowed)!");
        }

        [Test]
        public void LagCompensation_AcceptsValidRenderTick()
        {
            AuthenticateClient();
            
            uint currentTick = _server.Tick.CurrentTick;
            float validTick = currentTick - 10f; // Within 20 tick leniency

            var msg = new InputBatchMessage
            {
                SubTickOffset = 0f,
                LastSnapshotTick = currentTick,
                HistoryCount = 10,
                History = new InputHistoryItem[64]
            };
            for (int i = 0; i < 10; i++)
            {
                msg.History[i] = new InputHistoryItem
                {
                    Tick = currentTick + 1 + (uint)i,
                    RenderTick = validTick, 
                    Payload = new ArraySegment<byte>(new byte[4])
                };
            }

            _client.SendMessage(0, MessageType.Input, msg, SendMode.Reliable);
            _client.PlaybackTick(); // Flush client output buffer to transport

            for (int i = 0; i < 5; i++)
            {
                _server.PlaybackTick();
            } 

            Assert.AreEqual(validTick, NetShiftServer.RenderTick, "Server rejected a perfectly valid and expected RenderTick!");
        }

        /// <summary>
        /// The rewind arithmetic now lives in a closed-source core, so the managed side publishes
        /// what the core decided and why. This asserts that surface is fed by the real resolution
        /// and not left at its zeroed default: the same deep-past claim
        /// <see cref="LagCompensation_ClampsPastRenderTick_BeyondLeniency"/> makes must show up as
        /// a counted floor binding, describing the tick the server actually rewound to.
        ///
        /// Without this, NetShiftServer.LastRewindResolution and FloorBoundRewindCount are exactly
        /// the shape this codebase keeps producing - a documented diagnostic wired to nothing, that
        /// reports a plausible zero forever.
        /// </summary>
        [Test]
        public void RewindDiagnostics_ReportAndCountTheFloorBinding_WhenAClaimIsClamped()
        {
            AuthenticateClient();

            uint currentTick = _server.Tick.CurrentTick;
            float pastTick = currentTick - 50f;

            var msg = new InputBatchMessage
            {
                SubTickOffset = 0f,
                LastSnapshotTick = currentTick,
                HistoryCount = 10,
                History = new InputHistoryItem[64]
            };
            for (int i = 0; i < 10; i++)
            {
                msg.History[i] = new InputHistoryItem
                {
                    Tick = currentTick + 1 + (uint)i,
                    RenderTick = pastTick,
                    Payload = new ArraySegment<byte>(new byte[4])
                };
            }

            _client.SendMessage(0, MessageType.Input, msg, SendMode.Reliable);
            _client.PlaybackTick();

            for (int i = 0; i < 5; i++)
            {
                _server.PlaybackTick();
            }

            var r = _server.LastRewindResolution;

            Assert.Greater(_server.FloorBoundRewindCount, 0u,
                "A claim 50 ticks past the leniency was clamped, but FloorBoundRewindCount counted nothing - " +
                "the flag the anti-lag-switch bound is observed through is not reaching the managed side.");
            Assert.IsTrue(r.FloorBound,
                $"The resolution reports flags 0x{r.Flags:X}, without REWIND_FLAG_FLOOR_BOUND, for a claim " +
                "the server demonstrably refused.");
            Assert.AreEqual(NetShiftServer.RenderTick, r.RenderTick,
                "LastRewindResolution describes a different tick than the one the server rewound to.");
            Assert.AreEqual(r.FloorTick, r.RenderTick, 0.001f,
                "A floor-bound claim must resolve TO the floor; the two disagree, so FloorTick is not the " +
                "bound that was actually applied.");

            // MemoryTransport reports 0 RTT, so the RTT term of the floor vanishes and the floor sits
            // exactly the leniency behind the tick that resolved it - which makes the depth a number
            // this test can derive independently rather than read back off the struct under test.
            // Not asserted against Tick.CurrentTick: the tick advances after OnTick, so by the time
            // this reads it, it is one step past the tick the resolution was made at.
            float expectedDepthTicks = _server.ServerConfig.LagCompensationLeniencySeconds / Time.fixedDeltaTime;
            Assert.AreEqual(expectedDepthTicks, r.RewindTicks, 0.01f,
                "At 0 RTT a claim clamped to the floor must land exactly LagCompensationLeniencySeconds " +
                "behind the executing tick. A mismatch means the core is not converting the leniency at " +
                "this server's real tick duration - which is the whole reason that value is in seconds.");
        }

        /// <summary>
        /// The other half: a counter that only ever increments proves nothing about the bound. A
        /// claim well inside the leniency must leave the floor count at zero, so a non-zero reading
        /// on a live server means something rather than meaning "the server is running."
        /// </summary>
        [Test]
        public void RewindDiagnostics_CountNoFloorBinding_WhenTheClaimIsHonest()
        {
            AuthenticateClient();

            uint currentTick = _server.Tick.CurrentTick;
            float validTick = currentTick - 10f;

            var msg = new InputBatchMessage
            {
                SubTickOffset = 0f,
                LastSnapshotTick = currentTick,
                HistoryCount = 10,
                History = new InputHistoryItem[64]
            };
            for (int i = 0; i < 10; i++)
            {
                msg.History[i] = new InputHistoryItem
                {
                    Tick = currentTick + 1 + (uint)i,
                    RenderTick = validTick,
                    Payload = new ArraySegment<byte>(new byte[4])
                };
            }

            _client.SendMessage(0, MessageType.Input, msg, SendMode.Reliable);
            _client.PlaybackTick();

            for (int i = 0; i < 5; i++)
            {
                _server.PlaybackTick();
            }

            Assert.AreEqual(validTick, _server.LastRewindResolution.RenderTick,
                "An honest claim was moved; the diagnostics are describing a clamp that should not have fired.");
            Assert.IsFalse(_server.LastRewindResolution.FloorBound,
                "REWIND_FLAG_FLOOR_BOUND is set for a claim inside the leniency.");
            Assert.AreEqual(0u, _server.FloorBoundRewindCount,
                "FloorBoundRewindCount is non-zero across a session in which no claim was ever refused - " +
                "it is counting resolutions, not bindings, and would read the same on an honest server.");
        }

        [Test]
        public void Fuzz_LagCompensation_RenderTick_WithstandsGarbageFloats()
        {
            AuthenticateClient();

            uint currentTick = _server.Tick.CurrentTick;

            float[] fuzzValues = new float[]
            {
                float.NaN,
                float.PositiveInfinity,
                float.NegativeInfinity,
                float.MaxValue,
                float.MinValue,
                0f,
                -1000f,
                10000000000f
            };

            for (int i = 0; i < fuzzValues.Length; i++)
            {
                float fuzzedRenderTick = fuzzValues[i];

                var msg = new InputBatchMessage
                {
                    SubTickOffset = 0f,
                    LastSnapshotTick = currentTick,
                    HistoryCount = 10,
                    History = new InputHistoryItem[64]
                };
                for (int j = 0; j < 10; j++)
                {
                    msg.History[j] = new InputHistoryItem
                    {
                        Tick = currentTick + 1 + (uint)(i * 10) + (uint)j,
                        RenderTick = fuzzedRenderTick,
                        Payload = new ArraySegment<byte>(new byte[4])
                    };
                }

                Assert.DoesNotThrow(() =>
                {
                    _client.SendMessage(0, MessageType.Input, msg, SendMode.Reliable);
                    _client.PlaybackTick(); // Flush client output buffer to transport

                    for (int j = 0; j < 5; j++)
                    {
                        _server.PlaybackTick();
                    }

                }, $"Server crashed when processing fuzzed RenderTick: {fuzzedRenderTick}");

                // Assert it never evaluates to NaN or Infinity on the server
                Assert.IsFalse(float.IsNaN(NetShiftServer.RenderTick), "Server allowed CurrentExecutingRenderTick to become NaN!");
                Assert.IsFalse(float.IsInfinity(NetShiftServer.RenderTick), "Server allowed CurrentExecutingRenderTick to become Infinity!");
            }
        }

        [Test]
        public void ForgedPong_WithoutOutstandingPing_DoesNotAffectPeerRoundTripTime()
        {
            // Historical context: this was a regression test for a ping-forgery
            // lag-switch exploit, where a forged Pong (no matching outstanding Ping)
            // could inflate peer.RoundTripTime and widen the anti-lag-switch rewind
            // window. RttMonitor's Sequence-matching closed that hole at the ping/pong
            // layer. Since then, peer.RoundTripTime has been consolidated onto a single
            // writer (NetShiftServer.SampleRoundTripTimes, sourced from
            // Transport.GetRoundTripTime) - it no longer reads from ping/pong at all, so
            // this now verifies the exploit is structurally impossible: a forged Pong has
            // no path to reach peer.RoundTripTime whatsoever, regardless of RttMonitor's
            // own handling of it.
            _serverTransport.SimulatedRoundTripTime = 0.042f;
            AuthenticateClient();

            var serverPeer = _server.Connections.GetByConnectionId(1);
            Assert.IsNotNull(serverPeer, "Expected connection 1 to be the authenticated test client on the server.");
            Assert.AreEqual(0.042f, serverPeer.RoundTripTime, 0.0001f, "peer.RoundTripTime should track the transport's reported RTT.");

            // Forge a Pong with a sequence number the server never issued - no real Ping
            // round trip occurred for it.
            var forgedPong = new PongMessage { Sequence = 999999 };
            _client.SendMessage(0, MessageType.Pong, forgedPong, SendMode.Unreliable);
            _client.PlaybackTick(); // Flush client output buffer to transport

            for (int i = 0; i < 5; i++)
            {
                _server.PlaybackTick();
            }

            Assert.AreEqual(0.042f, serverPeer.RoundTripTime, 0.0001f,
                "A forged Pong must not change peer.RoundTripTime - it is sourced solely from the transport now, not from ping/pong.");
        }
    }
}
