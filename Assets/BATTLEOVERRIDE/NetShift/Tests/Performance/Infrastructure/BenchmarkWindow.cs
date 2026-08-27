using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.PerformanceTests
{
    /// <summary>
    /// How long a scenario measures for.
    ///
    /// Every suite used to hard-code 300 warmup + 3600 measurement ticks ("60 seconds at 60Hz").
    /// That was affordable because it was measuring nothing: no entity had a serializer attached,
    /// so a tick at 10,000 entities cost the same as a tick at 100. Now that the broadcaster
    /// actually serializes, the unit of work is one (peer, visible entity) pair per tick, and the
    /// largest scenario in the suite is 1000 peers x 1000 entities — a million pairs per tick, or
    /// 3.6 billion for one test. The suite would not finish.
    ///
    /// So the window is sized by workload rather than fixed: each scenario gets as many ticks as
    /// fit inside a shared budget of pair-serializations, clamped to a floor that keeps the
    /// statistics meaningful and a ceiling that keeps a cheap scenario from running all day.
    ///
    /// The reported metrics are all per-tick or per-entity rates, so they stay comparable across
    /// scenarios with different window lengths — and <see cref="MinTicks"/> is 2 seconds of
    /// simulated time at 60 Hz, which is enough for two per-second stat rollovers and two ping
    /// rounds per peer.
    /// </summary>
    public static class BenchmarkWindow
    {
        /// <summary>
        /// Ticks run before measurement begins, discarded. Enough for Burst compilation, ArrayPool
        /// bucket growth, the broadcaster's persistent arrays to reach their final capacity, and
        /// every peer to have acknowledged a snapshot so the delta baseline is established.
        /// </summary>
        public const int WarmupTicks = 120;

        /// <summary>
        /// Mirrors the default of <c>NetShiftServerConfig.MaxVisibleEntitiesPerPeer</c>, which is
        /// what the benchmark harness leaves it at. A peer never receives
        /// more entities than this in one tick regardless of how many exist, so it is the real cap
        /// on per-tick work and budgeting without it would wildly over-estimate the big scenarios.
        /// </summary>
        public const int MaxVisibleEntitiesPerPeer = 1024;

        /// <summary>Total (peer, entity) serializations one scenario's measurement window may cost.</summary>
        public const long PairTickBudget = 8_000_000;

        public const int MinTicks = 120;
        public const int MaxTicks = 600;

        /// <summary>
        /// Measurement ticks for a scenario of <paramref name="entities"/> entities and
        /// <paramref name="clients"/> peers.
        /// </summary>
        public static int MeasurementTicks(int entities, int clients)
        {
            long visiblePerPeer = Mathf.Min(Mathf.Max(entities, 1), MaxVisibleEntitiesPerPeer);
            long pairsPerTick = System.Math.Max(1L, visiblePerPeer * Mathf.Max(clients, 1));
            long ticks = PairTickBudget / pairsPerTick;

            if (ticks < MinTicks) return MinTicks;
            if (ticks > MaxTicks) return MaxTicks;
            return (int)ticks;
        }
    }
}
