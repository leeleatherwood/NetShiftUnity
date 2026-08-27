// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    /// <summary>
    /// What a server knows about a peer at the moment it decides whether to admit it.
    /// </summary>
    public readonly struct AdmissionRequest
    {
        /// <summary>The transport connection being decided on.</summary>
        public readonly uint ConnectionId;

        /// <summary>The player id the peer claims. <b>A claim, unless <see cref="AssertedIdentity"/> says otherwise.</b></summary>
        public readonly ulong ClaimedPlayerId;

        /// <summary>
        /// Who the transport itself vouches this peer is, or null if it vouches for nobody.
        /// </summary>
        /// <remarks>
        /// This is the load-bearing field for a server transfer, and the reason no token had to be
        /// added to the wire. A handoff credential names a transport and an identity on it — a Steam
        /// identity, a Relay join code, a netcode token — and the client reaches the destination by
        /// <i>using</i> that credential to build the connection. The transport that honoured it is
        /// therefore the proof that it was honoured, and it already reports that here. A token
        /// carried in <c>AuthMessage</c> would be a second, weaker copy of a fact the connection
        /// already carries: weaker because a modified client can put anything in an AuthMessage,
        /// and cannot forge a Steam session or a Relay allocation.
        /// </remarks>
        public readonly AssertedIdentity? AssertedIdentity;

        /// <summary>True when this peer authenticated as a shard rather than a player.</summary>
        public readonly bool IsShard;

        public AdmissionRequest(uint connectionId, ulong claimedPlayerId, AssertedIdentity? assertedIdentity, bool isShard)
        {
            ConnectionId = connectionId;
            ClaimedPlayerId = claimedPlayerId;
            AssertedIdentity = assertedIdentity;
            IsShard = isShard;
        }
    }

    /// <summary>
    /// The game's decision about whether to accept an incoming peer. <b>Optional.</b>
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the answer to "server-to-server or matchmaker-mediated?", and the answer is
    /// neither — because that is not the library's decision to make.</b> The migration plan asks
    /// for one to be picked and stated. Picking one would mean every game inherits a trust model it
    /// did not choose: server-to-server needs the two servers to trust each other and share a
    /// secret, matchmaker-mediated needs neither to trust the other but requires a third party to
    /// exist. Those are architecture decisions with cost and operational consequences, and a game
    /// with a Steam backend, a game with a custom login service and a game with peer-hosted lobbies
    /// have genuinely different right answers.
    /// </para>
    /// <para>
    /// So the library supplies the mechanism and the game supplies the policy. Both models reduce
    /// to the same shape here: <b>the destination decides whether it recognises this peer.</b> A
    /// server-to-server deployment implements this against a shared secret or a ticket its
    /// counterpart minted; a matchmaker-mediated one against whatever the matchmaker told it to
    /// expect; a peer-hosted lobby against its own player list. None of them needs the library to
    /// have an opinion.
    /// </para>
    /// <para>
    /// <b>Leaving this null means "admit anyone who satisfies the built-in gates", which is the
    /// pre-existing behaviour and is stated here rather than hidden.</b> The built-in gates —
    /// prefab manifest, client version, server password, session token, capacity — are
    /// build-compatibility and capacity checks, not authorization. A server doing transfers with no
    /// authorizer set will accept any peer that can reach it and claim a player id, which is
    /// acceptable for a LAN or a trusted-network deployment and is not acceptable on the open
    /// internet.
    /// </para>
    /// <para>
    /// The library owns two things regardless, because they are not the game's to get right, and
    /// both are enforced whether or not an authorizer is set: a Handoff instruction is only accepted
    /// from the peer currently serving the client (see <c>NetShiftClient.IsCurrentAuthority</c>),
    /// and a prefab manifest mismatch refuses the connection rather than spawning wrong content.
    /// </para>
    /// </remarks>
    public interface INetShiftAdmissionAuthorizer
    {
        /// <summary>
        /// Returns true to admit the peer. On false, <paramref name="reason"/> is sent to the peer
        /// as the kick reason, so it must be safe to disclose.
        /// </summary>
        /// <remarks>
        /// Called synchronously inside the server tick, after the build-compatibility gates and
        /// before the player slot is claimed. It must not block: an implementation that needs to ask
        /// a remote service should pre-populate whatever it needs (a matchmaker pushing expected
        /// arrivals ahead of the handoff is the intended shape) rather than making a call here.
        /// </remarks>
        bool IsAdmitted(in AdmissionRequest request, out string reason);
    }
}
