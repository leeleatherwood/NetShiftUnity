// [NetShift LLAPI]
using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// Guards for <see cref="MigrationHarness"/> itself, written before anything relies on it.
    ///
    /// <para>
    /// The brief names <c>TheHarnessCanKillAHost</c> specifically, and the reason is that a
    /// migration test is unusually easy to pass by accident: a host that was never alive, a kill
    /// that silently no-ops, and a migration that worked perfectly all end with a running game and
    /// green assertions. These tests assert the preconditions the rest of the suite takes for
    /// granted — that traffic really was flowing, and that killing the host really stopped it.
    /// </para>
    /// <para>
    /// Same shape as <c>Simulator_ActuallyDelaysAndDrops</c>, which exists for the same reason one
    /// layer down.
    /// </para>
    /// </summary>
    [TestFixture]
    public class MigrationHarnessGuardTests
    {
        /// <summary>
        /// <b>The precondition every migration scenario depends on.</b> Asserts a host and two
        /// clients actually reach a live, authenticated, traffic-carrying session — because
        /// "migration worked" is meaningless if nothing was running to migrate.
        /// </summary>
        [Test]
        public void TheHarnessBringsUpALiveSessionWithTrafficFlowing()
        {
            using (var harness = new MigrationHarness())
            {
                harness.StartHost();
                var a = harness.AddClient(101UL);
                var b = harness.AddClient(102UL);

                Assert.IsTrue(harness.Host.IsRunning, "the host must be running");
                Assert.IsTrue(a.IsAuthenticated, "client A must be authenticated");
                Assert.IsTrue(b.IsAuthenticated, "client B must be authenticated");
                Assert.AreEqual(2, harness.Host.Connections.Authenticated.Count,
                    "the host must see both clients");

                // Measured client-to-host: an idle world produces no host-to-client traffic at all,
                // because the broadcaster skips snapshots with no records. Clients ack and ping
                // every tick regardless, so this direction is live whenever the session is.
                long before = harness.HostBytesReceived();
                harness.Pump(30);
                long after = harness.HostBytesReceived();

                Assert.Greater(after, before,
                    "no bytes reached the host over 30 ticks - the session is not actually " +
                    "carrying traffic, so every scenario built on this harness would be vacuous");
            }
        }

        /// <summary>
        /// <b>The guard the brief names.</b> Killing the host must actually stop traffic. A kill
        /// that silently no-opped would let every death-migration test pass while testing nothing —
        /// the clients would simply never notice a host that never died.
        /// </summary>
        [Test]
        public void TheHarnessCanActuallyKillAHost()
        {
            using (var harness = new MigrationHarness())
            {
                harness.StartHost();
                harness.AddClient(101UL);

                // Control: traffic is flowing before the kill. Without this the assertion below
                // would also pass against a session that was never carrying anything.
                long beforeKill = harness.HostBytesReceived();
                harness.Pump(30);
                long atKill = harness.HostBytesReceived();
                Assert.Greater(atKill, beforeKill,
                    "control: traffic must be reaching the host before it is killed, or " +
                    "'traffic stopped' means nothing");

                harness.KillHost();
                Assert.IsFalse(harness.HostIsAlive);
                Assert.IsFalse(harness.HostInner.IsActive,
                    "the host's transport must actually be down - a kill that leaves it carrying " +
                    "traffic is not a kill");

                harness.Pump(60);

                Assert.AreEqual(atKill, harness.HostBytesReceived(),
                    "a killed host took delivery for 60 further ticks - the kill is a no-op and " +
                    "every death-migration scenario built on it would be testing a live host");
            }
        }

        /// <summary>
        /// The host stops ticking when killed. A host still advancing its own tick would keep
        /// producing authoritative state that a real crashed process could not.
        /// </summary>
        [Test]
        public void AKilledHostStopsAdvancingItsOwnTimeline()
        {
            using (var harness = new MigrationHarness())
            {
                harness.StartHost();
                harness.AddClient(101UL);

                harness.Pump(10);
                uint tickBeforeKill = harness.Host.Tick.CurrentTick;
                Assert.Greater(tickBeforeKill, 0u, "control: the host was ticking beforehand");

                harness.KillHost();
                harness.Pump(30);

                Assert.AreEqual(tickBeforeKill, harness.Host.Tick.CurrentTick,
                    "a dead host must not keep advancing - a crashed process does not tick");
            }
        }
    }
}
