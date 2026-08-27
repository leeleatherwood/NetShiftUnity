// [NetShift LLAPI]
using System;
using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// The client-side handoff state machine (docs/NetShift_Migration_And_Transfer_Plan.md §1.2).
    ///
    /// This whole feature is unusually prone to vacuous tests: a handoff that never happened and a
    /// handoff that happened perfectly both end with a running client. Every test here therefore
    /// asserts a computed value — which state, which backend, which connection id — rather than
    /// "did not throw".
    /// </summary>
    [TestFixture]
    public class HandoffCoordinatorTests
    {
        private static HandoffCredential Steam(ulong steamId = 76561198000000000UL, ulong expires = 0)
            => new HandoffCredential
            {
                Kind = HandoffCredentialKind.SteamIdentity,
                SteamId = steamId,
                Payload = Array.Empty<byte>(),
                ExpiresAtUnix = expires,
            };

        [Test]
        public void ANewCoordinatorIsIdleAndAddressesNoBackend()
        {
            var c = new HandoffCoordinator();
            Assert.AreEqual(HandoffState.Idle, c.State);
            Assert.AreEqual(-1, c.TargetBackendIndex);
        }

        [Test]
        public void BeginOpensTheOverlapWindowWithoutDroppingTheOldConnection()
        {
            var c = new HandoffCoordinator();
            bool connectCalled = false;

            bool ok = c.Begin(42UL, Steam(), targetGeneration: 5, nowUnix: 1000, connect: _ =>
            {
                connectCalled = true;
                return 1;
            });

            Assert.IsTrue(ok);
            Assert.IsTrue(connectCalled, "Begin must actually dial - a handoff that connects to nothing is the vacuous case");
            Assert.AreEqual(HandoffState.Connecting, c.State,
                "the client must remain on the old authority while the new one is dialled - that is what 'seamless' means");
            Assert.AreEqual(1, c.TargetBackendIndex);
            Assert.AreEqual(42UL, c.TargetPeerId);
            Assert.AreEqual(5u, c.TargetGeneration);
        }

        [Test]
        public void ConfirmArrivalMovesTheServerConnectionAndFiresOnce()
        {
            var c = new HandoffCoordinator();
            uint arrivedAt = 0;
            int arrivals = 0;
            c.OnArrived += id => { arrivedAt = id; arrivals++; };

            c.Begin(42UL, Steam(), 5, 1000, _ => 1);

            uint encoded = (1u << 24) | 0u; // backend 1, its connection 0
            Assert.IsTrue(c.ConfirmArrival(encoded));
            Assert.AreEqual(HandoffState.Complete, c.State);
            Assert.AreEqual(encoded, arrivedAt);
            Assert.AreEqual(1, arrivals);

            Assert.IsFalse(c.ConfirmArrival(encoded), "a second confirmation must not re-fire");
            Assert.AreEqual(1, arrivals);
        }

        /// <summary>
        /// A credential that lapsed while sitting pre-distributed must fail at the point of use,
        /// loudly. This is the failure mode the explicit expiry field exists to make visible: the
        /// moment a handoff is needed is the moment its issuer may already be unreachable, so a
        /// stale token would otherwise surface as an unexplained connection timeout.
        /// </summary>
        [Test]
        public void AnExpiredCredentialIsRefusedBeforeDialling()
        {
            var c = new HandoffCoordinator();
            bool dialled = false;
            string failure = null;
            c.OnFailed += r => failure = r;

            bool ok = c.Begin(42UL, Steam(expires: 900), 5, nowUnix: 1000, connect: _ =>
            {
                dialled = true;
                return 1;
            });

            Assert.IsFalse(ok);
            Assert.IsFalse(dialled, "an expired credential must not reach the transport at all");
            Assert.AreEqual(HandoffState.Failed, c.State);
            StringAssert.Contains("expired", failure);
        }

        [Test]
        public void ACredentialThatIsNotWellFormedForItsKindIsRefused()
        {
            var c = new HandoffCoordinator();
            // SteamIdentity with no SteamID names nobody.
            var malformed = Steam(steamId: 0);

            Assert.IsFalse(c.Begin(42UL, malformed, 5, 1000, _ => 1));
            Assert.AreEqual(HandoffState.Failed, c.State);
            StringAssert.Contains("malformed", c.FailureReason);
        }

        [Test]
        public void AFactoryThatCannotHonourTheCredentialFailsTheHandoffRatherThanHanging()
        {
            var c = new HandoffCoordinator();
            // -1 is "this build ships no transport for that credential kind".
            Assert.IsFalse(c.Begin(42UL, Steam(), 5, 1000, _ => -1));
            Assert.AreEqual(HandoffState.Failed, c.State);
            Assert.AreEqual(-1, c.TargetBackendIndex);
            StringAssert.Contains("no transport", c.FailureReason);
        }

        [Test]
        public void AThrowingFactoryFailsTheHandoffRatherThanEscaping()
        {
            var c = new HandoffCoordinator();
            Assert.IsFalse(c.Begin(42UL, Steam(), 5, 1000, _ => throw new InvalidOperationException("boom")));
            Assert.AreEqual(HandoffState.Failed, c.State);
            StringAssert.Contains("boom", c.FailureReason);
        }

        /// <summary>
        /// Two overlapping handoffs would leave a connection nothing tracks and nothing closes. The
        /// second is refused rather than the first abandoned — the first may be one tick from
        /// completing, and thrashing between authorities under a burst of instructions is worse than
        /// landing on the older of two.
        /// </summary>
        [Test]
        public void ASecondHandoffDuringTheOverlapWindowIsRefusedAndTheFirstSurvives()
        {
            var c = new HandoffCoordinator();
            c.Begin(42UL, Steam(), 5, 1000, _ => 1);

            bool secondDialled = false;
            Assert.IsFalse(c.Begin(99UL, Steam(), 6, 1000, _ => { secondDialled = true; return 2; }));

            Assert.IsFalse(secondDialled, "the second instruction must not open a third connection");
            Assert.AreEqual(42UL, c.TargetPeerId, "the in-flight handoff must survive");
            Assert.AreEqual(1, c.TargetBackendIndex);
        }

        [Test]
        public void AbortEndsAnInFlightHandoffAndResetAllowsAnother()
        {
            var c = new HandoffCoordinator();
            c.Begin(42UL, Steam(), 5, 1000, _ => 1);

            Assert.IsTrue(c.Abort("the new authority timed out"));
            Assert.AreEqual(HandoffState.Failed, c.State);
            StringAssert.Contains("timed out", c.FailureReason);

            Assert.IsFalse(c.Abort("again"), "aborting twice must not re-fire");

            c.Reset();
            Assert.AreEqual(HandoffState.Idle, c.State);
            Assert.AreEqual(-1, c.TargetBackendIndex);

            // The chain continues: after a failure the policy walks to the next entry down.
            Assert.IsTrue(c.Begin(43UL, Steam(), 6, 1000, _ => 2));
            Assert.AreEqual(43UL, c.TargetPeerId);
            Assert.AreEqual(2, c.TargetBackendIndex);
        }

        [Test]
        public void ConfirmArrivalOutsideTheOverlapWindowIsRefused()
        {
            var c = new HandoffCoordinator();
            Assert.IsFalse(c.ConfirmArrival(7), "arriving without having departed is not a state this can reach");
            Assert.AreEqual(HandoffState.Idle, c.State);
        }

        /// <summary>
        /// The guard, in the shape of <c>Simulator_ActuallyDelaysAndDrops</c>: it asserts the tests
        /// above are capable of failing at all.
        ///
        /// If <c>Begin</c> ever stopped calling its connect delegate — the single most likely way
        /// this class could go silently inert — every assertion about state and backend index above
        /// could still be satisfied by a coordinator that merely bookkeeps. This pins the one
        /// observable side effect that a no-op version could not produce.
        /// </summary>
        [Test]
        public void TheCoordinatorActuallyDialsAndCarriesTheCredentialThrough()
        {
            var c = new HandoffCoordinator();
            HandoffCredential seen = default;
            int calls = 0;

            var sent = Steam(steamId: 1234567890UL);
            c.Begin(42UL, sent, 5, 1000, cred => { seen = cred; calls++; return 3; });

            Assert.AreEqual(1, calls, "exactly one dial per handoff");
            Assert.AreEqual(HandoffCredentialKind.SteamIdentity, seen.Kind,
                "the credential must reach the transport unmodified - a coordinator that dials with a " +
                "default credential would connect to nobody and every test above would still pass");
            Assert.AreEqual(1234567890UL, seen.SteamId);
            Assert.AreEqual(3, c.TargetBackendIndex, "the backend index must come from the dial, not be assumed");
        }
    }
}
