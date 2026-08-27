// [NetShift LLAPI]
using System.Collections.Generic;
using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// The shipped succession policy (docs/NetShift_Migration_And_Transfer_Plan.md §2.1, D8).
    ///
    /// <para>
    /// These need no server, no transport and no GameObject — <see cref="AuthorityCandidate"/> is a
    /// flat projection precisely so a selection heuristic is testable on its own. That is also what
    /// a game substituting its own policy gets.
    /// </para>
    /// </summary>
    [TestFixture]
    public class SuccessionPolicyTests
    {
        private static AuthorityCandidate Peer(
            ulong id, float rtt = 0.05f, uint connectedAt = 0, bool connected = true)
            => new AuthorityCandidate(id, rtt, connectedAt, connected);

        private readonly DefaultSuccessionPolicy _policy = new DefaultSuccessionPolicy();

        [Test]
        public void LowerRoundTripTimeRanksFirst()
        {
            var selected = _policy.SelectSuccessors(new List<AuthorityCandidate>
            {
                Peer(10, rtt: 0.200f),
                Peer(20, rtt: 0.020f),
                Peer(30, rtt: 0.090f),
            }, maxDepth: 3);

            CollectionAssert.AreEqual(new ulong[] { 20, 30, 10 }, selected);
        }

        [Test]
        public void EqualRoundTripTimeFallsBackToLongestConnected()
        {
            var selected = _policy.SelectSuccessors(new List<AuthorityCandidate>
            {
                Peer(10, rtt: 0.05f, connectedAt: 900),
                Peer(20, rtt: 0.05f, connectedAt: 100),
            }, maxDepth: 2);

            CollectionAssert.AreEqual(new ulong[] { 20, 10 }, selected,
                "an earlier connection tick means present longer, which is the documented tie-break");
        }

        /// <summary>
        /// <b>The trap this policy exists to avoid.</b> <c>PeerConnection.RoundTripTime</c> starts at
        /// −1 and stays there until the first sample, so a naive ascending sort ranks a peer nobody
        /// has ever measured above every peer that has been — choosing the connection with the least
        /// evidence behind it, first.
        /// </summary>
        [Test]
        public void AnUnmeasuredPeerRanksLastRatherThanFirst()
        {
            var selected = _policy.SelectSuccessors(new List<AuthorityCandidate>
            {
                Peer(10, rtt: -1f),
                Peer(20, rtt: 0.300f),
            }, maxDepth: 2);

            CollectionAssert.AreEqual(new ulong[] { 20, 10 }, selected,
                "-1 means 'never sampled', not 'infinitely fast'; a 300ms measured peer is the better " +
                "known quantity");
        }

        [Test]
        public void UnmeasuredPeersOrderAmongThemselvesByHowLongTheyHaveBeenConnected()
        {
            var selected = _policy.SelectSuccessors(new List<AuthorityCandidate>
            {
                Peer(10, rtt: -1f, connectedAt: 500),
                Peer(20, rtt: -1f, connectedAt: 50),
            }, maxDepth: 2);

            CollectionAssert.AreEqual(new ulong[] { 20, 10 }, selected);
        }

        [Test]
        public void DisconnectedPeersAndTheUnassignedSentinelAreNeverSelected()
        {
            var selected = _policy.SelectSuccessors(new List<AuthorityCandidate>
            {
                Peer(0, rtt: 0.001f),                      // the unassigned PlayerId sentinel
                Peer(10, rtt: 0.001f, connected: false),   // cannot be reached, so cannot warm
                Peer(20, rtt: 0.500f),
            }, maxDepth: 3);

            CollectionAssert.AreEqual(new ulong[] { 20 }, selected,
                "a peer that cannot be reached cannot warm up, let alone be promoted into");
        }

        [Test]
        public void DepthBoundsTheChainAndZeroDepthSelectsNobody()
        {
            var candidates = new List<AuthorityCandidate>
            {
                Peer(10, rtt: 0.01f), Peer(20, rtt: 0.02f), Peer(30, rtt: 0.03f),
            };

            Assert.AreEqual(2, _policy.SelectSuccessors(candidates, maxDepth: 2).Count);
            Assert.AreEqual(3, _policy.SelectSuccessors(candidates, maxDepth: 10).Count,
                "asking for more depth than there are candidates returns what exists, not an error");
            Assert.AreEqual(0, _policy.SelectSuccessors(candidates, maxDepth: 0).Count);
            Assert.AreEqual(0, _policy.SelectSuccessors(candidates, maxDepth: -1).Count);
        }

        [Test]
        public void AnEmptyOrNullCandidateSetSelectsNobodyRatherThanThrowing()
        {
            Assert.AreEqual(0, _policy.SelectSuccessors(new List<AuthorityCandidate>(), 2).Count);
            Assert.AreEqual(0, _policy.SelectSuccessors(null, 2).Count);
        }

        /// <summary>
        /// Fully-tied candidates must order deterministically. Without the final id tie-break the
        /// sort is unstable for equal peers, and an unstable succession would re-designate and
        /// re-warm peers on every refresh — on Unity Relay, requesting a fresh cloud allocation each
        /// time — for no reason at all.
        /// </summary>
        [Test]
        public void FullyTiedCandidatesOrderDeterministically()
        {
            var forward = _policy.SelectSuccessors(new List<AuthorityCandidate>
            {
                Peer(10, rtt: 0.05f, connectedAt: 7), Peer(20, rtt: 0.05f, connectedAt: 7),
            }, maxDepth: 2);

            var reversed = _policy.SelectSuccessors(new List<AuthorityCandidate>
            {
                Peer(20, rtt: 0.05f, connectedAt: 7), Peer(10, rtt: 0.05f, connectedAt: 7),
            }, maxDepth: 2);

            CollectionAssert.AreEqual(forward, reversed,
                "the same candidates in a different input order must produce the same chain");
            CollectionAssert.AreEqual(new ulong[] { 10, 20 }, forward);
        }

        /// <summary>
        /// D8: a substituted policy is not second-guessed. This one inverts the default's ordering
        /// entirely, and the mechanism must take it as given.
        /// </summary>
        [Test]
        public void ASubstitutedPolicyIsHonouredEvenWhenItInvertsTheDefault()
        {
            var worstFirst = new WorstRttFirstPolicy();
            var candidates = new List<AuthorityCandidate>
            {
                Peer(10, rtt: 0.010f), Peer(20, rtt: 0.500f),
            };

            CollectionAssert.AreEqual(new ulong[] { 20, 10 }, worstFirst.SelectSuccessors(candidates, 2));
            CollectionAssert.AreEqual(new ulong[] { 10, 20 }, _policy.SelectSuccessors(candidates, 2),
                "and the default is unaffected by the existence of another policy");
        }

        /// <summary>A deliberately perverse policy, to prove selection is not hardcoded anywhere.</summary>
        private sealed class WorstRttFirstPolicy : INetShiftSuccessionPolicy
        {
            public IReadOnlyList<ulong> SelectSuccessors(
                IReadOnlyList<AuthorityCandidate> candidates, int maxDepth)
            {
                var list = new List<AuthorityCandidate>(candidates);
                list.Sort((a, b) => b.RoundTripTime.CompareTo(a.RoundTripTime));
                var result = new List<ulong>();
                for (int i = 0; i < list.Count && i < maxDepth; i++) result.Add(list[i].PeerId);
                return result;
            }
        }
    }
}
