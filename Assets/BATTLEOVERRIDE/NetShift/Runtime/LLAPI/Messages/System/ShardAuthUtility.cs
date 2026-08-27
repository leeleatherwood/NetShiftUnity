// [NetShift LLAPI]
using System;
using System.Security.Cryptography;
using System.Text;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages.System
{
    /// <summary>
    /// Shared HMAC computation for the shard challenge-response handshake. Used
    /// identically by NetShiftServer (verifying an incoming Mac) and NetShiftShard
    /// (proving possession of ShardSecret) so the two sides can never drift apart.
    /// </summary>
    public static class ShardAuthUtility
    {
        public const int NonceLength = 16;
        public const int MacLength = 32; // HMACSHA256 output length

        /// <summary>
        /// Computes HMACSHA256(shardSecret, nonce ++ playerId). Binding the nonce (fresh,
        /// single-use, server-issued) and the claimed PlayerId into the Mac is what makes
        /// this a genuine challenge-response instead of a static bearer credential: a
        /// captured Mac cannot be replayed against a different nonce or reused to claim a
        /// different PlayerId.
        /// </summary>
        public static byte[] ComputeMac(string shardSecret, byte[] nonce, ulong playerId)
        {
            byte[] keyBytes = Encoding.UTF8.GetBytes(shardSecret ?? string.Empty);
            byte[] message = new byte[nonce.Length + sizeof(ulong)];
            Buffer.BlockCopy(nonce, 0, message, 0, nonce.Length);

            byte[] playerIdBytes = BitConverter.GetBytes(playerId);
            if (!BitConverter.IsLittleEndian) Array.Reverse(playerIdBytes);
            Buffer.BlockCopy(playerIdBytes, 0, message, nonce.Length, playerIdBytes.Length);

            using var hmac = new HMACSHA256(keyBytes);
            return hmac.ComputeHash(message);
        }

        public static byte[] GenerateNonce()
        {
            byte[] nonce = new byte[NonceLength];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(nonce);
            }
            return nonce;
        }
    }
}
