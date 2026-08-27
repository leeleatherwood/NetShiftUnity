// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Transport
{
    [Serializable]
    public struct MultiplexedTransportConfig
    {
        public NetShiftTransport Transport;
    }

    public class MultiplexTransport : NetShiftTransport
    {
        [SerializeField]
        [Tooltip("The list of underlying transports to multiplex.")]
        private MultiplexedTransportConfig[] _configs;

        private MultiplexedTransportConfig[] _activeConfigs;

        /// <summary>
        /// Test-only wiring hook: <see cref="_configs"/> is a SerializeField normally populated via
        /// the inspector list, with no runtime API to set it. Mirrors MemoryTransport.SetRemote.
        /// </summary>
        public void SetConfigs(MultiplexedTransportConfig[] configs)
        {
            _configs = configs;
        }

        /// <summary>
        /// Appends a backend at runtime and returns its index.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>Append-only, and that is what makes it safe.</b> Connection ids encode the backend
        /// index in their top 8 bits, so a live connection's id is only meaningful while its
        /// backend keeps the same index. Appending never moves an existing one. Reordering or
        /// removing would, which is why neither is offered — a connection whose index shifted would
        /// silently start routing to a different backend, and every symptom of that reads as packet
        /// loss.
        /// </para>
        /// <para>
        /// Exists for the handoff overlap window: a client migrating to a new authority needs a
        /// second live attachment, and the transport type it needs is not known until the handoff
        /// credential names it — a direct-UDP host may hand off to a relay-hosted backup. Requiring
        /// the slot to be pre-configured in the inspector would mean guessing at authoring time
        /// which transports a session might migrate across.
        /// </para>
        /// </remarks>
        public int AddBackend(NetShiftTransport transport)
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));
            if (transport == this)
            {
                throw new InvalidOperationException(
                    "[MultiplexTransport] Infinite recursion: MultiplexTransport cannot be a child of itself.");
            }

            var configs = _activeConfigs ?? _configs ?? Array.Empty<MultiplexedTransportConfig>();
            if (configs.Length >= MaxTransports)
            {
                throw new InvalidOperationException(
                    $"[MultiplexTransport] Cannot exceed {MaxTransports} backends - the connection id " +
                    "reserves 8 bits for the index.");
            }

            var grown = new MultiplexedTransportConfig[configs.Length + 1];
            Array.Copy(configs, grown, configs.Length);
            grown[configs.Length] = new MultiplexedTransportConfig { Transport = transport };

            // Both arrays move together. _configs is the authoring list and _activeConfigs is what
            // routing reads; leaving the latter stale would add a backend the router cannot see.
            _configs = grown;
            if (_activeConfigs != null) _activeConfigs = grown;

            return configs.Length;
        }

        // Pre-allocate capacity for 1024 events to prevent resizing allocations during warmup.
        // 1024 was chosen as a conservative upper bound for network events expected in a single frame
        // across all child transports, preventing frame-rate stutters from list resizing during peak spikes.
        private const int InitialPollBufferCapacity = 1024;
        private readonly List<TransportEvent> _tempList = new List<TransportEvent>(InitialPollBufferCapacity);

        // The NetShift ConnectionId is a 32-bit unsigned integer (uint).
        // We partition these 32 bits to multiplex multiple transports:
        // [ 8 bits: Transport Index ] [ 24 bits: Internal Connection ID ]
        // This allows up to 256 child transports, and up to 16,777,215 connections per transport.

        // 8 bits reserved for the transport index (0-255)
        private const int TransportIndexBits = 8;
        // 24 bits reserved for the child transport's internal connection ID
        private const int InternalIdBits = 24;
        // 0x00FFFFFF is a mask that keeps only the lowest 24 bits
        private const uint InternalIdMask = 0x00FFFFFF;

        private const int MaxTransports = 1 << TransportIndexBits; // 256
        private const int MaxTransportIndex = MaxTransports - 1;   // 255

        public override bool IsReady
        {
            get
            {
                var configs = _activeConfigs ?? _configs;
                if (configs == null || configs.Length == 0) return true;
                for (int i = 0; i < configs.Length; i++)
                {
                    var transport = configs[i].Transport;
                    if (transport == this) continue; // Anti-recursion
                    if (transport != null && !transport.IsReady) return false;
                }
                return true;
            }
        }

        public override bool IsActive
        {
            get
            {
                var configs = _activeConfigs ?? _configs;
                if (configs == null) return false;
                for (int i = 0; i < configs.Length; i++)
                {
                    var transport = configs[i].Transport;
                    if (transport == this) continue; // Anti-recursion
                    if (transport != null && transport.IsActive) return true;
                }
                return false;
            }
        }

        public override string TransportName => "MultiplexTransport";

        private bool TryEncodeConnectionId(int transportIndex, uint internalId, out uint encodedId)
        {
            encodedId = 0;
            if (transportIndex < 0 || transportIndex > MaxTransportIndex)
            {
                Debug.LogError($"[MultiplexTransport] Cannot encode ID for transport index {transportIndex} (max {MaxTransports}). Dropping event.");
                return false;
            }
            
            if ((internalId & ~InternalIdMask) != 0)
            {
                Debug.LogError($"[MultiplexTransport] Child transport {transportIndex} generated an ID ({internalId}) exceeding the 24-bit limit. Dropping event.");
                return false;
            }
            
            encodedId = (uint)(transportIndex << InternalIdBits) | (internalId & InternalIdMask);
            return true;
        }

        private (int transportIndex, uint internalId) DecodeConnectionId(uint multiplexId)
        {
            int transportIndex = (int)(multiplexId >> InternalIdBits);
            uint internalId = multiplexId & InternalIdMask;
            return (transportIndex, internalId);
        }

        public override void StartServer()
        {
            // Cache the configs to prevent runtime array mutations from breaking ID routing
            _activeConfigs = _configs != null ? (MultiplexedTransportConfig[])_configs.Clone() : Array.Empty<MultiplexedTransportConfig>();
            
            for (int i = 0; i < _activeConfigs.Length; i++)
            {
                var config = _activeConfigs[i];
                if (config.Transport == this)
                {
                    Debug.LogError("[MultiplexTransport] Infinite recursion detected: MultiplexTransport cannot be assigned as a child of itself!");
                    continue;
                }
                
                if (config.Transport != null)
                {
                    config.Transport.StartServer();
                }
            }
        }

        /// <summary>
        /// Connects on a single named backend, leaving any others untouched.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Multiplexing is <b>not</b> a server-only concept, and an earlier revision of this class
        /// claimed it was. It is peer-level: "this peer has more than one transport attachment, and
        /// connection ids are namespaced by which attachment". A server has several because it
        /// accepts on several backends. A client has two, briefly, during a host-migration or
        /// server-transfer handoff — it must be connected to the new authority *before* it leaves
        /// the old one, or the gap is visible
        /// (<c>docs/NetShift_Migration_And_Transfer_Plan.md</c> §1.2).
        /// </para>
        /// <para>
        /// The defect this class actually had was <c>ConnectClient()</c> silently selecting
        /// <c>_activeConfigs[0]</c> and calling it a convention — an unstated arbitrary choice, not
        /// the plurality of transports. So the fix is to make the caller name the backend rather
        /// than to forbid the case. The two handoff connections may even be different transport
        /// types: migrating from a direct-UDP host to a relay-hosted backup is legitimate, and the
        /// credential that addresses each is transport-specific.
        /// </para>
        /// </remarks>
        /// <param name="transportIndex">Index into the configured backend list.</param>
        public void ConnectClient(int transportIndex)
        {
            _activeConfigs = _configs != null
                ? (MultiplexedTransportConfig[])_configs.Clone()
                : Array.Empty<MultiplexedTransportConfig>();

            if (transportIndex < 0 || transportIndex >= _activeConfigs.Length)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(transportIndex),
                    $"No backend at index {transportIndex}; {_activeConfigs.Length} are configured.");
            }

            var transport = _activeConfigs[transportIndex].Transport;
            if (transport == this)
            {
                throw new InvalidOperationException(
                    "[MultiplexTransport] Infinite recursion: MultiplexTransport cannot be a child of itself.");
            }
            if (transport == null)
            {
                throw new InvalidOperationException(
                    $"[MultiplexTransport] The backend at index {transportIndex} is null.");
            }

            transport.ConnectClient();
        }

        /// <summary>
        /// Connects on the only configured backend. Throws when there is more than one, because
        /// then there is no such thing as "the" backend and picking one silently is the defect this
        /// overload exists to prevent — see <see cref="ConnectClient(int)"/>.
        /// </summary>
        public override void ConnectClient()
        {
            var configs = _configs ?? Array.Empty<MultiplexedTransportConfig>();
            if (configs.Length != 1)
            {
                throw new InvalidOperationException(
                    $"MultiplexTransport.ConnectClient() is ambiguous with {configs.Length} backends configured. " +
                    "Call ConnectClient(int transportIndex) and name the one to connect on.");
            }
            ConnectClient(0);
        }

        public override void Shutdown()
        {
            var configs = _activeConfigs ?? _configs;
            if (configs != null)
            {
                for (int i = 0; i < configs.Length; i++)
                {
                    var transport = configs[i].Transport;
                    if (transport == this) continue; // Anti-recursion
                    
                    if (transport != null)
                    {
                        try
                        {
                            transport.Shutdown();
                        }
                        catch (Exception ex)
                        {
                            Debug.LogException(ex);
                        }
                    }
                }
            }

            // Clear active config state to release references and allow editor config changes to apply next start
            _activeConfigs = null;
        }

        public override void Poll(List<TransportEvent> events)
        {
            events.Clear();
            var configs = _activeConfigs;
            if (configs == null) return;

            for (int i = 0; i < configs.Length; i++)
            {
                var transport = configs[i].Transport;
                if (transport == this) continue; // Anti-recursion
                if (transport == null || !transport.IsActive) continue;

                _tempList.Clear();
                try
                {
                    transport.Poll(_tempList);
                }
                catch (Exception ex)
                {
                    // If the child transport crashed, ensure we don't leak rented ArrayPool buffers
                    for (int j = 0; j < _tempList.Count; j++)
                    {
                        _tempList[j].Dispose();
                    }
                    _tempList.Clear();
                    Debug.LogException(ex);
                    continue; // Keep the rest of the server alive
                }

                for (int j = 0; j < _tempList.Count; j++)
                {
                    var evt = _tempList[j];
                    if (TryEncodeConnectionId(i, evt.ConnectionId, out uint encodedId))
                    {
                        evt.ConnectionId = encodedId;
                        events.Add(evt);
                    }
                    else
                    {
                        // Safely drop the un-routable event to prevent ArrayPool leaks
                        evt.Dispose();
                    }
                }
            }
        }

        public override void Send(uint connectionId, ArraySegment<byte> data, SendMode mode)
        {
            (int index, uint innerId) = DecodeConnectionId(connectionId);
            var configs = _activeConfigs;
            if (configs != null && index >= 0 && index < configs.Length)
            {
                var transport = configs[index].Transport;
                if (transport == this) return; // Anti-recursion
                
                if (transport != null)
                {
                    transport.Send(innerId, data, mode);
                }
            }
        }

        public override void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
        {
            (int index, uint innerId) = DecodeConnectionId(connectionId);
            var configs = _activeConfigs;
            if (configs != null && index >= 0 && index < configs.Length)
            {
                var transport = configs[index].Transport;
                if (transport != null && transport != this)
                {
                    transport.SendOwned(innerId, ownedBuffer, length, mode);
                    return;
                }
            }
            // If we couldn't forward it, we must return the buffer to prevent a leak
            System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
        }

        public override void Broadcast(ArraySegment<byte> data, SendMode mode)
        {
            var configs = _activeConfigs;
            if (configs == null) return;
            for (int i = 0; i < configs.Length; i++)
            {
                var transport = configs[i].Transport;
                if (transport == this) continue; // Anti-recursion
                
                if (transport != null && transport.IsActive)
                {
                    transport.Broadcast(data, mode);
                }
            }
        }

        public override void Disconnect(uint connectionId)
        {
            (int index, uint innerId) = DecodeConnectionId(connectionId);
            var configs = _activeConfigs;
            if (configs != null && index >= 0 && index < configs.Length)
            {
                var transport = configs[index].Transport;
                if (transport == this) return; // Anti-recursion
                
                if (transport != null)
                {
                    transport.Disconnect(innerId);
                }
            }
        }

        public override float GetRoundTripTime(uint connectionId)
        {
            (int index, uint innerId) = DecodeConnectionId(connectionId);
            var configs = _activeConfigs;
            if (configs != null && index >= 0 && index < configs.Length)
            {
                var transport = configs[index].Transport;
                if (transport == this) return 0f; // Anti-recursion
                
                if (transport != null)
                {
                    return transport.GetRoundTripTime(innerId);
                }
            }
            return 0f;
        }

        public override float GetPacketLoss(uint connectionId)
        {
            (int index, uint innerId) = DecodeConnectionId(connectionId);
            var configs = _activeConfigs;
            if (configs != null && index >= 0 && index < configs.Length)
            {
                var transport = configs[index].Transport;
                if (transport == this) return 0f; // Anti-recursion
                
                if (transport != null)
                {
                    return transport.GetPacketLoss(innerId);
                }
            }
            return 0f;
        }

        public override AssertedIdentity? GetAssertedIdentity(uint connectionId)
        {
            (int index, uint innerId) = DecodeConnectionId(connectionId);
            var configs = _activeConfigs;
            if (configs != null && index >= 0 && index < configs.Length)
            {
                var transport = configs[index].Transport;
                if (transport == this) return null; // Anti-recursion

                if (transport != null)
                {
                    return transport.GetAssertedIdentity(innerId);
                }
            }
            return null;
        }

        public override void SetConnectionToken(uint connectionId, object token)
        {
            (int index, uint innerId) = DecodeConnectionId(connectionId);
            var configs = _activeConfigs;
            if (configs != null && index >= 0 && index < configs.Length)
            {
                var transport = configs[index].Transport;
                if (transport == this) return; // Anti-recursion
                
                if (transport != null)
                {
                    transport.SetConnectionToken(innerId, token);
                }
            }
        }

        public override object GetConnectionToken(uint connectionId)
        {
            (int index, uint innerId) = DecodeConnectionId(connectionId);
            var configs = _activeConfigs;
            if (configs != null && index >= 0 && index < configs.Length)
            {
                var transport = configs[index].Transport;
                if (transport == this) return null; // Anti-recursion
                
                if (transport != null)
                {
                    return transport.GetConnectionToken(innerId);
                }
            }
            return null;
        }

        public override void Dispose()
        {
            // Capture active configs before Shutdown clears them
            var activeConfigs = _activeConfigs;

            // Call base.Dispose() which internally triggers Shutdown() and sets _activeConfigs = null
            base.Dispose();

            // Dispose only the active transports that were running, or fall back to all configured ones
            var configsToDispose = activeConfigs ?? _configs;
            if (configsToDispose != null)
            {
                for (int i = 0; i < configsToDispose.Length; i++)
                {
                    var transport = configsToDispose[i].Transport;
                    if (transport == this) continue; // Anti-recursion
                    
                    if (transport != null)
                    {
                        try
                        {
                            transport.Dispose();
                        }
                        catch (Exception ex)
                        {
                            Debug.LogException(ex);
                        }
                    }
                }
            }
        }
    }
}
