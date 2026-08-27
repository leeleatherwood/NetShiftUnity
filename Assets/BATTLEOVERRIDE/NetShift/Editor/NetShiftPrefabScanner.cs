#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.Editor
{
    [InitializeOnLoad]
    public class NetShiftPrefabScanner : IPreprocessBuildWithReport
    {
        public int callbackOrder => 0;

        static NetShiftPrefabScanner()
        {
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode)
            {
                ScanAndBuildDatabase();
            }
        }

        public void OnPreprocessBuild(BuildReport report)
        {
            ScanAndBuildDatabase();
        }

        /// <summary>
        /// Stamps every network prefab with its manifest index and rebuilds the runtime database.
        ///
        /// The index is a prefab's position in the GUID-sorted set of network prefabs, assigned by
        /// <see cref="NetShiftPrefabManifest.AssignIndices"/> - the same code a unit test drives, so
        /// the rule that decides ids is not a second implementation living in an editor callback.
        ///
        /// This cannot fail. It used to be able to: ids were an FNV-1a/32 hash of the asset GUID,
        /// which could in principle collide, and the scan then REFUSED to build - leaving a
        /// developer to reissue the GUID of an asset possibly referenced from dozens of scenes.
        /// Sequential indices cannot collide, so the check, the error, the play-mode abort and the
        /// BuildFailedException are all gone rather than kept as a formality.
        /// </summary>
        [MenuItem("NetShift/Scan and Build Prefab Database")]
        public static void ScanAndBuildDatabase()
        {
            string[] guids = AssetDatabase.FindAssets("t:Prefab");

            var prefabsByGuid = new Dictionary<string, GameObject>();

            foreach (string guid in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);

                if (prefab != null && prefab.GetComponent<NetShiftEntity>() != null)
                {
                    prefabsByGuid[NetShiftPrefabManifest.NormalizeGuid(guid)] = prefab;
                }
            }

            // Sort by GUID and number from 1. The array order is no longer cosmetic - it IS the id
            // assignment - but it is still stable across machines and builds, because a GUID does
            // not change when an asset is renamed or moved.
            var manifest = NetShiftPrefabManifest.AssignIndices(prefabsByGuid.Keys.ToList());

            var orderedPrefabs = new GameObject[manifest.Count];
            var orderedGuids = new string[manifest.Count];

            for (int i = 0; i < manifest.Count; i++)
            {
                var prefab = prefabsByGuid[manifest[i].Guid];
                orderedPrefabs[i] = prefab;
                orderedGuids[i] = manifest[i].Guid;

                var identity = prefab.GetComponent<NetShiftEntity>();
                if (identity.PrefabId != manifest[i].Id)
                {
                    identity.PrefabId = manifest[i].Id;
                    EditorUtility.SetDirty(prefab);
                }
            }

            AssetDatabase.SaveAssets();

            // Locate or create the database
            string dbPath = "Assets/Resources/NetShiftPrefabDatabase.asset";
            NetShiftPrefabDatabase db = AssetDatabase.LoadAssetAtPath<NetShiftPrefabDatabase>(dbPath);

            if (db == null)
            {
                if (!AssetDatabase.IsValidFolder("Assets/Resources"))
                {
                    AssetDatabase.CreateFolder("Assets", "Resources");
                }
                db = ScriptableObject.CreateInstance<NetShiftPrefabDatabase>();
                AssetDatabase.CreateAsset(db, dbPath);
            }

            db.Prefabs = orderedPrefabs;
            db.PrefabGuids = orderedGuids;
            EditorUtility.SetDirty(db);
            AssetDatabase.SaveAssets();

            // Logged so two builds can be compared by eye. A peer is refused at connect when this
            // number does not match the server's, and since an id is now a position rather than
            // something derived from the asset, this is the ONLY thing that makes an id mean the
            // same prefab on both sides - so it is the first thing to check when a player reports
            // "prefab database mismatch".
            uint manifestHash = NetShiftPrefabManifest.ComputeManifestHash(manifest);

            Debug.Log($"[NetShift] Prefab scan complete. Built database with {db.Prefabs.Length} prefabs. Manifest hash 0x{manifestHash:X8}.");
        }
    }
}
#endif
