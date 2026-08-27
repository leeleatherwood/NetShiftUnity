// [NetShift LLAPI]
using System;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    /// <summary>Where a client is in the process of moving between authorities.</summary>
    public enum HandoffState
    {
        /// <summary>Talking to one authority. The ordinary case.</summary>
        Idle,

        /// <summary>
        /// Connected to the old authority AND dialling the new one. <b>The overlap window.</b>
        /// Both connections are live; the old one is still the authoritative source.
        /// </summary>
        Connecting,

        /// <summary>
        /// The new authority has accepted and authenticated us. The old connection is being
        /// dropped, and everything that addresses "the server" has moved.
        /// </summary>
        Complete,

        /// <summary>
        /// The new authority could not be reached or refused us. The client is still on the old
        /// connection if it survives, and the policy may try the next entry down its list.
        /// </summary>
        Failed,
    }

    /// <summary>
    /// Materialises a transport from a handoff credential.
    /// </summary>
    /// <remarks>
    /// Supplied by the game rather than by NetShift, because only the game knows which transports it
    /// ships: a title with no Steam integration should not be forced to link one, and a credential
    /// naming a transport the build does not contain is a configuration error the game is better
    /// placed to report. NetShift ships defaults for its own transports; this interface is the seam
    /// that keeps them optional.
    /// </remarks>
    public interface IHandoffTransportFactory
    {
        /// <summary>
        /// Builds and configures a transport that will dial the authority named by
        /// <paramref name="credential"/>, or null if this build cannot honour that credential kind.
        /// The returned transport must not have connected yet — the coordinator drives that.
        /// </summary>
        Transport.NetShiftTransport CreateFor(HandoffCredential credential);
    }

    /// <summary>
    /// Drives a client from one authority to another without a visible gap.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Mechanism, not policy.</b> This executes a handoff it has been told to perform. It does
    /// not decide when one should happen, who the target should be, or what to do when one fails —
    /// those are the game's, per <c>docs/NetShift_Migration_And_Transfer_Plan.md</c> D8. Both
    /// triggers (an authority saying "go now", and a client detecting the authority is gone and
    /// walking its own pre-held succession list) end up calling <see cref="Begin"/>.
    /// </para>
    /// <para>
    /// <b>Why the overlap matters.</b> "Seamless" means the client reaches the new authority
    /// <i>before</i> leaving the old one, so it is never without a source of authoritative state.
    /// That is why <see cref="Begin"/> does not disconnect anything: the old connection stays live
    /// and authoritative through <see cref="HandoffState.Connecting"/>, and only
    /// <see cref="ConfirmArrival"/> moves across and releases it.
    /// </para>
    /// <para>
    /// Deliberately free of <c>MonoBehaviour</c>, transports and sockets so the state machine can be
    /// tested for its own behaviour — a handoff that silently no-ops and a handoff that worked both
    /// end with a running client, which is exactly the shape of defect that needs a test able to
    /// tell them apart.
    /// </para>
    /// </remarks>
    public sealed class HandoffCoordinator
    {
        public HandoffState State { get; private set; } = HandoffState.Idle;

        /// <summary>The peer being moved to, meaningful while not <see cref="HandoffState.Idle"/>.</summary>
        public ulong TargetPeerId { get; private set; }

        /// <summary>
        /// The multiplex backend index the new authority is being dialled on, or -1 when none.
        /// </summary>
        public int TargetBackendIndex { get; private set; } = -1;

        /// <summary>The generation the target will serve at once it promotes.</summary>
        public uint TargetGeneration { get; private set; }

        /// <summary>Why the last attempt failed, or null.</summary>
        public string FailureReason { get; private set; }

        /// <summary>Raised when a handoff completes, carrying the new authority's connection id.</summary>
        public event Action<uint> OnArrived;

        /// <summary>Raised when a handoff fails, carrying the reason.</summary>
        public event Action<string> OnFailed;

        /// <summary>
        /// Starts moving to <paramref name="targetPeerId"/>. Returns false without changing state
        /// when the request cannot be honoured.
        /// </summary>
        /// <param name="connect">
        /// Opens the connection and returns the backend index it was placed on, or -1 on failure.
        /// Injected rather than called directly so the state machine can be exercised without a
        /// transport.
        /// </param>
        public bool Begin(
            ulong targetPeerId,
            HandoffCredential credential,
            uint targetGeneration,
            ulong nowUnix,
            Func<HandoffCredential, int> connect)
        {
            if (connect == null) throw new ArgumentNullException(nameof(connect));

            if (State == HandoffState.Connecting)
            {
                // Two handoffs at once would leave a connection nothing tracks and nothing closes.
                // The second instruction is refused rather than the first abandoned: the first may
                // be one tick from completing, and a client that thrashes between authorities under
                // a burst of instructions is worse than one that lands on the older of two.
                //
                // Returns false WITHOUT touching state, deliberately - this is "your request was
                // declined", not "the handoff failed". Routing it through Reject would tear down the
                // in-flight handoff that is still perfectly healthy, which is the opposite of the
                // intent. The caller distinguishes the two by State still being Connecting.
                return false;
            }

            if (!credential.IsWellFormed())
            {
                return Reject($"the credential for peer {targetPeerId} is malformed");
            }

            if (credential.IsExpired(nowUnix))
            {
                // Pre-distributed credentials carry an expiry precisely so this is detectable. The
                // moment a handoff is needed is the moment its issuer may be gone, so a lapsed one
                // must fail loudly here rather than as an unexplained connection timeout.
                return Reject(
                    $"the credential for peer {targetPeerId} expired at {credential.ExpiresAtUnix} (now {nowUnix})");
            }

            int index;
            try
            {
                index = connect(credential);
            }
            catch (Exception ex)
            {
                return Reject($"connecting to peer {targetPeerId} threw: {ex.Message}");
            }

            if (index < 0)
            {
                return Reject($"no transport could dial peer {targetPeerId} (credential kind {credential.Kind})");
            }

            TargetPeerId = targetPeerId;
            TargetBackendIndex = index;
            TargetGeneration = targetGeneration;
            FailureReason = null;
            State = HandoffState.Connecting;
            return true;
        }

        /// <summary>
        /// The new authority has accepted and authenticated this client. Moves across and returns
        /// the connection id the client should now address as its server.
        /// </summary>
        /// <remarks>
        /// Called only once the new side is genuinely ready, never speculatively. Everything that
        /// addresses the server — input, acks, RTT sampling, the clock — follows this in the same
        /// instant, so moving early would send a tick of traffic into a connection that cannot
        /// answer it.
        /// </remarks>
        public bool ConfirmArrival(uint newServerConnectionId)
        {
            if (State != HandoffState.Connecting) return false;

            State = HandoffState.Complete;
            OnArrived?.Invoke(newServerConnectionId);
            return true;
        }

        /// <summary>
        /// Abandons an in-flight handoff, e.g. the new authority timed out. Returns whether there
        /// was one to abandon.
        /// </summary>
        public bool Abort(string reason)
        {
            if (State != HandoffState.Connecting) return false;
            Reject(reason ?? "aborted");
            return true;
        }

        /// <summary>
        /// Returns to <see cref="HandoffState.Idle"/> so another handoff may start. Called after the
        /// old connection has been released, or after a failure has been handled by the policy.
        /// </summary>
        public void Reset()
        {
            State = HandoffState.Idle;
            TargetPeerId = 0;
            TargetBackendIndex = -1;
            TargetGeneration = 0;
        }

        private bool Reject(string reason)
        {
            FailureReason = reason;
            State = HandoffState.Failed;
            TargetBackendIndex = -1;
            OnFailed?.Invoke(reason);
            return false;
        }
    }
}
