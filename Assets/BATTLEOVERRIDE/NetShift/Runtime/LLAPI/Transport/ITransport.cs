// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System;
using System.Collections.Generic;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Transport
{

    public interface ITransport : IDisposable
    {

        /// <summary>
        /// Starts listening for incoming connections. The Transport is responsible for knowing its own IP and Port bindings.
        /// </summary>
        void StartServer();

        /// <summary>
        /// Initiates a connection to a remote server. The Transport is responsible for knowing its target endpoint.
        /// </summary>
        void ConnectClient();

        void Shutdown();

        bool IsActive { get; }

        void Poll(List<TransportEvent> events);

        void Send(uint connectionId, ArraySegment<byte> data, SendMode mode);

        /// <summary>
        /// Sends data using a pre-allocated buffer that the transport takes ownership of.
        /// The caller must have rented the buffer from ArrayPool&lt;byte&gt;.Shared.
        /// For transports that copy data internally (e.g., UDP), the buffer is returned
        /// to ArrayPool after the internal copy. For in-process transports (e.g., MemoryTransport),
        /// the buffer is passed directly to the receiver without copying.
        /// </summary>
        void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode);

        void Broadcast(ArraySegment<byte> data, SendMode mode);

        void Disconnect(uint connectionId);

        /// <summary>
        /// Returns the round-trip time to the given connection, in SECONDS (not
        /// milliseconds). This is a load-bearing contract: NetShiftServer's
        /// anti-lag-switch rewind clamp divides this value by 2 and by
        /// Time.fixedDeltaTime to compute a tick offset, so an implementation that
        /// returns milliseconds silently disables that clamp for every client of this
        /// transport.
        /// </summary>
        float GetRoundTripTime(uint connectionId);

        float GetPacketLoss(uint connectionId);

        void SetConnectionToken(uint connectionId, object token);

        object GetConnectionToken(uint connectionId);

        /// <summary>
        /// Returns the identity this transport itself asserts for connectionId, if any - e.g. a
        /// SteamID from Steam networking, or the client_id embedded in a validated netcode.io
        /// connect token. Null means the transport asserts nothing (Memory/loopback, or a backend
        /// not wired for identity), and the caller must fall back to whatever the client claims at
        /// the application layer - which is not a security hole for transports like that, since
        /// e.g. shard auth already validates identity at the application layer via
        /// Mac (and PasswordProof) and never trusted the transport for it.
        /// </summary>
        AssertedIdentity? GetAssertedIdentity(uint connectionId);

        string TransportName { get; }
    }
}
