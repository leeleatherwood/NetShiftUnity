using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    // The collection / nullable / enum-backing round-trip tests that used to live here covered the
    // reflection auto-serializer, which is deleted. They were tests of that engine's property walk,
    // not of any message the library sends - every message hand-writes INetSerializable, and a type
    // that does not implement it no longer compiles against the serializer at all. What remains is
    // the codec's own contract: symmetry, the fixed-string footprint, and offset handling.
    public class NetShiftSerializerTests
    {
        [Test]
        public void Serializer_EntityDespawnMessage_Symmetry()
        {
            var serializer = new NetShiftMessageSerializer();

            var originalMsg = new EntityDespawnMessage
            {
                EntityId = 42
            };

            var bytes = serializer.Serialize(originalMsg);
            Assert.IsNotNull(bytes);

            var deserializedMsg = serializer.Deserialize<EntityDespawnMessage>(bytes);

            Assert.IsNotNull(deserializedMsg);
            Assert.AreEqual(originalMsg.EntityId, deserializedMsg.EntityId);
        }

        [Test]
        public void Serializer_KickMessage_Symmetry()
        {
            var serializer = new NetShiftMessageSerializer();

            var originalMsg = new KickMessage
            {
                Reason = "Banned by admin"
            };

            var bytes = serializer.Serialize(originalMsg);
            Assert.IsNotNull(bytes);

            var deserializedMsg = serializer.Deserialize<KickMessage>(bytes);

            Assert.IsNotNull(deserializedMsg);
            Assert.AreEqual(originalMsg.Reason, deserializedMsg.Reason);
        }

        public class TestFixedStringMessage : INetSerializable
        {
            public Unity.Collections.FixedString32Bytes Name;

            public void Serialize(NetDataWriter writer)
            {
                writer.Put(Name);
            }

            public void Deserialize(NetDataReader reader)
            {
                Name = reader.GetFixedString32();
            }
        }

        [Test]
        public void Serializer_FixedString32_PadsWithZeroes()
        {
            var serializer = new NetShiftMessageSerializer();

            var msgShort = new TestFixedStringMessage { Name = new Unity.Collections.FixedString32Bytes("Hi") };
            var bytesShort = serializer.Serialize(msgShort);

            var msgLong = new TestFixedStringMessage { Name = new Unity.Collections.FixedString32Bytes("Hello World") };
            var bytesLong = serializer.Serialize(msgLong);

            Assert.AreEqual(32, bytesShort.Length, "Short string did not equal 32 bytes footprint");
            Assert.AreEqual(32, bytesLong.Length, "Long string did not equal 32 bytes footprint");

            // Ensure padding bytes are strictly 0x00
            for (int i = 2 + msgShort.Name.Length; i < 32; i++)
            {
                Assert.AreEqual(0x00, bytesShort[i], $"Padding byte at index {i} was not zero.");
            }

            var deserializedMsg = serializer.Deserialize<TestFixedStringMessage>(bytesShort);
            Assert.AreEqual(msgShort.Name, deserializedMsg.Name);
        }

        [Test]
        public void Serializer_ArraySegment_WithOffset_Symmetry()
        {
            var serializer = new NetShiftMessageSerializer();

            var originalMsg = new KickMessage
            {
                Reason = "Fuzz Testing"
            };

            var bytes = serializer.Serialize(originalMsg);
            Assert.IsNotNull(bytes);

            // Pack bytes into a larger array at an offset
            int offset = 10;
            byte[] largerArray = new byte[bytes.Length + offset + 20];
            System.Array.Copy(bytes, 0, largerArray, offset, bytes.Length);

            var segment = new System.ArraySegment<byte>(largerArray, offset, bytes.Length);
            var deserializedMsg = serializer.Deserialize<KickMessage>(segment);

            Assert.IsNotNull(deserializedMsg);
            Assert.AreEqual(originalMsg.Reason, deserializedMsg.Reason);
        }

        [Test]
        public void Serializer_StructMessage_Symmetry()
        {
            // A struct message round-trips through the same constrained call as a class message.
            // The deleted engine reached structs by boxing them; this asserts the value semantics
            // survive without it.
            var serializer = new NetShiftMessageSerializer();

            var nonce = new byte[LLAPI.Messages.System.ShardAuthUtility.NonceLength];
            for (int i = 0; i < nonce.Length; i++) nonce[i] = (byte)(i * 7 + 1);
            var originalMsg = new LLAPI.Messages.System.ShardChallengeMessage { Nonce = nonce };

            var bytes = serializer.Serialize(originalMsg);
            Assert.IsNotNull(bytes);

            var deserializedMsg = serializer.Deserialize<LLAPI.Messages.System.ShardChallengeMessage>(bytes);

            CollectionAssert.AreEqual(originalMsg.Nonce, deserializedMsg.Nonce);
        }
    }
}
