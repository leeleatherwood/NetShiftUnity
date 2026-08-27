using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using System;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class NetShiftClientFuzzTests
    {
        private System.Collections.Generic.List<GameObject> _spawnedGameObjects = new System.Collections.Generic.List<GameObject>();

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

        private GameObject CreateGameObject()
        {
            var go = new GameObject();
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

        private static byte[] GetFuzzedPacket(System.Random random)
        {
            if (random.Next(0, 2) == 0)
            {
                // 1. Fully random garbage
                int len = random.Next(1, 1000);
                byte[] data = new byte[len];
                random.NextBytes(data);
                return data;
            }
            else
            {
                // 2. Valid header with a random payload (attacks structured deserializers)
                MessageType[] types = (MessageType[])Enum.GetValues(typeof(MessageType));
                MessageType selectedType = types[random.Next(0, types.Length)];
                int payloadLen = random.Next(0, 500);
                
                // A WELL-FORMED datagram carrying a garbage payload, which is the point of this
                // branch: it attacks the structured deserializers behind the router rather than the
                // router's own framing walk. It used to be built by writing a header and then
                // block-copying the payload to a FIXED offset, which left a gap whenever the real
                // header was narrower - so the "valid header" case was quietly producing malformed
                // datagrams and testing the same rejection path as the garbage branch above.
                byte[] payloadBytes = new byte[payloadLen];
                random.NextBytes(payloadBytes);

                byte[] scratch = new byte[MessageHeader.HEADER_SIZE + payloadLen];
                int total = MessageHeader.Write(
                    scratch, 0, selectedType,
                    (uint)random.Next(1, 10000), (uint)random.Next(1, 10000),
                    (uint)random.Next(0, 4),
                    new ArraySegment<byte>(payloadBytes));

                byte[] packet = new byte[total];
                Buffer.BlockCopy(scratch, 0, packet, 0, total);
                return packet;
            }
        }

        [Test]
        public void Client_WithstandsRandomGarbageFuzzing_LargePayloads()
        {
            var go = CreateGameObject();
            var client = go.AddComponent<NetShiftClient>();
            
            var (serverTransport, clientTransport) = CreateMemoryTransportPair();
            clientTransport.SetRemote(serverTransport);

            client.Initialize(clientTransport, new NetShiftClientConfig());
            client.ConnectToServer();
            
            client.PlaybackTick(); // Process connection

            int fuzzIterations = 1000; // Capped to keep test quick but effective
            var random = new System.Random(100);

            Assert.DoesNotThrow(() =>
            {
                for (int i = 0; i < fuzzIterations; i++)
                {
                    byte[] packet = GetFuzzedPacket(random);
                    var payload = new ArraySegment<byte>(packet, 0, packet.Length);

                    // Send fuzzed payload to client from server
                    serverTransport.Send(0, payload, SendMode.Reliable);
                    client.PlaybackTick();
                }
            }, "Client threw an exception while processing fuzzed garbage / malformed payload data!");
        }
    }
}
