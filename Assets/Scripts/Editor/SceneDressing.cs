using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// One-off scene dressing tool (visual polish, PUBLISH step 1, 2026-11-29): menu ConveyorTwin > Build Floor.
// Builds a concrete floor, a yellow-black hazard border around the machine footprint, a grey background with
// matching fog (hides the floor edge) and sets the sun angle. Visual only: no machine signal, no logic.
// Safe to run again: it replaces the objects and assets it made before. The textures are generated here,
// so the repo holds the recipe and no image files of unknown licence.
public static class SceneDressing
{
    const string AssetFolder = "Assets/Material/Environment";
    const string RootName = "Environment";

    const float FloorSize = 40f;            // m; fog hides the edge
    const float FloorTileSize = 2f;         // m covered by one concrete texture tile
    const float BorderMargin = 0.6f;        // m between the machine footprint and the inner edge of the border
    const float BorderWidth = 0.1f;         // m, a common floor-marking tape width
    const float LiftAboveFloor = 0.002f;    // m, keeps the tape from flickering into the floor (z-fighting)

    static readonly Color BackgroundGrey = new Color(0.62f, 0.64f, 0.66f);

    // Menu entry. Finds the machine through its ConveyorBelt, measures it and builds everything around it.
    [MenuItem("ConveyorTwin/Build Floor")]
    static void BuildFloor()
    {
        ConveyorBelt belt = Object.FindAnyObjectByType<ConveyorBelt>();
        if (belt == null)
        {
            Debug.LogError("[SceneDressing] No ConveyorBelt in the open scene: cannot find the machine to build around.");
            return;
        }

        Bounds machine = MeasureMachine(belt.transform.root);
        Directory.CreateDirectory(AssetFolder);

        GameObject old = GameObject.Find(RootName);
        if (old != null) Undo.DestroyObjectImmediate(old);                 // re-run replaces the old floor

        var root = new GameObject(RootName);
        Undo.RegisterCreatedObjectUndo(root, "Build Floor");

        float floorY = machine.min.y;                                      // the lowest point of the model stands on the floor
        BuildConcreteFloor(root.transform, machine.center, floorY);
        BuildHazardBorder(root.transform, machine, floorY);
        SetBackgroundAndFog();
        SetSunAngle();

        EditorSceneManager.MarkSceneDirty(root.scene);
        Selection.activeGameObject = root;
        Debug.Log($"[SceneDressing] Floor built at y = {floorY:F3} around a {machine.size.x:F2} x {machine.size.z:F2} m footprint. Save the scene to keep it.");
    }

    // World bounds of every renderer of the machine (conveyor, bins, control station). Defines the footprint.
    static Bounds MeasureMachine(Transform machineRoot)
    {
        Renderer[] renderers = machineRoot.GetComponentsInChildren<Renderer>();
        Bounds b = renderers[0].bounds;
        foreach (Renderer r in renderers) b.Encapsulate(r.bounds);
        return b;
    }

    // A large plane with a tiling concrete texture. Unity's Plane primitive is 10 x 10 m at scale 1.
    static void BuildConcreteFloor(Transform parent, Vector3 centre, float y)
    {
        GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
        floor.name = "Floor";
        floor.transform.SetParent(parent, false);
        floor.transform.position = new Vector3(centre.x, y, centre.z);
        floor.transform.localScale = Vector3.one * (FloorSize / 10f);
        Object.DestroyImmediate(floor.GetComponent<Collider>());          // KillPlane catches lost boxes; a floor collider would hide them

        Texture2D tex = SaveTexture(CreateConcreteTexture(256), "T_Concrete.png");
        Material mat = SaveMaterial("M_Floor", tex, new Color(0.55f, 0.55f, 0.56f), 0.15f);
        mat.mainTextureScale = Vector2.one * (FloorSize / FloorTileSize);
        floor.GetComponent<Renderer>().sharedMaterial = mat;
    }

    // A rectangle of hazard tape around the footprint, as ONE mesh with UVs in tape widths, so the diagonal
    // stripes keep their shape on every side. Long sides run full length, short sides fit between them (no
    // overlap, so no flicker at the corners).
    static void BuildHazardBorder(Transform parent, Bounds machine, float floorY)
    {
        float y = floorY + LiftAboveFloor;
        float x0 = machine.min.x - BorderMargin - BorderWidth, x1 = machine.max.x + BorderMargin + BorderWidth;
        float z0 = machine.min.z - BorderMargin - BorderWidth, z1 = machine.max.z + BorderMargin + BorderWidth;
        float w = BorderWidth;

        var mesh = new Mesh { name = "HazardBorder" };
        var verts = new System.Collections.Generic.List<Vector3>();
        var uvs = new System.Collections.Generic.List<Vector2>();
        var tris = new System.Collections.Generic.List<int>();

        // Directions chosen so Cross(up, dir) points INTO the rectangle (Unity is left-handed: up x +X = -Z).
        AddStrip(verts, uvs, tris, new Vector3(x1, y, z0), new Vector3(x0, y, z0), w);         // front (min z), full length, inward +Z
        AddStrip(verts, uvs, tris, new Vector3(x0, y, z1), new Vector3(x1, y, z1), w);         // back (max z), full length, inward -Z
        AddStrip(verts, uvs, tris, new Vector3(x0, y, z0 + w), new Vector3(x0, y, z1 - w), w); // left (min x), between, inward +X
        AddStrip(verts, uvs, tris, new Vector3(x1, y, z1 - w), new Vector3(x1, y, z0 + w), w); // right (max x), between, inward -X

        mesh.SetVertices(verts);
        mesh.SetUVs(0, uvs);
        mesh.SetTriangles(tris, 0);
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        mesh = SaveAsset(mesh, "HazardBorder.asset");

        var border = new GameObject("HazardBorder");
        border.transform.SetParent(parent, false);
        border.AddComponent<MeshFilter>().sharedMesh = mesh;
        var rend = border.AddComponent<MeshRenderer>();
        rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;   // flat tape casts no shadow

        Texture2D tex = SaveTexture(CreateHazardTexture(64), "T_Hazard.png");
        rend.sharedMaterial = SaveMaterial("M_HazardTape", tex, Color.white, 0.35f);
    }

    // One straight piece of tape from a to b on the outer edge of the rectangle, `width` wide, growing towards
    // Cross(up, a->b), which the caller points inward. u = distance along / width, v = 0..1 across:
    // one texture tile per tape width, so the stripes stay square on every side.
    static void AddStrip(System.Collections.Generic.List<Vector3> v, System.Collections.Generic.List<Vector2> uv,
                         System.Collections.Generic.List<int> t, Vector3 a, Vector3 b, float width)
    {
        Vector3 dir = (b - a).normalized;
        Vector3 inward = Vector3.Cross(Vector3.up, dir) * width;
        float length = Vector3.Distance(a, b) / width;

        int i = v.Count;
        v.Add(a); v.Add(b); v.Add(b + inward); v.Add(a + inward);
        uv.Add(new Vector2(0, 0)); uv.Add(new Vector2(length, 0)); uv.Add(new Vector2(length, 1)); uv.Add(new Vector2(0, 1));
        t.Add(i); t.Add(i + 1); t.Add(i + 2);                              // clockwise seen from above = front face up (Unity)
        t.Add(i); t.Add(i + 2); t.Add(i + 3);
    }

    // Grey background (solid colour instead of the default sky) and linear fog of the same colour.
    static void SetBackgroundAndFog()
    {
        Camera cam = Camera.main;
        if (cam != null)
        {
            Undo.RecordObject(cam, "Build Floor");
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = BackgroundGrey;
        }

        // Lighting settings have no Undo entry; switch fog off again in Window > Rendering > Lighting > Environment.
        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = BackgroundGrey;
        RenderSettings.fogStartDistance = 8f;                              // the machine (camera ~3 m away) stays clear
        RenderSettings.fogEndDistance = FloorSize / 2f - 2f;               // fully grey before the floor edge
    }

    // Sun from the front-left, 50 degrees high: readable shadows that show the boxes lie on the belt.
    static void SetSunAngle()
    {
        foreach (Light light in Object.FindObjectsByType<Light>(FindObjectsSortMode.None))
        {
            if (light.type != LightType.Directional) continue;
            Undo.RecordObject(light.transform, "Build Floor");
            light.transform.rotation = Quaternion.Euler(50f, -35f, 0f);
        }
    }

    // Tileable concrete: soft multi-scale noise, blended over the tile edges so the repeat has no seam.
    static Texture2D CreateConcreteTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, true);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float s = (float)x / size, t = (float)y / size;
                float n = Noise(x, y) * (1 - s) * (1 - t) + Noise(x - size, y) * s * (1 - t)
                        + Noise(x, y - size) * (1 - s) * t + Noise(x - size, y - size) * s * t;
                float g = Mathf.Lerp(0.82f, 1f, n);                        // subtle: concrete is calm, not patchy
                tex.SetPixel(x, y, new Color(g, g, g, 1f));
            }
        tex.Apply();
        return tex;
    }

    // Three octaves of Perlin noise, 0..1. Fixed offsets, so the result is the same on every run.
    static float Noise(float x, float y)
    {
        return 0.5f * Mathf.PerlinNoise(x * 0.02f + 31.7f, y * 0.02f + 11.3f)
             + 0.3f * Mathf.PerlinNoise(x * 0.08f + 5.1f, y * 0.08f + 77.9f)
             + 0.2f * Mathf.PerlinNoise(x * 0.35f + 91.4f, y * 0.35f + 3.3f);
    }

    // Diagonal yellow / black stripes at 45 degrees; one tile = one tape width square, half yellow, half black.
    static Texture2D CreateHazardTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, true);
        Color yellow = new Color(0.976f, 0.659f, 0f), black = new Color(0.08f, 0.08f, 0.08f);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                tex.SetPixel(x, y, (x + y) % size < size / 2 ? yellow : black);
        tex.Apply();
        return tex;
    }

    // Writes a generated texture as a PNG into the asset folder and returns the imported asset (repeat wrap).
    static Texture2D SaveTexture(Texture2D tex, string fileName)
    {
        string path = $"{AssetFolder}/{fileName}";
        File.WriteAllBytes(path, tex.EncodeToPNG());
        Object.DestroyImmediate(tex);
        AssetDatabase.ImportAsset(path);

        var importer = (TextureImporter)AssetImporter.GetAtPath(path);
        importer.wrapMode = TextureWrapMode.Repeat;
        importer.anisoLevel = 4;                                           // floor seen at flat angles stays sharp
        importer.SaveAndReimport();
        return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
    }

    // Creates (or updates) a URP Lit material asset with a base texture, tint colour and smoothness.
    static Material SaveMaterial(string name, Texture2D tex, Color tint, float smoothness)
    {
        string path = $"{AssetFolder}/{name}.mat";
        Material mat = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (mat == null)
        {
            mat = new Material(Shader.Find("Universal Render Pipeline/Lit"));
            AssetDatabase.CreateAsset(mat, path);
        }
        mat.mainTexture = tex;
        mat.color = tint;
        mat.SetFloat("_Smoothness", smoothness);
        EditorUtility.SetDirty(mat);
        AssetDatabase.SaveAssets();
        return mat;
    }

    // Saves a generated mesh as an asset (replacing an older one), so the scene can reference it.
    static Mesh SaveAsset(Mesh mesh, string fileName)
    {
        string path = $"{AssetFolder}/{fileName}";
        AssetDatabase.DeleteAsset(path);
        AssetDatabase.CreateAsset(mesh, path);
        return mesh;
    }
}
