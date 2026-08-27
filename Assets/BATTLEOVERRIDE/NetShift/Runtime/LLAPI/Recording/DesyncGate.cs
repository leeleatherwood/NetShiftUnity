// [NetShift LLAPI]
using System.Collections.Generic;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Recording
{
    /// <summary>
    /// The result of comparing two tick-indexed state-hash sequences - a live capture's baseline
    /// against a later replay of the same recording. Managed-side mirror of
    /// <c>desync::DivergenceReport</c> in the native crate
    /// (docs/NetShift_Replay_And_Desync_Gate_Plan.md, Phase C); kept here too because the CI gate
    /// runs as a Unity Test, not a Rust one, and needs the comparison without an extra FFI round
    /// trip over two already-managed arrays.
    /// </summary>
    public readonly struct DivergenceReport
    {
        /// <summary><c>null</c> means every tick present in both sequences matched.</summary>
        public readonly uint? FirstMismatchTick;

        /// <summary>
        /// How many ticks disagreed, among ticks present in both sequences. Distinguishes "one
        /// transient blip" from "diverged and stayed diverged" - see
        /// <see cref="DesyncGate.CompareHashSequences"/>'s test for why that distinction is the
        /// whole point of a gate that must be able to fail usefully rather than just fail once.
        /// </summary>
        public readonly int MismatchCount;

        public bool IsClean => FirstMismatchTick == null;

        public DivergenceReport(uint? firstMismatchTick, int mismatchCount)
        {
            FirstMismatchTick = firstMismatchTick;
            MismatchCount = mismatchCount;
        }
    }

    /// <summary>
    /// Compares two tick-ordered <c>(tick, hash)</c> sequences produced by
    /// <see cref="LoadedRecording.GetStateHashSequence"/> - a recorded baseline against a replay's
    /// recomputed hashes - and reports where, and how persistently, they disagree.
    /// </summary>
    public static class DesyncGate
    {
        /// <summary>
        /// A tick present in only one sequence is not itself counted as a mismatch - a replay that
        /// ran one tick short or long is a length problem the caller can check separately (the
        /// array lengths), not something this comparison should conflate with an actual hash
        /// divergence.
        /// </summary>
        public static DivergenceReport CompareHashSequences(
            (uint Tick, ulong Hash)[] baseline, (uint Tick, ulong Hash)[] candidate)
        {
            var candidateByTick = new Dictionary<uint, ulong>(candidate.Length);
            foreach (var (tick, hash) in candidate)
                candidateByTick[tick] = hash;

            uint? firstMismatchTick = null;
            int mismatchCount = 0;
            foreach (var (tick, baselineHash) in baseline)
            {
                if (candidateByTick.TryGetValue(tick, out ulong candidateHash) && candidateHash != baselineHash)
                {
                    firstMismatchTick ??= tick;
                    mismatchCount++;
                }
            }

            return new DivergenceReport(firstMismatchTick, mismatchCount);
        }
    }
}
