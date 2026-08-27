// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Transport
{
    public abstract class NetShiftTransport : MonoBehaviour, ITransport
    {
        public virtual bool IsReady => true;

        public abstract bool IsActive { get; }
        public abstract string TransportName { get; }

        public abstract void StartServer();
        public abstract void ConnectClient();
        public abstract void Shutdown();

        public abstract void Poll(List<TransportEvent> events);
        public abstract void Send(uint connectionId, ArraySegment<byte> data, SendMode mode);

        public virtual void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
        {
            Send(connectionId, new ArraySegment<byte>(ownedBuffer, 0, length), mode);
            System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
        }
        public abstract void Broadcast(ArraySegment<byte> data, SendMode mode);
        public abstract void Disconnect(uint connectionId);

        public abstract float GetRoundTripTime(uint connectionId);
        public abstract float GetPacketLoss(uint connectionId);

        public abstract void SetConnectionToken(uint connectionId, object token);
        public abstract object GetConnectionToken(uint connectionId);

        /// <summary>
        /// Null by default: a purely managed transport (Memory, the simulator, Unity Relay as it
        /// stands today) asserts nothing about a connection's identity. Backends that actually can
        /// - RustNativeTransport via the netcode.io connect token, a future Steam transport via
        /// SteamNetworkingIdentity - override this.
        /// </summary>
        public virtual AssertedIdentity? GetAssertedIdentity(uint connectionId) => null;

        /// <summary>
        /// Hands this transport the owning peer's native context handle. Called by
        /// <c>NetShiftPeer.Initialize</c>, before <see cref="StartServer"/> or
        /// <see cref="ConnectClient"/>.
        ///
        /// <para>A no-op by default, and that is the right default rather than a shortcut: a purely
        /// managed transport (MemoryTransport, the simulator, every test mock) owns no native state
        /// and has nothing to do with a handle. It lives here rather than on <see cref="ITransport"/>
        /// for the same reason - putting it on the interface would make a dozen managed transports
        /// declare an empty method to say they have nothing to say.</para>
        /// </summary>
        public virtual void BindNativeContext(ulong nativeContext) { }

        public virtual void Dispose()
        {
            Shutdown();
        }
    }
}
