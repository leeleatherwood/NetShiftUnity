// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages.System
{
    /// <summary>
    /// Authority -> peer: "you are in the succession; warm up."
    /// </summary>
    /// <remarks>
    /// Designation is <b>not</b> readiness, and the gap between them is why
    /// <see cref="SuccessionReadyMessage"/> exists as a separate acknowledgement. A designated peer
    /// still has to populate a dormant context from the state stream, and on Unity Relay it has to
    /// request its own cloud allocation — an async authenticated call. An authority that promoted
    /// into a peer that had been *told* it was next but had not finished warming would produce
    /// exactly the visible break the whole feature exists to remove.
    /// </remarks>
    public struct SuccessionDesignateMessage : INetSerializable
    {
        /// <summary>Position in the succession, 0 being the first to promote.</summary>
        public int Rank;

        /// <summary>The generation the designating authority is currently serving at.</summary>
        public uint AuthorityGeneration;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Rank);
            writer.Put(AuthorityGeneration);
        }

        public void Deserialize(NetDataReader reader)
        {
            Rank = reader.GetInt();
            AuthorityGeneration = reader.GetUInt();
        }
    }

    /// <summary>
    /// Successor -> authority: "I am warm, and this is how clients should dial me."
    /// </summary>
    /// <remarks>
    /// The credential travels in this direction because only the successor knows it: a relay join
    /// code names an allocation the successor itself requested, and a Steam identity is its own
    /// SteamID. An authority cannot mint either on a successor's behalf, which is why designation
    /// cannot simply carry the endpoint outbound.
    /// </remarks>
    public struct SuccessionReadyMessage : INetSerializable
    {
        public ulong PeerId;
        public HandoffCredential Credential;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(PeerId);
            Credential.Serialize(writer);
        }

        public void Deserialize(NetDataReader reader)
        {
            PeerId = reader.GetULong();
            Credential = default;
            Credential.Deserialize(reader);
        }
    }

    /// <summary>One entry of the ordered succession, as fanned out to clients.</summary>
    public struct SuccessionEntry : INetSerializable
    {
        public ulong PeerId;
        public HandoffCredential Credential;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(PeerId);
            Credential.Serialize(writer);
        }

        public void Deserialize(NetDataReader reader)
        {
            PeerId = reader.GetULong();
            Credential = default;
            Credential.Deserialize(reader);
        }
    }

    /// <summary>
    /// Authority -> every client: the ordered, ready succession with dial information.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Fanned out <b>ahead of any failure</b>, which is the load-bearing part. When a host dies it
    /// cannot issue handoffs, and the promoting peer cannot dial out either: over Unity Relay the
    /// host is the party being connected *to* (clients join an allocation; it has no route to a
    /// client), and on direct UDP the clients sit behind NAT. Clients dial the new authority, so
    /// they must already hold this.
    /// </para>
    /// <para>
    /// Clients hold the <b>whole ordered list</b>, not just the next entry. With only the next
    /// entry, a client that survived one promotion would have nowhere to go when the new authority
    /// also died, until that authority fanned out a replacement — and that distribution round-trip
    /// is precisely what cannot be relied on during a failure. With the list, each client walks its
    /// own copy and a chain of depth N survives N-1 consecutive failures with no distribution step.
    /// </para>
    /// </remarks>
    public struct SuccessionListMessage : INetSerializable
    {
        /// <summary>The generation the sending authority is serving at.</summary>
        public uint AuthorityGeneration;

        /// <summary>Highest priority first. May be empty, which means "no warm successor exists".</summary>
        public SuccessionEntry[] Entries;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(AuthorityGeneration);
            var entries = Entries ?? global::System.Array.Empty<SuccessionEntry>();
            writer.Put(entries.Length);
            for (int i = 0; i < entries.Length; i++) entries[i].Serialize(writer);
        }

        public void Deserialize(NetDataReader reader)
        {
            AuthorityGeneration = reader.GetUInt();
            int count = reader.GetInt();
            // A hostile or corrupt count must not allocate arbitrarily. The succession cannot
            // meaningfully be larger than a session's peer count; this ceiling is far above any
            // real one and exists only to bound the allocation.
            if (count < 0 || count > 1024)
            {
                Entries = global::System.Array.Empty<SuccessionEntry>();
                return;
            }
            Entries = new SuccessionEntry[count];
            for (int i = 0; i < count; i++)
            {
                Entries[i] = default;
                Entries[i].Deserialize(reader);
            }
        }
    }

    /// <summary>
    /// Authority -> peer: "go to this entry now."
    /// </summary>
    /// <remarks>
    /// The <b>graceful</b> trigger — an authority that is leaving voluntarily and is still alive to
    /// say so. The death trigger needs no message at all: the client detects the loss and walks its
    /// own pre-held <see cref="SuccessionListMessage"/>. Both end in the same overlap-window
    /// mechanism; only the trigger differs.
    /// </remarks>
    public struct HandoffMessage : INetSerializable
    {
        /// <summary>The peer to move to.</summary>
        public ulong TargetPeerId;

        /// <summary>How to dial it.</summary>
        public HandoffCredential Credential;

        /// <summary>
        /// The generation the target will serve at once it promotes. A client that later sees
        /// traffic older than this knows it is from the superseded authority.
        /// </summary>
        public uint TargetGeneration;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(TargetPeerId);
            Credential.Serialize(writer);
            writer.Put(TargetGeneration);
        }

        public void Deserialize(NetDataReader reader)
        {
            TargetPeerId = reader.GetULong();
            Credential = default;
            Credential.Deserialize(reader);
            TargetGeneration = reader.GetUInt();
        }
    }
}
