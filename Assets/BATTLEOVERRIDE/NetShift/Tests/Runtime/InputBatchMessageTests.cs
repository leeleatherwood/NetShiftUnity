using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using System;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    [TestFixture]
    public class InputBatchMessageTests
    {
        [Test]
        public void Deserialize_WhenHistoryCountExceedsLimit_ClampsToLimitAndDoesNotThrow()
        {
            var writer = new NetDataWriter();
            writer.Put(0.5f); // SubTickOffset
            writer.Put(100u); // LastSnapshotTick
            writer.Put((ushort)100); // HistoryCount (maliciously high)
            
            for (int i = 0; i < 100; i++)
            {
                writer.Put((uint)(100 + i)); // Tick
                writer.Put(0.5f); // RenderTick
                writer.Put(0); // Payload length
            }

            var reader = new NetDataReader(writer.Data);
            var msg = new InputBatchMessage();
            
            Assert.DoesNotThrow(() => msg.Deserialize(reader), "Deserialization should handle over-limit HistoryCount safely.");
            Assert.AreEqual(64, msg.HistoryCount, "HistoryCount should be clamped to 64.");
        }

        [Test]
        public void Deserialize_WhenPayloadLengthIsNegative_AbortsParsing()
        {
            var writer = new NetDataWriter();
            writer.Put(0.5f);
            writer.Put(100u);
            writer.Put((ushort)2);
            
            // Item 0: Valid
            writer.Put(100u);
            writer.Put(0.5f);
            writer.Put(0);
            
            // Item 1: Malicious length
            writer.Put(101u);
            writer.Put(0.5f);
            writer.Put(-10); // Negative length
            
            var reader = new NetDataReader(writer.Data);
            var msg = new InputBatchMessage();
            
            Assert.DoesNotThrow(() => msg.Deserialize(reader), "Deserialization should abort cleanly on negative payload lengths.");
            Assert.AreEqual(1, msg.HistoryCount, "HistoryCount should be trimmed to valid items.");
        }
        
        [Test]
        public void Deserialize_WhenPayloadLengthExceedsAvailableBytes_AbortsParsing()
        {
            var writer = new NetDataWriter();
            writer.Put(0.5f);
            writer.Put(100u);
            writer.Put((ushort)2);
            
            // Item 0: Valid
            writer.Put(100u);
            writer.Put(0.5f);
            writer.Put(0);
            
            // Item 1: Exceeds available bytes
            writer.Put(101u);
            writer.Put(0.5f);
            writer.Put(9999); // Length > available bytes
            
            var reader = new NetDataReader(writer.Data);
            var msg = new InputBatchMessage();
            
            Assert.DoesNotThrow(() => msg.Deserialize(reader), "Deserialization should abort cleanly on oversized payload lengths.");
            Assert.AreEqual(1, msg.HistoryCount, "HistoryCount should be trimmed to valid items.");
        }

        [Test]
        public void FuzzTest_Deserialize_WithRandomGarbage()
        {
            var rand = new Random(42);
            var msg = new InputBatchMessage();
            byte[] garbage = new byte[1024];
            
            for (int i = 0; i < 1000; i++)
            {
                int len = rand.Next(10, 1024);
                for (int j = 0; j < len; j++)
                {
                    garbage[j] = (byte)rand.Next(0, 256);
                }
                
                var reader = new NetDataReader(garbage, 0, len);
                
                try
                {
                    msg.Deserialize(reader);
                }
                catch (Exception ex)
                {
                    // LiteNetLib may throw parse exceptions (like EndOfStreamException) when trying to read from a short buffer.
                    // This is normal. What we want to ensure is that we DO NOT throw array bounds exceptions.
                    if (ex is IndexOutOfRangeException || ex is ArgumentOutOfRangeException || ex is ArgumentException)
                    {
                        Assert.Fail($"Fuzzing threw an uncontrolled boundary exception: {ex.GetType().Name} - {ex.Message}");
                    }
                }
            }
        }
    }
}
