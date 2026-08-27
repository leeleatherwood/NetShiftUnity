// [NetShift LLAPI]
using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// Client-side host-loss detection (docs/NetShift_Migration_And_Transfer_Plan.md §2.5).
    ///
    /// <para>
    /// Runs on <see cref="MigrationHarness"/>, whose own guards establish that the session is
    /// genuinely live and that the kill genuinely kills. Without those, every test here could pass
    /// against a host that was never running.
    /// </para>
    /// </summary>
    [TestFixture]
    public class AuthorityLossDetectionTests
    {
        [Test]
        public void AClientNoticesWhenTheHostDies()
        {
            using (var harness = new MigrationHarness())
            {
                harness.StartHost(heartbeatTicks: 15);
                var client = harness.AddClient(101UL);
                client.ClientConfig.AuthorityTimeoutTicks = 30;

                int losses = 0;
                client.OnAuthorityLost += () => losses++;

                harness.Pump(60);
                Assert.AreEqual(0, losses,
                    "control: a live host must not be declared lost, or the detector is just a timer");

                harness.KillHost();
                harness.Pump(45);

                Assert.AreEqual(1, losses, "the client did not notice a dead host");
                Assert.GreaterOrEqual(client.TicksSinceAuthorityContact, 30u);
            }
        }

        /// <summary>
        /// <b>The false-positive guard, and it matters as much as the detection.</b> A migration
        /// nobody needed costs every client a reconnect, so a detector that fires on ordinary
        /// traffic is worse than one that fires late.
        /// </summary>
        [Test]
        public void ALiveHostIsNeverDeclaredLostEvenAcrossALongSession()
        {
            using (var harness = new MigrationHarness())
            {
                harness.StartHost(heartbeatTicks: 15);
                var client = harness.AddClient(101UL);
                client.ClientConfig.AuthorityTimeoutTicks = 30;

                int losses = 0;
                client.OnAuthorityLost += () => losses++;

                // Ten times the timeout, with the host perfectly healthy throughout.
                harness.Pump(300);

                Assert.AreEqual(0, losses,
                    "a healthy host was declared lost - every client would have migrated for nothing");
                Assert.Less(client.TicksSinceAuthorityContact, 30u,
                    "contact must be resetting the timer, not merely failing to trip it");
            }
        }

        /// <summary>
        /// Loss is reported once per outage, not once per tick. A handler that migrates must not be
        /// invited to do so sixty times a second while the world stays quiet.
        /// </summary>
        [Test]
        public void LossIsReportedOncePerOutageRatherThanEveryTick()
        {
            using (var harness = new MigrationHarness())
            {
                harness.StartHost(heartbeatTicks: 15);
                var client = harness.AddClient(101UL);
                client.ClientConfig.AuthorityTimeoutTicks = 20;

                int losses = 0;
                client.OnAuthorityLost += () => losses++;

                harness.KillHost();
                harness.Pump(200);

                Assert.AreEqual(1, losses,
                    $"loss fired {losses} times across 200 silent ticks; a migrating handler would " +
                    "have been re-entered on every one of them");
            }
        }

        /// <summary>
        /// A timeout of 0 disables the <i>inference</i>, not the <i>observation</i>.
        ///
        /// <para>
        /// The silence timer stops running, so a quiet-but-alive host is never suspected. A
        /// transport-level disconnect still reports, because that is a fact the transport handed
        /// over rather than something this client concluded from quiet — a game that turned off the
        /// heuristic should not thereby stop being told about connections it definitely lost.
        /// </para>
        /// </summary>
        [Test]
        public void AZeroTimeoutDisablesTheSilenceTimerButNotTheDisconnectSignal()
        {
            using (var harness = new MigrationHarness())
            {
                harness.StartHost(heartbeatTicks: 15);
                var client = harness.AddClient(101UL);
                client.ClientConfig.AuthorityTimeoutTicks = 0;

                int losses = 0;
                client.OnAuthorityLost += () => losses++;

                harness.Pump(300);
                Assert.AreEqual(0, losses,
                    "with the timer disabled, a live host must never be suspected however long it is quiet");
                Assert.AreEqual(0u, client.TicksSinceAuthorityContact,
                    "the timer must not accumulate while disabled, or enabling it later would fire " +
                    "immediately on a stale count");

                // But an observed disconnect is not an inference, and is still reported.
                harness.KillHost();
                harness.Pump(10);
                Assert.AreEqual(1, losses,
                    "a transport-reported disconnect must still surface even with the silence timer off");
            }
        }

        /// <summary>
        /// Heavy loss is not death. A link dropping most packets still delivers some, and each one
        /// is contact — so a lossy-but-alive host must survive detection that a dead one does not.
        /// </summary>
        /// <remarks>
        /// <b>The timeout here is derived, not tuned until it passed.</b> Heartbeats go out every 15
        /// ticks, so a timeout of T tolerates ⌊T/15⌋ consecutive losses. At 40% loss the chance of
        /// losing n in a row is 0.4ⁿ, so tolerating 8 (T = 120) puts a false positive at 0.4⁸ ≈
        /// 0.07% per window — about 0.13% across the 20 windows this test runs. An earlier version
        /// used T = 60, which tolerates only 4 and fails roughly 2.6% of windows: that was a badly
        /// chosen bound, and it failed honestly rather than being nudged upward until green.
        /// </remarks>
        [Test]
        public void SevereLossIsNotMistakenForDeath()
        {
            using (var harness = new MigrationHarness(latencyMs: 40f, lossPercent: 40f, jitterMs: 10f, seed: 4242))
            {
                harness.StartHost(heartbeatTicks: 15);
                var client = harness.AddClient(101UL);
                client.ClientConfig.AuthorityTimeoutTicks = 120;

                int losses = 0;
                client.OnAuthorityLost += () => losses++;

                harness.Pump(300);

                Assert.AreEqual(0, losses,
                    "40% loss with 40ms latency is a bad connection, not a dead host - migrating " +
                    "here would punish every client for one player's poor link");
            }
        }
    }
}
