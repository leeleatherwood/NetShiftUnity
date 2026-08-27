// [NetShift LLAPI]
using System;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Recording
{
    /// <summary>
    /// Control surface over the native packet recorder attached to a peer's context
    /// (docs/NetShift_Replay_And_Desync_Gate_Plan.md, Phase A).
    ///
    /// Capture itself runs entirely on the Rust side, hooked at the transport layer below the
    /// security filters, and the per-tick note calls are wired into <c>NetShiftPeer</c>'s tick
    /// loop and <see cref="Core.ServerSnapshotBroadcaster"/> already. This class is only the
    /// start/stop/dump control surface - there is no managed capture logic to duplicate.
    /// </summary>
    public sealed class NetShiftRecorder
    {
        private readonly NetShiftPeer peer;

        public NetShiftRecorder(NetShiftPeer peer)
        {
            this.peer = peer ?? throw new ArgumentNullException(nameof(peer));
        }

        public bool IsActive =>
            NetShiftCoreNative.IsBound && peer.NativeContext != 0
            && NetShiftCoreNative.netshift_recording_is_active(peer.NativeContext) == 1;

        /// <summary>How many entries the active recorder currently holds, or -1 if none is active.</summary>
        public int EntryCount =>
            NetShiftCoreNative.IsBound && peer.NativeContext != 0
                ? NetShiftCoreNative.netshift_recording_entry_count(peer.NativeContext)
                : -1;

        /// <summary>
        /// Starts (or restarts) capture.
        /// </summary>
        /// <param name="ringWindowSeconds">
        /// 0 or negative captures unbounded, holding every packet until <see cref="Dump"/> or
        /// <see cref="Stop"/>. A positive value runs a ring buffer holding only the last N seconds
        /// of traffic by wall clock - the mode meant to be left on permanently, since the common
        /// case is discovering something just went wrong and wanting what led up to it.
        /// </param>
        /// <param name="prefabManifestHash">
        /// Embedded in the recording header and checked against the running build before any
        /// replay is trusted. Pass 0 if none is available.
        /// </param>
        public bool Start(float ringWindowSeconds, uint prefabManifestHash)
        {
            if (!NetShiftCoreNative.IsBound || peer.NativeContext == 0) return false;
            return NetShiftCoreNative.netshift_recording_start(peer.NativeContext, ringWindowSeconds, prefabManifestHash) == 1;
        }

        /// <summary>Stops capture and discards whatever is currently held in memory. Call
        /// <see cref="Dump"/> first if the buffer should be kept.</summary>
        public void Stop()
        {
            if (NetShiftCoreNative.IsBound && peer.NativeContext != 0)
                NetShiftCoreNative.netshift_recording_stop(peer.NativeContext);
        }

        /// <summary>Dumps everything the active recorder currently holds to <paramref name="path"/>,
        /// oldest first. Capture keeps running afterwards.</summary>
        public unsafe bool Dump(string path)
        {
            if (!NetShiftCoreNative.IsBound || peer.NativeContext == 0) return false;

            byte[] pathBytes = System.Text.Encoding.UTF8.GetBytes(path);
            fixed (byte* pathPtr = pathBytes)
            {
                return NetShiftCoreNative.netshift_recording_dump(peer.NativeContext, pathPtr, pathBytes.Length) == 1;
            }
        }
    }
}
