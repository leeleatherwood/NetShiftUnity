using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;
using System.Collections.Generic;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    [TestFixture]
    public class NetShiftClientTests
    {
        private class MockTransport : ITransport
        {
            public void StartServer() {}
            public void ConnectClient() {}
            public void Shutdown() {}
            public bool IsActive => false;
            public void Poll(List<TransportEvent> events) {}
            public void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
            {
                Send(connectionId, new ArraySegment<byte>(ownedBuffer, 0, length), mode);
                System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
            }

            public void Send(uint connectionId, ArraySegment<byte> data, SendMode mode) {}
            public void Broadcast(ArraySegment<byte> data, SendMode mode) {}
            public void Disconnect(uint connectionId) {}
            public float GetRoundTripTime(uint connectionId) => 0f;
            public float GetPacketLoss(uint connectionId) => 0f;
            public AssertedIdentity? GetAssertedIdentity(uint connectionId) => null;
            public void SetConnectionToken(uint connectionId, object token) {}
            public object GetConnectionToken(uint connectionId) => null;
            public string TransportName => "MockTransport";
            public void Dispose() {}
        }

        [Test]
        public void NetShiftClient_CanBeCreated()
        {
            var go = new GameObject();
            var client = go.AddComponent<NetShiftClient>();
            Assert.IsNotNull(client);
            GameObject.DestroyImmediate(go);
        }

        /// <summary>
        /// Arriving at a new authority releases the old connection, and a transport such as
        /// UnityRelayTransport reports that close back. It must not read as losing the new authority.
        /// </summary>
        [Test]
        public void HandoffComplete_ClosingTheOldConnection_DoesNotEndTheSession()
        {
            const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var arrive = typeof(NetShiftClient).GetMethod("CompleteHandoffArrival", Private);
            var disconnected = typeof(NetShiftClient).GetMethod("OnPeerDisconnected", Private);
            Assert.IsNotNull(arrive);
            Assert.IsNotNull(disconnected);

            var go = new GameObject();
            try
            {
                var client = go.AddComponent<NetShiftClient>();
                client.Initialize(new MockTransport(), new NetShiftClientConfig());
                int losses = 0;
                client.OnDisconnected += _ => losses++;

                const uint OldAuthority = 0u, NewAuthority = 1u << 24;
                typeof(HandoffCoordinator).GetProperty("State").SetValue(client.Handoff, HandoffState.Connecting);
                arrive.Invoke(client, new object[] { NewAuthority });
                Assert.AreEqual(NewAuthority, client.ServerConnectionId);
                Assert.AreEqual(HandoffState.Complete, client.Handoff.State);

                disconnected.Invoke(client, new object[] { OldAuthority });
                Assert.AreEqual(0, losses, "Releasing the old authority was reported as losing the session.");

                disconnected.Invoke(client, new object[] { NewAuthority });
                Assert.AreEqual(1, losses, "Losing the current authority must still end the session.");
            }
            finally
            {
                GameObject.DestroyImmediate(go);
            }
        }

        [Test]
        public void RouteAll_ContainsHandlerExceptions()
        {
            var router = new MessageRouter();
            
            bool exceptionLogged = false;
            router.OnHandlerException += (msgType, ex) =>
            {
                exceptionLogged = true;
                Assert.AreEqual(MessageType.StateSnapshot, msgType);
                Assert.IsInstanceOf<InvalidOperationException>(ex);
            };

            bool secondHandlerFired = false;
            router.Register(MessageType.StateSnapshot, (sender, connId, payload, tick, ack) =>
            {
                throw new InvalidOperationException("Simulated handler crash");
            });

            router.Register(MessageType.Input, (sender, connId, payload, tick, ack) =>
            {
                secondHandlerFired = true;
            });

            // The bundle is written as LITERAL BYTES, not through the wire writer, and that is
            // deliberate: a router test that builds its input with the encoder it is exercising
            // agrees with itself no matter what the encoding does. These are the format - a 12-byte
            // little-endian envelope (frame, ack, authority generation), then varint(type)
            // varint(length) payload per sub-message, with both message ids below 128 and so one
            // byte each.
            byte[] packetBuffer = new byte[]
            {
                100, 0, 0, 0,                                   // frame      = 100
                0, 0, 0, 0,                                     // ack        = 0
                0, 0, 0, 0,                                     // generation = 0
                (byte)MessageType.StateSnapshot, 4, 0, 0, 0, 0, // type 65, len 4, payload
                (byte)MessageType.Input,         4, 0, 0, 0, 0, // type 64, len 4, payload
            };
            int offset = packetBuffer.Length;

            Assert.DoesNotThrow(() =>
            {
                int routed = router.RouteAll(null, 1, new ArraySegment<byte>(packetBuffer, 0, offset));
                Assert.AreEqual(2, routed, "Should route both messages in the bundle even if one throws");
            }, "Exception escaped message boundary and crashed the tick loop!");

            Assert.IsTrue(exceptionLogged, "Exception should have been caught and triggered OnHandlerException");
            Assert.IsTrue(secondHandlerFired, "Subsequent messages in packet bundle should still be processed");
        }

        [Test]
        public void MultiInstance_ClientsDoNotInterfere()
        {
            // Control is decided by NetShiftEntity.IsController, which compares the entity's
            // ControllerId against its own Peer's ClientConfig.PlayerId - the persistent account id.
            // It has nothing to do with LocalConnectionId, the per-session transport connection id
            // this test used to reflect onto. PlayerId must also be set before Initialize, which
            // assigns a random non-zero one to any config still holding 0.
            const ulong Player1 = 42UL;
            const ulong Player2 = 99UL;

            var go1 = new GameObject("Client1");
            var client1 = go1.AddComponent<NetShiftClient>();
            client1.Initialize(new MockTransport(), new NetShiftClientConfig { PlayerId = Player1 });

            var go2 = new GameObject("Client2");
            var client2 = go2.AddComponent<NetShiftClient>();
            client2.Initialize(new MockTransport(), new NetShiftClientConfig { PlayerId = Player2 });

            var entity1Go = new GameObject("Entity1");
            var identity1 = entity1Go.AddComponent<NetShiftEntity>();
            identity1.ClientInitialize(client1, 1, Player1);

            var entity2Go = new GameObject("Entity2");
            var identity2 = entity2Go.AddComponent<NetShiftEntity>();
            identity2.ClientInitialize(client2, 2, Player2);

            Assert.AreEqual(client1, identity1.Peer);
            Assert.AreEqual(client2, identity2.Peer);
            Assert.IsTrue(identity1.IsController, "Identity 1 should be controlled by Client 1");
            Assert.IsTrue(identity2.IsController, "Identity 2 should be controlled by Client 2");

            // The point of the test: with two clients live in one process, neither claims the
            // other's entity. NetShiftClient.Instance is a static that the second Initialize
            // overwrites, so anything resolving its peer through that static rather than through
            // NetShiftEntity.Peer would light up here.
            var strayGo = new GameObject("EntityOwnedByPlayer2ButHeldByClient1");
            var stray = strayGo.AddComponent<NetShiftEntity>();
            stray.ClientInitialize(client1, 3, Player2);
            Assert.IsFalse(stray.IsController,
                "Client 1 must not claim control of an entity whose controller is Player 2.");

            // Registries are per-peer too: client2 never sees an entity registered against client1.
            Assert.IsTrue(client1.NetShiftEntities.Exists(1), "Entity 1 should be registered on Client 1.");
            Assert.IsFalse(client2.NetShiftEntities.Exists(1), "Entity 1 must not leak into Client 2's registry.");
            Assert.IsTrue(client2.NetShiftEntities.Exists(2), "Entity 2 should be registered on Client 2.");
            Assert.IsFalse(client1.NetShiftEntities.Exists(2), "Entity 2 must not leak into Client 1's registry.");

            // Teardown is per-peer as well. NetShiftEntity.OnDestroy only cleans up for a peer that
            // is actually running, which is why this needs the connect step and why the registry
            // assertions above - which pass either way - did not cover it. Entities go first, while
            // both clients are still live, so the destroy path runs against a real peer.
            client1.ConnectToServer();
            client2.ConnectToServer();
            Assert.AreEqual(client2, NetShiftClient.Instance,
                "Test premise: the last client to initialize owns the static singleton.");

            GameObject.DestroyImmediate(entity1Go);
            Assert.IsFalse(client1.NetShiftEntities.Exists(1),
                "Destroying Entity 1 must unregister it from its own peer, not from NetShiftClient.Instance.");
            Assert.IsTrue(client2.NetShiftEntities.Exists(2),
                "Destroying Entity 1 must leave Client 2's registry untouched.");

            GameObject.DestroyImmediate(entity2Go);
            GameObject.DestroyImmediate(strayGo);
            GameObject.DestroyImmediate(go2);
            GameObject.DestroyImmediate(go1);
        }

        [Test]
        public void RegisterBatch_PerformsSingleRebuild()
        {
            var registry = new NetShiftEntityRegistry(0);

            var go1 = new GameObject("Entity1");
            var id1 = go1.AddComponent<NetShiftEntity>();
            typeof(NetShiftEntity)
                .GetProperty("NetShiftEntityId", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .SetValue(id1, 101U);

            var go2 = new GameObject("Entity2");
            var id2 = go2.AddComponent<NetShiftEntity>();
            typeof(NetShiftEntity)
                .GetProperty("NetShiftEntityId", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .SetValue(id2, 102U);

            registry.Register(id1);
            registry.Register(id2);

            var dirtyField = typeof(NetShiftEntityRegistry)
                .GetField("_isDirty", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

            Assert.IsTrue((bool)dirtyField.GetValue(registry), "Registry should be dirty after registrations before access");

            // Accessing Transforms property should trigger lazy rebuild via reflection
            var transformsProp = typeof(NetShiftEntityRegistry)
                .GetProperty("Transforms", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var transforms = (UnityEngine.Jobs.TransformAccessArray)transformsProp.GetValue(registry);
            Assert.AreEqual(2, transforms.length, "Transforms array should contain both registered entities");
            Assert.IsFalse((bool)dirtyField.GetValue(registry), "Registry should be clean after property access");

            registry.Dispose();
            GameObject.DestroyImmediate(go1);
            GameObject.DestroyImmediate(go2);
        }
    }
}
