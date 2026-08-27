// [NetShift LLAPI]
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    [CreateAssetMenu(fileName = "NetShiftPrefabDatabase", menuName = "NetShift/Prefab Database")]
    public class NetShiftPrefabDatabase : ScriptableObject
    {
        // Written by the scanner in ASSET GUID order, which is the order that decides the ids:
        // slot i holds the prefab whose NetShiftEntity.PrefabId is NetShiftPrefabManifest.FirstIndex
        // + i. The registry still resolves through an id -> slot map rather than indexing this
        // array directly, so a database whose order and whose stamped ids have drifted apart
        // reports a duplicate id instead of silently spawning the wrong prefab.
        [Tooltip("Network prefabs in asset-GUID order. Slot i is manifest index i+1, which is what NetShiftEntity.PrefabId is stamped with.")]
        public GameObject[] Prefabs = new GameObject[0];

        /// <summary>
        /// The asset GUID of <c>Prefabs[i]</c>, baked by the scanner.
        ///
        /// It is here and not on the NetShiftEntity because the manifest hash needs it once, at
        /// startup, off the database - while a serialized field on the entity would be copied into
        /// every one of thousands of pooled instances at runtime for a value nothing reads there.
        ///
        /// The manifest hash is over (index, GUID) pairs, and the GUID is what makes it identify
        /// ASSETS: with an index for an id, the id itself carries no information about which prefab
        /// it is, and two builds that number the same prefabs differently have to disagree. Prefab
        /// names would not do - two assets called Crate in two folders are one name.
        /// </summary>
        [Tooltip("Asset GUID of each prefab, parallel to Prefabs. Feeds the connect-time manifest hash.")]
        public string[] PrefabGuids = new string[0];
    }
}
