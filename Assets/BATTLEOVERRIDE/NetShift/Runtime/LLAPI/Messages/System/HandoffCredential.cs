// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages.System
{
    /// <summary>
    /// Which transport a <see cref="HandoffCredential"/> addresses, and therefore how to read it.
    /// Mirrors <c>authority::CredentialKind</c> in the core; the numeric values are the wire values
    /// and must not be reordered.
    /// </summary>
    public enum HandoffCredentialKind : byte
    {
        NetcodeToken = 0,
        SteamIdentity = 1,
        RelayJoinCode = 2,
    }

    /// <summary>
    /// Everything a client needs in order to dial one specific authority.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A tagged union rather than a bare token, because "the endpoint" is not one kind of thing.
    /// <c>docs/NetShift_Migration_And_Transfer_Plan.md</c> §1.1 describes the credential as
    /// "already a pure function", pointing at <c>netshift_generate_connect_token</c> — true only on
    /// the netcode.io path. Steam SDR needs no token at all (Steam asserts the identity itself),
    /// and Unity Relay needs a join code naming a cloud allocation, which is not an address.
    /// </para>
    /// <para>
    /// A consequence: the two connections a client holds during a handoff overlap may be different
    /// transport types entirely — migrating from a direct-UDP host to a relay-hosted backup is
    /// legitimate. That is one of the reasons the overlap window runs on the multiplexer rather
    /// than on a second bespoke transport field.
    /// </para>
    /// </remarks>
    public struct HandoffCredential : INetSerializable
    {
        public HandoffCredentialKind Kind;

        /// <summary>Connect token, or join code as UTF-8. Empty for <see cref="HandoffCredentialKind.SteamIdentity"/>.</summary>
        public byte[] Payload;

        /// <summary>SteamID64. Zero for every other kind.</summary>
        public ulong SteamId;

        /// <summary>Steam virtual port. Zero for every other kind.</summary>
        public int VirtualPort;

        /// <summary>
        /// Unix seconds after which this credential is worthless, or 0 for "does not expire".
        /// </summary>
        /// <remarks>
        /// Carried explicitly rather than parsed back out of a netcode token, because the holder
        /// needs to know it without linking renetcode — and because a pre-distributed credential
        /// that silently lapsed mid-session is exactly the failure this field exists to make
        /// visible. The moment it is needed is the moment its issuer may already be gone, so it has
        /// to be replaced ahead of expiry rather than after.
        /// </remarks>
        public ulong ExpiresAtUnix;

        /// <summary>
        /// Structurally usable for its own kind. <b>Not</b> an authenticity check — nothing here
        /// proves the credential came from the current authority. A forged handoff is a
        /// session-stealing attack; what defends against it is the generation fence plus the
        /// authenticated message carrying this, not this method.
        /// </summary>
        public bool IsWellFormed()
        {
            switch (Kind)
            {
                case HandoffCredentialKind.NetcodeToken: return Payload != null && Payload.Length > 0;
                case HandoffCredentialKind.SteamIdentity: return SteamId != 0;
                case HandoffCredentialKind.RelayJoinCode: return Payload != null && Payload.Length > 0;
                default: return false;
            }
        }

        public bool IsExpired(ulong nowUnix) => ExpiresAtUnix != 0 && nowUnix >= ExpiresAtUnix;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put((byte)Kind);
            writer.PutBytesWithLength(Payload ?? global::System.Array.Empty<byte>());
            writer.Put(SteamId);
            writer.Put(VirtualPort);
            writer.Put(ExpiresAtUnix);
        }

        public void Deserialize(NetDataReader reader)
        {
            Kind = (HandoffCredentialKind)reader.GetByte();
            Payload = reader.GetBytesWithLength();
            SteamId = reader.GetULong();
            VirtualPort = reader.GetInt();
            ExpiresAtUnix = reader.GetULong();
        }
    }
}
