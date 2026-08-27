using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering.Universal;
using Unity.Tutorials.Core.Editor;
using UnityEngine.SceneManagement;
using System.Reflection;

[CreateAssetMenu(fileName = DefaultFileName, menuName = "Tutorials/" + DefaultFileName + " Instance")]
public class TutorialCallbacks : ScriptableObject
{

    public const string DefaultFileName = "TutorialCallbacks";

    public static ScriptableObject CreateAndShowAsset(string assetPath = null)
    {
        assetPath = assetPath ?? $"{TutorialEditorUtils.GetActiveFolderPath()}/{DefaultFileName}.asset";
        var asset = CreateInstance<TutorialCallbacks>();
        AssetDatabase.CreateAsset(asset, AssetDatabase.GenerateUniqueAssetPath(assetPath));
        EditorUtility.FocusProjectWindow();
        Selection.activeObject = asset;
        return asset;
    }

    public void SelectGameObjectInScene(string gameObjectName)
    {

        GameObject targetObject = GameObject.Find(gameObjectName);

        if (targetObject != null)
        {

            Selection.activeGameObject = targetObject;

            if (SceneView.lastActiveSceneView != null)
            {

            }
        }
        else
        {
            Debug.LogWarning($"GameObject not found: {gameObjectName}");
        }
    }

    public void SelectAssetinProject(string assetName)
    {
        string[] guids = AssetDatabase.FindAssets(assetName);
        if (guids.Length == 0)
        {
            Debug.LogWarning($"No asset found with name: {assetName}");
            return;
        }

        string path = AssetDatabase.GUIDToAssetPath(guids[0]);
        Object asset = AssetDatabase.LoadAssetAtPath<Object>(path);

        if (asset != null)
        {
            Selection.activeObject = asset;
            EditorUtility.FocusProjectWindow();
            EditorGUIUtility.PingObject(asset);
        }
        else
        {
            Debug.LogError($"Failed to load asset at path: {path}");
        }
    }

    public void SelectFolderInProject(string folderPath)
    {
        Object folderObject = AssetDatabase.LoadAssetAtPath<Object>(folderPath);

        if (folderObject != null)
        {
            EditorUtility.FocusProjectWindow();
            Selection.activeObject = folderObject;
        }
        else
        {
            Debug.LogError("Folder not found: " + folderPath);
        }
    }

    public void StartTutorial(Tutorial tutorial)
    {
        TutorialWindowUtils.StartTutorial(tutorial);
    }

    public void DisableGameObject(string objectName)
    {
        GameObject objectToDisable = GameObject.Find(objectName);

        if (objectToDisable != null)
        {
            objectToDisable.SetActive(false);
            Debug.Log($"GameObject '{objectName}' has been disabled.");
        }
        else
        {
            Debug.LogWarning($"GameObject '{objectName}' not found. Unable to disable.");
        }
    }

    public void EnableGameObject(string objectName)
    {
        Debug.Log("EnableGameObject ran. Looking for: " + objectName);
        GameObject objectToEnable = GameObject.FindGameObjectWithTag(objectName);

        if (objectToEnable != null)
        {
            objectToEnable.SetActive(false);
            Debug.Log($"GameObject '{objectName}' has been enabled.");
        }
        else
        {
            Debug.LogWarning($"GameObject '{objectName}' not found. Unable to enable.");
        }
    }

public void EnableChildObjects(string objectTag)
{

    GameObject objectToEnable = GameObject.FindGameObjectWithTag(objectTag);

    if (objectToEnable != null)
    {

        foreach (Transform child in objectToEnable.transform)
        {
            child.gameObject.SetActive(true);
        }
    }

}

public void FrameObjectWithTag(string objectTag)
{

    GameObject objectToFrame = GameObject.FindGameObjectWithTag(objectTag);

    if (objectToFrame != null)
    {
        Selection.activeGameObject = objectToFrame;

            SceneView sceneView = SceneView.lastActiveSceneView;
            if (sceneView != null)
            {

                sceneView.FrameSelected();

                Selection.activeGameObject = null;
            }
            else
            {
                Debug.Log("No active Scene view found.");
            }
    }
    else
    {
        Debug.LogWarning($"GameObject with tag '{objectTag}' not found. Unable to frame object.");
    }
}

    private GameObject mainCamera;
    private GameObject robotCamera;
    private GameObject robotListener;
    public void UseMainCamera(bool useMain)
    {

        if (mainCamera == null)
        {
            mainCamera = FindGameObjectByName("Main Camera");
        }

        if (robotCamera == null)
        {
            robotCamera = FindGameObjectByName("RobotCamera");
            robotListener = FindGameObjectByName("RobotListener");
        }

        if (mainCamera == null && useMain)
        {
            Debug.LogError("Main Camera not found, and can't be enabled.");
            return;
        }

    }

    public static GameObject FindGameObjectByName(string name)
    {
        GameObject[] rootObjects = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects();

        foreach (GameObject rootObject in rootObjects)
        {
            GameObject foundObject = FindGameObjectInChildren(rootObject.transform, name);
            if (foundObject != null)
            {
                return foundObject;
            }
        }
        return null;
    }

    private static GameObject FindGameObjectInChildren(Transform parent, string name)
    {
        if (parent.name == name)
        {
            return parent.gameObject;
        }
        foreach (Transform child in parent)
        {
            GameObject foundObject = FindGameObjectInChildren(child, name);
            if (foundObject != null)
            {
                return foundObject;
            }
        }
        return null;
    }

    public void CustomizeProjectWindowLayout()
    {
        try
        {

            var projectBrowserType = typeof(Editor).Assembly.GetType("UnityEditor.ProjectBrowser");
            if (projectBrowserType == null)
            {
                Debug.LogError("Failed to find ProjectBrowser type");
                return;
            }

            var projectBrowsers = Resources.FindObjectsOfTypeAll(projectBrowserType);
            if (projectBrowsers.Length == 0)
            {
                Debug.LogWarning("No ProjectBrowser windows found");
                return;
            }

            foreach (EditorWindow projectBrowser in projectBrowsers)
            {
                if (projectBrowser == null)
                {
                    Debug.LogWarning("Found a null ProjectBrowser window, skipping");
                    continue;
                }

                SetProjectBrowserToTwoColumnMode();

                ShowTextAndHideIcons();

                projectBrowser.Repaint();
            }
        }
        catch (System.Exception e)
        {
            Debug.LogError($"Error in CustomizeProjectWindowLayout: {e.Message}\nStack Trace: {e.StackTrace}");
        }
    }
    
    public void SetProjectBrowserToTwoColumnMode()
    {
        System.Type projectBrowserType = typeof(Editor).Assembly.GetType("UnityEditor.ProjectBrowser");
        var projectBrowsers = Resources.FindObjectsOfTypeAll(projectBrowserType);
        foreach (var projectBrowser in projectBrowsers)
        {
            MethodInfo setTwoColumnsMethod = projectBrowserType.GetMethod("SetTwoColumns",
                BindingFlags.Instance | BindingFlags.NonPublic);
            setTwoColumnsMethod?.Invoke(projectBrowser, null);
        }
    }

    public void ShowTextAndHideIcons()
    {
        System.Type projectBrowserType = typeof(Editor).Assembly.GetType("UnityEditor.ProjectBrowser");
        var projectBrowsers = Resources.FindObjectsOfTypeAll(projectBrowserType);
        foreach (var projectBrowser in projectBrowsers)
        {
            FieldInfo listAreaField = projectBrowserType.GetField("m_ListArea",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var listAreaState = listAreaField?.GetValue(projectBrowser);
            if (listAreaState != null)
            {
                System.Type listAreaType = listAreaState.GetType();

                var gridSizeProperty =
                    listAreaType.GetProperty("gridSize", BindingFlags.Instance | BindingFlags.Public);

                gridSizeProperty.SetValue(listAreaState, 16);
            }
        }
    }

    public void CloseNavWindowOnStart()
    {

        var navigationWindowType = typeof(EditorWindow).Assembly.GetType("UnityEditor.NavMeshEditorWindow");
        if (navigationWindowType != null)
        {
            var navigationWindow = EditorWindow.GetWindow(navigationWindowType, false, "Navigation");
            if (navigationWindow != null)
            {

                navigationWindow.Close();
            }
        }
    }

    public void ConfigureMainCamera()
    {
        if (mainCamera == null)
        {
            mainCamera = FindGameObjectByName("Main Camera");
        }

        if (mainCamera != null)
        {

            mainCamera.transform.position = new Vector3(-18.0f, 26.0f, 0.0f);
            mainCamera.transform.rotation = Quaternion.Euler(56f, 90f, 0f);

            Camera mainCameraCam = mainCamera.GetComponent<Camera>();

            if (mainCamera != null)
            {

                mainCameraCam.clearFlags = CameraClearFlags.Skybox;
                mainCameraCam.backgroundColor = new Color(0.192f, 0.302f, 0.475f, 0.000f);
                mainCameraCam.orthographic = false;
                mainCameraCam.fieldOfView = 60f;
                mainCameraCam.nearClipPlane = 0.3f;
                mainCameraCam.farClipPlane = 1000f;
                mainCameraCam.depth = -1;
                mainCameraCam.allowHDR = true;
                mainCameraCam.allowMSAA = true;
                mainCameraCam.allowDynamicResolution = false;
                mainCameraCam.useOcclusionCulling = true;
                mainCameraCam.stereoConvergence = 10f;
                mainCameraCam.stereoSeparation = 0.022f;
            }
        }
        else
        {
            Debug.LogError("Main Camera GameObject not found!");
        }
    }
}
