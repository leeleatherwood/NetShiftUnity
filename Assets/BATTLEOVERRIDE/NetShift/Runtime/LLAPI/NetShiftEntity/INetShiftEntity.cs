// [NetShift LLAPI]
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Entities
{
    /// <summary>
    /// LLAPI contract for a network entity. The HLAPI's NetShiftEntity implements this.
    /// </summary>
    public interface INetShiftEntity
    {
        uint NetShiftEntityId { get; set; }
        string NetShiftEntityType { get; set; }
        uint PrefabId { get; set; }
        ulong ControllerId { get; set; }
        ulong OwnerId { get; set; }
        uint DomainId { get; set; }
        bool IsSpawned { get; set; }
        byte[] SpawnData { get; set; }
        object UserData { get; set; }
        bool HasController { get; }
        bool IsOwner { get; }
        bool IsController { get; }
        bool IsOwnerOrController { get; }

        /// <summary>
        /// Cached reference to the entity's prediction component.
        /// </summary>
        INetShiftEntityPrediction EntityPrediction { get; }

        NetShiftPeer Peer { get; }
        GameObject gameObject { get; }
        Transform transform { get; }
        T GetComponent<T>();
        T GetComponentInChildren<T>();

        /// <summary>
        /// Re-evaluates local control state (e.g. after authentication or controller change).
        /// </summary>
        void EvaluateControlState();

        /// <summary>
        /// Updates the entity's controller to the specified platform ID.
        /// </summary>
        void UpdateController(ulong controllerId);

        /// <summary>
        /// True if the local peer is the main server that owns this entity.
        /// </summary>
        bool IsServerMainOwner { get; }

        /// <summary>
        /// True if this entity is owned by the local shard.
        /// </summary>
        bool IsShardOwner { get; }

        /// <summary>
        /// Grants Input Authority to the specified controller.
        /// Only valid on the Main Server.
        /// </summary>
        void AssignControl(ulong controllerId);

        /// <summary>
        /// Revokes Input Authority from the current controller.
        /// </summary>
        void RevokeControl();

        /// <summary>
        /// Sets the controller ID directly (used by server for internal state updates).
        /// </summary>
        void InternalSetController(ulong newControllerId);

        /// <summary>
        /// Client-side despawn: cleans up and returns the entity to the pool.
        /// </summary>
        void ClientDespawn();

        /// <summary>
        /// Client-side initialization: assigns the entity ID, controller, and registers with the peer.
        /// </summary>
        void ClientInitialize(NetShiftPeer peer, uint entityId, ulong controllerId);
    }
}
