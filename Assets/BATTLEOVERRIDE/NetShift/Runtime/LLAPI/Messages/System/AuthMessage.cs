// [NetShift LLAPI]
using System;
using System.Runtime.InteropServices;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages.System
{
    /// <summary>
    /// The payload sent by a client or shard immediately after connection to establish or resume a session.
    /// Designed with forward-thinking: strictly unmanaged and easily serializable.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct AuthMessage : INetSerializable
    {
        public AuthRole Role;
        public ulong PlayerId;
        public Guid SessionToken;

        // Forward thinking fields for version matching or auth verification
        public uint ClientVersion;

        /// <summary>
        /// Hash over every prefab id-to-name pair this peer knows about, from
        /// <c>INetShiftPrefabRegistry.ManifestHash</c>. The server compares it against its own and
        /// refuses the connection on a mismatch.
        ///
        /// ClientVersion already catches a build compiled against a different wire format; this
        /// catches the build that shares the wire format but disagrees about what the ids on that
        /// wire MEAN. Without it, a client whose prefab database is out of date spawns the wrong
        /// prefab at the right position and reports nothing - the failure this field exists to
        /// convert into a refused connection with a readable reason.
        ///
        /// 0 means "no prefab database", which the server reads as nothing to validate.
        /// </summary>
        public uint PrefabManifestHash;

        // HMACSHA256(ShardSecret, nonce ++ PlayerId) proving possession of ShardSecret
        // and binding this response to the specific single-use nonce the server issued
        // via ShardChallengeMessage - see ShardAuthUtility.ComputeMac. Only populated for
        // Role == AuthRole.Shard; regular clients leave this null and keep using
        // SessionToken for their own (unrelated) reconnection flow.
        public byte[] Mac;

        // HMACSHA256(NetShiftServerConfig.ServerPassword, nonce ++ PlayerId), same shape and same
        // nonce as Mac above - only populated when the server issued a challenge because a password
        // is configured. Never the password itself on the wire; see ShardAuthUtility.ComputeMac.
        public byte[] PasswordProof;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put((byte)Role);
            writer.Put(PlayerId);
            writer.Put(SessionToken.ToString());
            writer.Put(ClientVersion);
            writer.Put(PrefabManifestHash);
            writer.Put(Mac != null);
            if (Mac != null)
            {
                writer.Put(Mac);
            }
            writer.Put(PasswordProof != null);
            if (PasswordProof != null)
            {
                writer.Put(PasswordProof);
            }
        }

        public void Deserialize(NetDataReader reader)
        {
            Role = (AuthRole)reader.GetByte();
            PlayerId = reader.GetULong();
            Guid.TryParse(reader.GetString(), out SessionToken);
            ClientVersion = reader.GetUInt();
            PrefabManifestHash = reader.GetUInt();
            if (reader.GetBool())
            {
                Mac = new byte[ShardAuthUtility.MacLength];
                reader.GetBytes(Mac, ShardAuthUtility.MacLength);
            }
            else
            {
                Mac = null;
            }
            if (reader.GetBool())
            {
                PasswordProof = new byte[ShardAuthUtility.MacLength];
                reader.GetBytes(PasswordProof, ShardAuthUtility.MacLength);
            }
            else
            {
                PasswordProof = null;
            }
        }
    }
}
