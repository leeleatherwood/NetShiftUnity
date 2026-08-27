// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    /// <summary>
    /// LLAPI contract for prefab management. The HLAPI's NetShiftPrefabRegistry implements this.
    /// </summary>
    public interface INetShiftPrefabRegistry
    {
        void Initialize();

        /// <summary>
        /// Hash over every id-to-name pair this registry knows about, sent by the client in
        /// <c>AuthMessage.PrefabManifestHash</c> and compared by the server in its auth handler.
        /// Two peers agreeing on this number agree on what every prefab id means.
        ///
        /// Returns 0 when the registry has no prefab database, which the server reads as "nothing
        /// to validate" and skips the check - the same convention
        /// <c>NetShiftServerConfig.RequiredClientVersion == 0</c> uses to disable the version gate.
        ///
        /// Must be readable WITHOUT <see cref="Initialize"/> having been called: the server
        /// compares it inside the auth handler and cannot assume the ordering.
        /// </summary>
        uint ManifestHash { get; }

        INetShiftEntity GetPooled(uint prefabId);
        void ReturnPooled(uint prefabId, INetShiftEntity entity);
        void RecreateInPool(uint prefabId);
        void Clear();
    }
}
