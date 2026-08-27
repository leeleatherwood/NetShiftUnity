// [NetShift LLAPI]
using System.Collections.Generic;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    /// <summary>
    /// One peer considered for the succession, projected out of a <c>PeerConnection</c>.
    /// </summary>
    /// <remarks>
    /// A flat value type rather than the connection itself, deliberately. It keeps a policy free of
    /// <c>MonoBehaviour</c>, transports and connection state — so a game can unit-test its own
    /// selection heuristic without standing up a server, and so the shipped default can be tested
    /// without Unity at all. It is also the honest interface: selection is a decision about
    /// candidates, not a licence to reach into the server.
    /// </remarks>
    public readonly struct AuthorityCandidate
    {
        /// <summary>The peer's durable PlayerId. Never 0 — that is the unassigned sentinel.</summary>
        public readonly ulong PeerId;

        /// <summary>
        /// EWMA round-trip time in SECONDS, or negative when this peer has never been sampled.
        /// </summary>
        /// <remarks>
        /// Negative is not "very fast", and a policy that sorts ascending without checking will rank
        /// an unmeasured peer above every measured one — see <see cref="DefaultSuccessionPolicy"/>,
        /// which treats it as unknown and ranks it last.
        /// </remarks>
        public readonly float RoundTripTime;

        /// <summary>Tick this peer connected on. Lower means it has been present longer.</summary>
        public readonly uint ConnectedAtTick;

        /// <summary>False for a peer that cannot currently be reached.</summary>
        public readonly bool IsConnected;

        public AuthorityCandidate(ulong peerId, float roundTripTime, uint connectedAtTick, bool isConnected)
        {
            PeerId = peerId;
            RoundTripTime = roundTripTime;
            ConnectedAtTick = connectedAtTick;
            IsConnected = isConnected;
        }

        /// <summary>Whether <see cref="RoundTripTime"/> carries a real measurement.</summary>
        public bool HasRttSample => RoundTripTime >= 0f;
    }

    /// <summary>
    /// Decides which peers should be warm successors, and in what order.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Policy, not mechanism.</b> The library moves authority safely; it does not decide who
    /// should get it. Substituting this changes the whole selection strategy without touching the
    /// fence, the designation handshake, or promotion — a developer building a latency optimiser
    /// that reshuffles the host continuously implements this and nothing else.
    /// </para>
    /// <para>
    /// Depth is the caller's choice and is not fixed at "backup and tertiary". That pairing is the
    /// default's convention; a chain of N survives N−1 consecutive failures without re-warming, and
    /// the degenerate case of <i>every</i> peer warm is the same mechanism at its limit.
    /// </para>
    /// </remarks>
    public interface INetShiftSuccessionPolicy
    {
        /// <summary>
        /// Returns the peers that should be warm, highest priority first, at most
        /// <paramref name="maxDepth"/> of them.
        /// </summary>
        /// <remarks>
        /// Returning fewer is legitimate — a two-player session has one candidate. Returning an
        /// empty list means "no successor", which leaves the session unprotected and is a valid
        /// thing for a policy to decide.
        /// </remarks>
        IReadOnlyList<ulong> SelectSuccessors(IReadOnlyList<AuthorityCandidate> candidates, int maxDepth);
    }
}
