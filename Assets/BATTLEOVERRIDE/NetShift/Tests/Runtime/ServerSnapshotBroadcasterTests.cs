using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.Generated.BATTLEOVERRIDENetShiftTests;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using Unity.Collections;
using System;
using System.Collections.Generic;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class ServerSnapshotBroadcasterTests
    {
        private class MockTransport : ITransport
        {
            public byte[] LastSentData;
            public System.Collections.Generic.List<byte[]> AllSentData = new System.Collections.Generic.List<byte[]>();
            public int SendCount = 0;
            public bool IsActive => true;
            public string TransportName => "Mock";
            public void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
            {
                Send(connectionId, new ArraySegment<byte>(ownedBuffer, 0, length), mode);
                System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
            }

            public void Send(uint connectionId, ArraySegment<byte> data, SendMode mode)
            {
                SendCount++;
                LastSentData = new byte[data.Count];
                if (data.Array != null)
                {
                    Buffer.BlockCopy(data.Array, data.Offset, LastSentData, 0, data.Count);
                }
                AllSentData.Add(LastSentData);
            }
            public void Broadcast(ArraySegment<byte> data, SendMode mode)
            {
                SendCount++;
                LastSentData = new byte[data.Count];
                if (data.Array != null)
                {
                    Buffer.BlockCopy(data.Array, data.Offset, LastSentData, 0, data.Count);
                }
                AllSentData.Add(LastSentData);
            }
            public void Poll(List<TransportEvent> events) {}
            public void StartServer() {}
            public void ConnectClient() {}
            public void Shutdown() {}
            public float GetRoundTripTime(uint connectionId) => 0f;
            public void Disconnect(uint connectionId) {}
            public float GetPacketLoss(uint connectionId) => 0f;
            public AssertedIdentity? GetAssertedIdentity(uint connectionId) => null;
            public void SetConnectionToken(uint connectionId, object token) {}
            public object GetConnectionToken(uint connectionId) => null;
            public void Dispose() {}
        }

        public class BroadcasterTestBehaviour : NetShiftPredictedBehaviour<MockInput, MockStateData>
        {
            public override void ExecuteInput(MockInput input, bool isResimulation) {}
            public override MockStateData CaptureState()
            {
                return new MockStateData
                {
                    Tick = Identity.Peer != null ? Identity.Peer.Tick.CurrentTick : 0,
                    Position = transform.position,
                    Health = 100f
                };
            }
            public override void RestoreState(MockStateData state) {}
        }

        // The per-domain spatial trees and the per-(peer, entity) replication table are per
        // NATIVE CONTEXT now, and each test's server owns one for its lifetime, so there is no
        // shared state left for a stale domain or tick to leak through and nothing to reset.
        [SetUp]
        public void Setup()
        {
            NetShiftStateGenerated.Register();
        }

        [Test]
        public void ServerSnapshotBroadcaster_CanBeCreated()
        {
            var go = new GameObject();
            var server = go.AddComponent<NetShiftServer>();
            var broadcaster = new ServerSnapshotBroadcaster(server);
            Assert.IsNotNull(broadcaster);
            broadcaster.Dispose();
            GameObject.DestroyImmediate(go);
        }

        /// <summary>
        /// AOI backpressure reporting, end to end: the broadcaster must point the native AOI at
        /// <c>_peerDiscardedCounts</c> and turn what comes back into the
        /// <c>netshift_server_aoi_backpressure_truncated_count</c> counter.
        ///
        /// <para>This is the leg the two FFI-level tests cannot cover. They prove the core computes
        /// the number and that the two struct layouts agree about where it lives; only this one
        /// proves the broadcaster actually passes a pointer, because a broadcaster that left
        /// <c>DiscardedOutPtr</c> null would satisfy both of them and still report a permanent
        /// zero — which is exactly the state this change repairs.</para>
        ///
        /// <para>Thirteen entities against a cap of four rather than 1025 against the default 1024:
        /// truncation is a property of exceeding the cap, not of the cap's size, and
        /// <see cref="NetShiftServerConfig.MaxVisibleEntitiesPerPeer"/> is configurable precisely so
        /// this can be demonstrated with thirteen GameObjects instead of a thousand.</para>
        /// </summary>
        [Test]
        public void Broadcast_ReportsAoiBackpressure_WhenTheVisibleCapTruncates()
        {
            const int MaxVisible = 4;
            const int TargetCount = 12;
            const string CounterLabel = "netshift_server_aoi_backpressure_truncated_count";

            var spawned = new List<GameObject>();
            var serverGo = new GameObject("Server");
            var server = serverGo.AddComponent<NetShiftServer>();
            var transport = new MockTransport();
            var config = new NetShiftServerConfig
            {
                MaxVisibleEntitiesPerPeer = MaxVisible,
                // Everything sits inside close range, so far-range LOD throttling cannot mask the
                // truncation: every candidate competes for one of the four slots on equal terms.
                AoiCloseRange = 500f,
                AoiFarRange = 1000f
            };
            server.Initialize(transport, config);
            server.StartServer();

            server.Connections.AddConnection(1, 0);
            server.Connections.Authenticate(1, "1");
            server.Players.TryAuthenticatePlayer(1,
                new AuthMessage { Role = AuthRole.Client, PlayerId = 1, SessionToken = Guid.NewGuid() }, out _);
            var peer = server.Connections.GetByConnectionId(1);
            Assert.IsNotNull(peer);

            var observerGo = new GameObject("Observer");
            spawned.Add(observerGo);
            var observer = observerGo.AddComponent<NetShiftEntity>();
            observer.ServerInitialize(server, 100);
            peer.ObserverEntityIds.Add(observer.NetShiftEntityId);

            for (int i = 0; i < TargetCount; i++)
            {
                var targetGo = new GameObject($"Target{i}");
                targetGo.transform.position = new Vector3(i * 2f, 0f, 0f);
                spawned.Add(targetGo);
                var target = targetGo.AddComponent<NetShiftEntity>();
                target.ServerInitialize(server, (ulong)(200 + i));
            }

            // Its own broadcaster, driven directly with a known tick, so the assertion below is
            // against exactly one broadcast. Going through PlaybackTick would make the accumulated
            // counter depend on how many ticks happened to be due, and an approximate assertion
            // would not distinguish "reported the right number" from "reported something".
            var broadcaster = new ServerSnapshotBroadcaster(server);

            StatShift.Tick();
            double before = StatShift.GetCounter(CounterLabel);

            broadcaster.Broadcast(1);
            StatShift.Tick();
            double after = StatShift.GetCounter(CounterLabel);

            // The vacuity guard, and it has to come first: if the AOI query returned fewer than
            // MaxVisible entities then nothing was truncated, zero really is the right answer, and
            // the assertion below would be measuring nothing. `Assert.Greater(after, before)` alone
            // would fail for that reason without ever saying so.
            Assert.AreEqual(MaxVisible, peer.VisibleEntityCount,
                $"Precondition: {TargetCount + 1} entities all inside AoiCloseRange must fill the cap " +
                $"of {MaxVisible} exactly. If the peer sees fewer, this scenario does not truncate and " +
                $"the backpressure assertion below proves nothing.");

            // The observer is a candidate for its own peer too, hence TargetCount + 1.
            Assert.AreEqual((TargetCount + 1) - MaxVisible, after - before,
                $"One broadcast of {TargetCount + 1} candidates against a cap of {MaxVisible} must " +
                $"report exactly {(TargetCount + 1) - MaxVisible} truncated entities. A delta of 0 " +
                $"means the broadcaster never handed the native AOI a DiscardedOutPtr and is summing " +
                $"its own untouched buffer — the defect this test exists for.");

            broadcaster.Dispose();
            foreach (var spawnedGo in spawned) GameObject.DestroyImmediate(spawnedGo);
            server.Shutdown();
            GameObject.DestroyImmediate(serverGo);
        }

    }
}
