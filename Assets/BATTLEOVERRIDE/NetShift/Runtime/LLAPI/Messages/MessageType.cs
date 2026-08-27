// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{

    public enum MessageType : ushort
    {
        Welcome = 2,
        Kicked = 6,
        Ack = 7,
        Ping = 8,
        Pong = 9,
        Auth = 10,
        ShardChallenge = 11,

        // Host migration and server transfer. See wire::ids in NetShiftCore/src/wire/mod.rs -
        // that table is the only copy, and WireProtocolOwnershipTests walks this enum against it.
        SuccessionDesignate = 12,
        SuccessionReady = 13,
        SuccessionList = 14,
        Handoff = 15,
        /// <summary>
        /// Authority to peer, on a tick cadence. Gives host-loss detection something to measure:
        /// snapshots are skipped when the world is idle and pings are wall-clock gated, so without
        /// this a healthy but quiet host is indistinguishable from a dead one.
        /// </summary>
        Heartbeat = 16,

        NetShiftEntitySpawn = 32,
        NetShiftEntityDespawn = 33,
        NetShiftEntityControllerChange = 34,
        NetShiftEntityOwnershipChange = 35,

        Input = 64,
        StateSnapshot = 65,
        StateSnapshotDelta = 66,
        ShardStatePayload = 67,
        HitValidationRequest = 68,
        HitValidationResponse = 69,
        StateSnapshotDeltaFragment = 70,
        ShardEntitySpawnRequest = 71,

        GameEvent = 112,
        UserDefined = 128,
    }
}

