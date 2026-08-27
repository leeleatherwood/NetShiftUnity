// [NetShift LLAPI]
using System;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Recording
{
    /// <summary>Mirror of <c>transport::recording::PacketDirection</c>.</summary>
    public enum RecordingEntryDirection : byte
    {
        Inbound = 0,
        Outbound = 1,
        StateHash = 2,
        PeerConnected = 3,
        PeerDisconnected = 4,
    }

    /// <summary>
    /// One entry read back from a loaded recording. <see cref="Tick"/> is exact for
    /// <see cref="RecordingEntryDirection.Outbound"/> entries and a best-effort arrival stamp for
    /// everything else - see the tick-vs-wall-clock note on <c>transport::recording</c> in the
    /// native crate.
    /// </summary>
    public readonly struct RecordingEntry
    {
        public readonly RecordingEntryDirection Direction;
        public readonly uint Tick;
        public readonly ulong WallTimeMicros;
        public readonly uint ConnectionId;
        public readonly byte ChannelId;
        public readonly byte[] Payload;

        public RecordingEntry(RecordingEntryDirection direction, uint tick, ulong wallTimeMicros,
            uint connectionId, byte channelId, byte[] payload)
        {
            Direction = direction;
            Tick = tick;
            WallTimeMicros = wallTimeMicros;
            ConnectionId = connectionId;
            ChannelId = channelId;
            Payload = payload;
        }
    }

    /// <summary>
    /// A recording loaded from disk through the Rust-owned format
    /// (<c>NetShiftCore/src/transport/recording.rs</c>). There is deliberately no managed parser
    /// for the on-disk bytes here - every accessor calls through to the native side, which is what
    /// actually understands the format. See the comment block above the recording exports in
    /// <see cref="NetShiftCoreNative"/> for why.
    /// </summary>
    public sealed unsafe class LoadedRecording : IDisposable
    {
        // Comfortably above the true wire ceiling documented in NetShiftCore's security pipeline
        // (SecurityPipeline::MAX_PACKET_RECEIVED_BYTES, 96 KiB) - large enough that a single call
        // per entry is enough and no "ask again with a bigger buffer" dance is needed in practice.
        private const int PayloadScratchCapacity = 128 * 1024;

        private ulong handle;
        private readonly byte[] payloadScratch = new byte[PayloadScratchCapacity];

        public uint FormatVersion { get; }
        public int AbiVersion { get; }
        public uint PrefabManifestHash { get; }
        public ulong CreatedUnixMillis { get; }
        public int EntryCount { get; }

        /// <summary>
        /// One past the highest tick any entry carries, or 0 for an empty recording. There is no
        /// stored "total ticks" field in the format (it captures packets, not a fixed-length
        /// timeline) - this is derived once at load time by scanning every entry, which is cheap
        /// enough for a tool/test workload and not something a hot path ever calls.
        /// </summary>
        public uint TotalTicks { get; }

        /// <summary>Distinct connection ids seen in a <see cref="RecordingEntryDirection.PeerConnected"/> entry.</summary>
        public int PlayerCount { get; }

        private LoadedRecording(ulong handle)
        {
            this.handle = handle;

            uint formatVersion;
            int abiVersion;
            uint prefabManifestHash;
            ulong createdUnixMillis;
            NetShiftCoreNative.netshift_recording_loaded_header(
                handle, &formatVersion, &abiVersion, &prefabManifestHash, &createdUnixMillis);

            FormatVersion = formatVersion;
            AbiVersion = abiVersion;
            PrefabManifestHash = prefabManifestHash;
            CreatedUnixMillis = createdUnixMillis;
            EntryCount = NetShiftCoreNative.netshift_recording_loaded_entry_count(handle);

            uint maxTick = 0;
            var seenPlayers = new System.Collections.Generic.HashSet<uint>();
            for (int i = 0; i < EntryCount; i++)
            {
                var entry = GetEntry(i);
                if (entry.Tick > maxTick) maxTick = entry.Tick;
                if (entry.Direction == RecordingEntryDirection.PeerConnected)
                    seenPlayers.Add(entry.ConnectionId);
            }
            TotalTicks = EntryCount > 0 ? maxTick + 1 : 0;
            PlayerCount = seenPlayers.Count;
        }

        /// <summary>Loads a recording from <paramref name="path"/>. Throws if the file is missing,
        /// not a NetShift recording, or truncated/malformed.</summary>
        public static LoadedRecording Load(string path)
        {
            if (!NetShiftCoreNative.IsBound)
                throw new InvalidOperationException("NetShiftCoreNative is not bound - cannot load a recording.");

            byte[] pathBytes = System.Text.Encoding.UTF8.GetBytes(path);
            ulong handle;
            fixed (byte* pathPtr = pathBytes)
            {
                handle = NetShiftCoreNative.netshift_recording_load(pathPtr, pathBytes.Length);
            }
            if (handle == 0)
            {
                throw new InvalidOperationException(
                    $"Failed to load recording at '{path}' - missing file, bad magic, or a malformed entry.");
            }
            return new LoadedRecording(handle);
        }

        /// <summary>
        /// Validates this recording's header against the running build's ABI version and prefab
        /// manifest hash. A mismatch means this recording's bytes would be decoded by codecs that
        /// disagree with the ones that wrote them - replaying it anyway would produce a plausible,
        /// wrong answer, so callers should refuse rather than proceed on failure.
        /// </summary>
        public bool Validate(int runningAbiVersion, uint runningPrefabManifestHash, out string error)
        {
            byte[] errorBuf = new byte[512];
            int ok;
            fixed (byte* errorPtr = errorBuf)
            {
                ok = NetShiftCoreNative.netshift_recording_loaded_validate(
                    handle, runningAbiVersion, runningPrefabManifestHash, errorPtr, errorBuf.Length);
            }
            if (ok == 1)
            {
                error = null;
                return true;
            }

            int len = Array.IndexOf(errorBuf, (byte)0);
            if (len < 0) len = errorBuf.Length;
            error = System.Text.Encoding.UTF8.GetString(errorBuf, 0, len);
            return false;
        }

        public RecordingEntry GetEntry(int index)
        {
            byte direction = 0;
            uint tick = 0;
            ulong wallTimeMicros = 0;
            uint connectionId = 0;
            byte channelId = 0;
            int requiredLen = 0;

            int len;
            fixed (byte* scratchPtr = payloadScratch)
            {
                len = NetShiftCoreNative.netshift_recording_loaded_get_entry(
                    handle, index,
                    &direction, &tick, &wallTimeMicros, &connectionId, &channelId,
                    scratchPtr, payloadScratch.Length, &requiredLen);
            }

            if (len == -3)
            {
                throw new InvalidOperationException(
                    $"Recording entry {index}'s payload is {requiredLen} bytes, which exceeds the " +
                    $"{PayloadScratchCapacity}-byte scratch buffer.");
            }
            if (len < 0)
            {
                throw new InvalidOperationException($"Failed to read recording entry {index} (code {len}).");
            }

            byte[] payload;
            if (len == 0)
            {
                payload = Array.Empty<byte>();
            }
            else
            {
                payload = new byte[len];
                Buffer.BlockCopy(payloadScratch, 0, payload, 0, len);
            }

            return new RecordingEntry((RecordingEntryDirection)direction, tick, wallTimeMicros, connectionId, channelId, payload);
        }

        /// <summary>
        /// The desync gate's baseline: every (tick, hash) pair this recording's capture noted via
        /// <c>netshift_recording_note_state_hash</c>, ascending by tick.
        /// </summary>
        public (uint Tick, ulong Hash)[] GetStateHashSequence()
        {
            int count = NetShiftCoreNative.netshift_recording_loaded_state_hash_count(handle);
            if (count <= 0) return Array.Empty<(uint, ulong)>();

            uint[] ticks = new uint[count];
            ulong[] hashes = new ulong[count];
            int copied;
            fixed (uint* ticksPtr = ticks)
            fixed (ulong* hashesPtr = hashes)
            {
                copied = NetShiftCoreNative.netshift_recording_loaded_copy_state_hashes(handle, ticksPtr, hashesPtr, count);
            }
            if (copied < 0)
                throw new InvalidOperationException("Failed to read this recording's state-hash sequence - a malformed entry.");

            var result = new (uint, ulong)[copied];
            for (int i = 0; i < copied; i++)
                result[i] = (ticks[i], hashes[i]);
            return result;
        }

        public void Dispose()
        {
            if (handle != 0)
            {
                NetShiftCoreNative.netshift_recording_unload(handle);
                handle = 0;
            }
            GC.SuppressFinalize(this);
        }

        // A finalizer, not just IDisposable, because a forgotten Dispose() here leaks a boxed Rust
        // allocation with nothing to make it visible on the managed heap - unlike a managed leak,
        // it produces no GC pressure, so nothing would ever surface it in a profiler.
        ~LoadedRecording()
        {
            if (handle != 0)
            {
                NetShiftCoreNative.netshift_recording_unload(handle);
                handle = 0;
            }
        }
    }
}
