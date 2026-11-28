using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.SceneManagement;

// Web build only (decision 68): removes the OpcUaMachineIO components from the copy of each scene that goes
// into the build. The OPC UA code is not in a Web build (asmdef excludes WebGL), so a component left in the
// scene would be data without code: the browser then logs a "different serialization layout" error.
// Runs on the build's scene copy: the saved scene and the Editor live mode are not changed.
// Editor-only assembly (ConveyorTwin.Editor): never part of any build.
public class StripOpcUaFromWebBuild : IProcessSceneWithReport
{
    public int callbackOrder => 0;

    // Unity calls this for every scene it puts into a build, and also when Play mode starts (report = null).
    public void OnProcessScene(Scene scene, BuildReport report)
    {
        if (report == null) return;   // entering Play mode in the Editor: keep the live PLC connection
        if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.WebGL) return;

        int removed = 0;
        foreach (GameObject root in scene.GetRootGameObjects())
            foreach (OpcUaMachineIO client in root.GetComponentsInChildren<OpcUaMachineIO>(true))
            {
                Object.DestroyImmediate(client);   // allowed here: this is the build's copy of the scene
                removed++;
            }
        Debug.Log($"[Web build] Removed {removed} OpcUaMachineIO component(s) from scene '{scene.name}' (decision 68).");
    }
}
