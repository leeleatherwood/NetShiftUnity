using BATTLEOVERRIDE.NetShift.HLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.Samples.QuickStart;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.Samples.QuickStart.EditorTools
{
    /// <summary>
    /// Generates the QuickStart scene and player prefab.
    ///
    /// The sample is two scripts, and two scripts are not something you can press Play on: the
    /// prefab has to exist, carry the right components, be in the prefab database, and be wired to
    /// a runner in a scene. That wiring is exactly the "inspector work" the line-count gate
    /// deliberately does not measure - which makes it the part most likely to be left undone and
    /// never noticed, because no gate covers it.
    ///
    /// It is generated rather than committed as a .unity/.prefab asset on purpose. Those are opaque
    /// YAML blobs full of GUIDs: a reader cannot tell from a diff what is in them, they break when a
    /// component is renamed, and batchmode Unity rewrites them. This produces the same result from
    /// code you can read, and re-running it after a rename fixes the scene instead of leaving a
    /// silently broken reference.
    /// </summary>
    public static class QuickStartSceneBuilder
    {
        private const string SampleDir = "Assets/BATTLEOVERRIDE/NetShift/Samples/QuickStart";
        private const string PrefabPath = SampleDir + "/QuickStartPlayer.prefab";
        private const string ScenePath = SampleDir + "/QuickStart.unity";

        [MenuItem("NetShift/Samples/Build QuickStart Scene")]
        public static void Build()
        {
            GameObject prefab = BuildPlayerPrefab();
            RegisterInDatabase(prefab);

            // Stamp the prefab id from the asset GUID and rebuild the manifest. Without this the
            // prefab's id stays 0, the client cannot resolve the spawn, and the scene comes up with
            // no player and no error that explains why.
            EditorApplication.ExecuteMenuItem("NetShift/Scan and Build Prefab Database");

            BuildScene(prefab);

            Debug.Log($"[NetShift] QuickStart built. Open {ScenePath} and press Play.");
        }

        private static GameObject BuildPlayerPrefab()
        {
            var root = new GameObject("QuickStartPlayer");
            try
            {
                var capsule = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                capsule.transform.SetParent(root.transform, false);
                capsule.transform.localPosition = new Vector3(0f, 1f, 0f);
                Object.DestroyImmediate(capsule.GetComponent<Collider>()); // CharacterController is the collider

                var controller = root.AddComponent<CharacterController>();
                controller.height = 2f;
                controller.center = new Vector3(0f, 1f, 0f);

                // NetShiftEntity BEFORE the predicted behaviour: AddComponent runs Awake
                // synchronously and the behaviour resolves Identity from the entity on its own
                // GameObject, so the reverse order leaves it with no identity and no state buffer.
                root.AddComponent<NetShiftEntity>();
                root.AddComponent<QuickStartCharacter>();

                var prefab = PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
                return prefab;
            }
            finally
            {
                Object.DestroyImmediate(root);
            }
        }

        private static void RegisterInDatabase(GameObject prefab)
        {
            var db = Resources.Load<BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftPrefabDatabase>("NetShiftPrefabDatabase");
            if (db == null)
            {
                Debug.LogWarning("[NetShift] No NetShiftPrefabDatabase in Resources; the scan will create one.");
                return;
            }

            foreach (var existing in db.Prefabs)
            {
                if (existing == prefab) return;
            }

            var grown = new GameObject[db.Prefabs.Length + 1];
            db.Prefabs.CopyTo(grown, 0);
            grown[db.Prefabs.Length] = prefab;
            db.Prefabs = grown;

            EditorUtility.SetDirty(db);
            AssetDatabase.SaveAssets();
        }

        private static void BuildScene(GameObject prefab)
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.name = "Ground";
            ground.transform.localScale = new Vector3(5f, 1f, 5f);

            var netGo = new GameObject("NetShift");
            // MemoryTransport keeps the sample self-contained: host mode in one process, no sockets,
            // no connect token, no private key. Swap for RustNativeTransport for a real server.
            netGo.AddComponent<MemoryTransport>();
            var runner = netGo.AddComponent<NetShiftRunner>();
            runner.PlayerPrefab = prefab;
            netGo.AddComponent<QuickStartGame>();

            EditorSceneManager.SaveScene(scene, ScenePath);
        }
    }
}
