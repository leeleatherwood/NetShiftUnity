// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Recording
{
    /// <summary>
    /// Replays a <see cref="LoadedRecording"/> through the real, unmodified
    /// <c>NetShiftServer</c> by implementing <see cref="ITransport"/> as a synthetic event source -
    /// the seam docs/NetShift_Replay_And_Desync_Gate_Plan.md calls out as worth keeping from the
    /// deleted input-replay model.
    ///
    /// What is replayed is different now. The old model reconstructed an application-level
    /// <c>InputBatchMessage</c> from a per-entity command slice it had recorded, which discarded
    /// <c>entityId</c>/<c>tick</c>/<c>subTickOffset</c> and never emitted the auth message needed
    /// to pass the ownership check - it never worked end to end. This replays the exact
    /// <see cref="RecordingEntryDirection.Inbound"/> wire bytes the server actually received, below
    /// the security filters, so a byte the pipeline dropped or a client that got kicked shows up
    /// here exactly as it did live. <see cref="RecordingEntryDirection.Outbound"/> and
    /// <see cref="RecordingEntryDirection.StateHash"/> entries are not fed back in as input - the
    /// first is what the server itself is about to reproduce, and the second is what the desync
    /// gate compares the reproduction against.
    /// </summary>
    public sealed class PlaybackTransport : ITransport
    {
        private readonly LoadedRecording recording;
        private int nextEntryIndex;
        private uint currentTick;
        private bool isActive;

        public PlaybackTransport(LoadedRecording recording)
        {
            this.recording = recording ?? throw new ArgumentNullException(nameof(recording));
        }

        public bool IsActive => isActive;

        public bool IsFinished => nextEntryIndex >= recording.EntryCount;

        public uint CurrentTick => currentTick;

        public string TransportName => "PlaybackTransport";

        public void StartServer()
        {
            nextEntryIndex = 0;
            currentTick = 0;
            isActive = true;
        }

        public void ConnectClient()
        {
            throw new NotSupportedException("PlaybackTransport is server-only. Use StartServer() to begin playback.");
        }

        public void Shutdown()
        {
            isActive = false;
        }

        public void Poll(List<TransportEvent> events)
        {
            events.Clear();
            if (!isActive || IsFinished)
                return;

            // Entries are in capture order, which is non-decreasing by tick: outbound entries
            // carry the exact tick the packer was broadcasting for, and inbound/lifecycle entries
            // carry the most recently noted tick at the moment they arrived - both are stamped by
            // a note-tick sequence that only ever moves forward. So a single forward scan, stopping
            // at the first entry whose tick is still in the future, is enough; there is no need to
            // re-derive "everything at this tick" the way the old format's binary search did.
            while (nextEntryIndex < recording.EntryCount)
            {
                var entry = recording.GetEntry(nextEntryIndex);
                if (entry.Tick > currentTick)
                    break;

                switch (entry.Direction)
                {
                    case RecordingEntryDirection.PeerConnected:
                        events.Add(TransportEvent.Connected(entry.ConnectionId));
                        break;

                    case RecordingEntryDirection.PeerDisconnected:
                        events.Add(TransportEvent.Disconnected(entry.ConnectionId));
                        break;

                    case RecordingEntryDirection.Inbound:
                        events.Add(TransportEvent.DataReceived(entry.ConnectionId, RentCopy(entry.Payload)));
                        break;

                        // Outbound / StateHash: not replayed as input to the server.
                }

                nextEntryIndex++;
            }

            currentTick++;
        }

        // TransportEvent.Dispose() returns its Data.Array to ArrayPool<byte>.Shared once the
        // server has processed it, so the bytes handed to a DataReceived event must come from
        // that same pool - the recording's own backing array must not be handed out directly.
        private static ArraySegment<byte> RentCopy(byte[] payload)
        {
            byte[] copy = System.Buffers.ArrayPool<byte>.Shared.Rent(payload.Length);
            Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);
            return new ArraySegment<byte>(copy, 0, payload.Length);
        }

        public void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
        }

        public void Send(uint connectionId, ArraySegment<byte> data, SendMode mode) { }

        public void Broadcast(ArraySegment<byte> data, SendMode mode) { }

        public void Disconnect(uint connectionId) { }

        public float GetRoundTripTime(uint connectionId) => 0f;

        public float GetPacketLoss(uint connectionId) => 0f;

        public AssertedIdentity? GetAssertedIdentity(uint connectionId) => null;

        public void SetConnectionToken(uint connectionId, object token) { }
        public object GetConnectionToken(uint connectionId) => null;

        public void Reset()
        {
            nextEntryIndex = 0;
            currentTick = 0;
        }

        public void Dispose()
        {
            Shutdown();
        }
    }
}
