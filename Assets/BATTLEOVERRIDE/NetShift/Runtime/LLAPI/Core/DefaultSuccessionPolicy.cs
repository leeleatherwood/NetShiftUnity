// [NetShift LLAPI]
using System.Collections.Generic;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    /// <summary>
    /// The succession policy shipped in the box: lowest RTT first, longest-connected as the
    /// tie-break, per §2.1 of <c>docs/NetShift_Migration_And_Transfer_Plan.md</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately simple, because the library does not know what a game knows. It cannot tell
    /// which player has a stable connection rather than a briefly-lucky one, decent hardware, a
    /// history of cheating, or a paid dedicated slot. A game that knows any of those substitutes
    /// this wholesale — that is the point of <see cref="INetShiftSuccessionPolicy"/>, and this
    /// exists so migration works without anyone having to.
    /// </para>
    /// <para>
    /// The ordering is a heuristic and is not claimed to be optimal. RTT is a proxy for "will
    /// clients reach this peer quickly", which is what matters at the moment of promotion; time
    /// connected is a proxy for stability. Neither is more than a proxy.
    /// </para>
    /// </remarks>
    public sealed class DefaultSuccessionPolicy : INetShiftSuccessionPolicy
    {
        public IReadOnlyList<ulong> SelectSuccessors(IReadOnlyList<AuthorityCandidate> candidates, int maxDepth)
        {
            var result = new List<ulong>();
            if (candidates == null || maxDepth <= 0) return result;

            var eligible = new List<AuthorityCandidate>(candidates.Count);
            foreach (var c in candidates)
            {
                // PlayerId 0 is the unassigned sentinel and names nobody; an unreachable peer cannot
                // warm up, let alone be promoted into.
                if (c.PeerId == 0 || !c.IsConnected) continue;
                eligible.Add(c);
            }

            eligible.Sort(Compare);

            for (int i = 0; i < eligible.Count && result.Count < maxDepth; i++)
            {
                result.Add(eligible[i].PeerId);
            }
            return result;
        }

        /// <summary>
        /// Orders two candidates: measured before unmeasured, then by RTT, then by how long each has
        /// been connected, then by id.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>The unmeasured case is the trap.</b> <c>PeerConnection.RoundTripTime</c> starts at −1
        /// and stays there until the first sample, so a naive ascending sort ranks a peer nobody has
        /// ever measured <i>above</i> every peer that has been — the freshest connection, with the
        /// least evidence behind it, chosen first. Unmeasured peers are ranked last instead.
        /// </para>
        /// <para>
        /// The final tie-break on id is not cosmetic: without it the ordering is unstable for peers
        /// that genuinely match, and an unstable succession would re-designate and re-warm peers on
        /// every refresh for no reason.
        /// </para>
        /// </remarks>
        private static int Compare(AuthorityCandidate a, AuthorityCandidate b)
        {
            if (a.HasRttSample != b.HasRttSample)
            {
                return a.HasRttSample ? -1 : 1;
            }

            if (a.HasRttSample)
            {
                int byRtt = a.RoundTripTime.CompareTo(b.RoundTripTime);
                if (byRtt != 0) return byRtt;
            }

            // Earlier connection tick = present longer.
            int byAge = a.ConnectedAtTick.CompareTo(b.ConnectedAtTick);
            if (byAge != 0) return byAge;

            return a.PeerId.CompareTo(b.PeerId);
        }
    }
}
