// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{


    public sealed class TickManager
    {
        private readonly NetShiftConfig config;

        public uint CurrentTick { get; private set; }

        public int TickRate => UnityEngine.Mathf.RoundToInt(1f / UnityEngine.Time.fixedDeltaTime);
        public float TickDeltaTime => UnityEngine.Time.fixedDeltaTime;

        public float ServerTime => CurrentTick * TickDeltaTime;

        /// <summary>
        /// Multiplier applied to the client's tick accumulator so it can run marginally fast or
        /// slow and converge on the server's timeline. 1.0 is neutral; the clock controller in
        /// NetShiftClient keeps it within a few percent.
        ///
        /// Deliberately a rate scale rather than a mutation of Time.fixedDeltaTime: changing the
        /// global timestep would retroactively rewrite the timestamp of every previously recorded
        /// tick (ServerTime is CurrentTick * fixedDeltaTime) and would drag every other
        /// FixedUpdate consumer in the project along with it.
        ///
        /// Unused by the server and by PlaybackTick, both of which always step exactly one tick.
        /// </summary>
        public float TickRateScale { get; set; } = 1f;

        public TickManager(NetShiftConfig config, uint startTick = 0)
        {
            this.config = config;
            CurrentTick = startTick;
        }

        /// <summary>
        /// Places the tick counter on an existing timeline. <b>For authority promotion only.</b>
        /// </summary>
        /// <remarks>
        /// A peer taking over as authority must continue the previous host's tick rather than
        /// restart, because that number is the index for client state, prediction buffers and ack
        /// history alike — restarting at 0 invalidates all three simultaneously, and the symptom is
        /// every client rolling back to a world that no longer exists.
        /// <para>
        /// Deliberately not a general setter: nothing else has any business moving the tick, and a
        /// mid-session jump on a running authority would look to clients exactly like the timeline
        /// corruption this exists to avoid. <c>NetShiftServer.PromoteToAuthority</c> is the only
        /// caller.
        /// </para>
        /// </remarks>
        internal void ContinueFrom(uint tick)
        {
            CurrentTick = tick;
        }

        public void Advance()
        {
            CurrentTick++;
        }

        public void SetTick(uint tick)
        {
            CurrentTick = tick;
        }

        public static bool IsNewer(uint a, uint b)
        {
            return (int)(a - b) > 0;
        }

        public static bool IsNewerOrEqual(uint a, uint b)
        {
            return (int)(a - b) >= 0;
        }

        public static bool IsOlder(uint a, uint b)
        {
            return (int)(a - b) < 0;
        }

        public static bool IsOlderOrEqual(uint a, uint b)
        {
            return (int)(a - b) <= 0;
        }

        public static int TickDifference(uint a, uint b)
        {
            return (int)(a - b);
        }

        public float TickToTime(uint tick)
        {
            return tick * TickDeltaTime;
        }

        public uint TimeToTick(float time)
        {
            return (uint)(time / TickDeltaTime + 0.5f);
        }
    }
}
