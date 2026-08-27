// [NetShift LLAPI]
using System.Runtime.InteropServices;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages.System
{
    /// <summary>
    /// Sent by the server to a newly-connected peer that might authenticate as a shard,
    /// carrying a single-use random nonce. A shard responds with an AuthMessage whose Mac
    /// is HMACSHA256(ShardSecret, Nonce ++ PlayerId) - see ShardAuthUtility.ComputeMac.
    /// Regular game clients receive this too but simply have no handler registered for
    /// MessageType.ShardChallenge, so it is silently ignored.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ShardChallengeMessage : INetSerializable
    {
        public byte[] Nonce;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Nonce);
        }

        public void Deserialize(NetDataReader reader)
        {
            Nonce = new byte[ShardAuthUtility.NonceLength];
            reader.GetBytes(Nonce, ShardAuthUtility.NonceLength);
        }
    }
}
