// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;
using System.Runtime.InteropServices;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    public enum PlayerConnectionState : byte
    {
        Active = 0,
        Disconnected = 1,
        Abandoned = 2
    }

    /// <summary>
    /// Represents a persistent player session, decoupled from the underlying transport connection.
    /// This is an unmanaged, zero-GC struct.
    ///
    /// Named ...Session rather than NetShiftPlayer because HLAPI's
    /// <c>NetShiftPlayer&lt;TInput,TState&gt;</c> - the possessing controller a game subclasses - is
    /// a completely unrelated type. The two shared a name AND a filename, and because their arity
    /// differs the compiler never had cause to complain about it.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NetShiftPlayerSession
    {
        /// <summary>
        /// The ephemeral socket identifier of the player's current network connection. Drops when the network drops.
        /// </summary>
        public uint ConnectionId;

        /// <summary>
        /// The persistent, unique identifier for this player (e.g., SteamID, HWID). This persists across disconnects.
        /// </summary>
        public ulong PlayerId;

        /// <summary>
        /// A secure token verifying the session validity across reconnects.
        /// </summary>
        public Guid SessionToken;
        
        /// <summary>
        /// The NetShiftEntity ID that this player has Input Authority over.
        /// </summary>
        public uint ControlledEntityId; // The entity the server routes input to
        
        /// <summary>
        /// The current network state of the player session.
        /// </summary>
        public PlayerConnectionState Status;
        public uint DisconnectedAtTick;
        
        public byte TeamId;
        public ushort PingMs;

        public bool IsValid => PlayerId != 0;
    }

}
