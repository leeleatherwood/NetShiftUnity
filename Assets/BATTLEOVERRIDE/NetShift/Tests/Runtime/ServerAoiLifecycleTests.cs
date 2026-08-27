using BATTLEOVERRIDE.NetShift.Generated.BATTLEOVERRIDENetShiftTests;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;

using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using Unity.Jobs;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    [TestFixture]
    public class ServerAoiLifecycleTests
    {
        // The SetUp that used to reset the native replication state is gone: the spatial trees
        // and the per-(peer, entity) table are per NATIVE CONTEXT now, and each test's server owns
        // its own, created in NetShiftPeer.Initialize and destroyed in Shutdown. There is nothing
        // left for one test in this fixture to leak into the next.
        [TearDown]
        public void CleanUp()
        {

            var objs = GameObject.FindObjectsByType<GameObject>(FindObjectsSortMode.None);
            foreach (var o in objs)
            {
                if (o != null && (o.name == "Server" || o.name == "Observer" || o.name == "Target"))
                {
                    GameObject.DestroyImmediate(o);
                }
            }
        }


        private class MockTransport : ITransport
        {
            public System.Collections.Generic.List<MessageType> SentTypes = new System.Collections.Generic.List<MessageType>();
            public bool IsActive => true;
            public string TransportName => "Mock";
            public void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
            {
                Send(connectionId, new System.ArraySegment<byte>(ownedBuffer, 0, length), mode);
                System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
            }

            public void Send(uint connectionId, System.ArraySegment<byte> data, SendMode mode)
            {
                if (MessageHeader.TryRead(data.Array, data.Offset, data.Count, out var type, out _, out _, out _))
                {
                    SentTypes.Add(type);
                }
            }
            public void Broadcast(System.ArraySegment<byte> data, SendMode mode)
            {
                if (MessageHeader.TryRead(data.Array, data.Offset, data.Count, out var type, out _, out _, out _))
                {
                    SentTypes.Add(type);
                }
            }
            public void Poll(System.Collections.Generic.List<TransportEvent> events) {}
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

        // Asserts the peer's queued removals rather than sent MessageTypes. Entity removal is
        // carried inside the snapshot as update_type == 2, not as its own message: the snapshot
        // stream is the only thing ordered against entity state, so a reliable despawn racing an
        // unreliable in-flight keyframe would resurrect the entity as a ghost. Those records are
        // written by native code, which means the peer's PendingDespawns queue is the observable
        // managed-side surface.
        //
        // This depends on PostTick() running the broadcaster from PlaybackTick, and on the AOI
        // FFI being available to populate the visible set.
        [Test]
        public void ServerAoiLifecycle_QueuesDespawnWhenEntityLeavesAoi()
        {
            NetShiftStateGenerated.Register();

            var go = new GameObject("Server");
            var server = go.AddComponent<NetShiftServer>();
            var transport = new MockTransport();
            var config = new NetShiftServerConfig();
            config.AoiCloseRange = 10f;
            config.AoiFarRange = 30f;
            server.Initialize(transport, config);
            server.StartServer();

            server.Connections.AddConnection(1, 0);
            server.Connections.Authenticate(1, "1");
            server.Players.TryAuthenticatePlayer(1, new AuthMessage { Role = AuthRole.Client, PlayerId = 1, SessionToken = System.Guid.NewGuid() }, out _);
            var peer = server.Connections.GetByConnectionId(1);
            Assert.IsNotNull(peer);

            // ServerInitialize's second argument is the CONTROLLER id; the entity id is allocated
            // by the registry and handed back on NetShiftEntityId. This test used to pass 100/200
            // and then assert against those same numbers as entity ids, so every assertion targeted
            // entities that did not exist - which is why its "no despawn queued" step passed while
            // the AOI was tracking two entirely different ids.
            var observerGo = new GameObject("Observer");
            var observerIdentity = observerGo.AddComponent<NetShiftEntity>();
            observerIdentity.ServerInitialize(server, 100);
            peer.ObserverEntityIds.Add(observerIdentity.NetShiftEntityId);

            var targetGo = new GameObject("Target");
            targetGo.transform.position = new Vector3(0f, 0f, 5f);
            var targetIdentity = targetGo.AddComponent<NetShiftEntity>();
            targetIdentity.ServerInitialize(server, 200);
            uint targetId = targetIdentity.NetShiftEntityId;

            var behaviour = targetGo.AddComponent<BroadcasterTestBehaviour>();

            // 1. Target is inside AoiCloseRange -> enters visibility, nothing queued for removal.
            server.PlaybackTick();

            // Assert the precondition, not just the absence of a despawn. "No despawn queued" is
            // also true when the AOI never ran or produced an empty set, in which case step 2 can
            // never queue an exit either and both assertions pass/fail for reasons unrelated to
            // despawn handling. Without this the first assertion is vacuous.
            Assert.IsTrue(peer.WasEntityVisible(targetId),
                $"Precondition: target at z=5 is inside AoiCloseRange=10 and must be visible after the " +
                $"first tick. Peer sees {peer.VisibleEntityCount} entities.");

            Assert.IsFalse(peer.HasPendingDespawn(targetId),
                "Target is within AOI range; no despawn should be queued for it.");

            // 2. Move the target well outside AoiFarRange -> exits visibility, removal is queued.
            targetGo.transform.position = new Vector3(0f, 0f, 50f);
            server.PlaybackTick();
            Assert.IsTrue(peer.HasPendingDespawn(targetId),
                "Target left the peer's AOI, so a despawn record should be queued until acknowledged.");

            // Cleanup

            GameObject.DestroyImmediate(observerGo);
            GameObject.DestroyImmediate(targetGo);
            server.Shutdown();
            GameObject.DestroyImmediate(go);
        }
    }
}
