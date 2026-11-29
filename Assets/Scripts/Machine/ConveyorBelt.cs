using UnityEngine;

// Moves objects lying on the belt while the PLC says Running, and scrolls the belt surface texture at the
// same speed so the belt visibly runs and stops (visual only; the PLC signal MotorOn is the only input).
[RequireComponent(typeof(Rigidbody))]
public class ConveyorBelt : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;
    [SerializeField] float speed = 0.5f;// m/s

    [Header("Belt surface (visual only)")]
    [SerializeField] float ribSpacing = 0.05f;          // m between two cross ribs on the rubber
    [SerializeField, Range(0f, 1f)] float ribShade = 0.55f; // brightness of the rubber between ribs (rib = 1, tinted by the material colour)
    [SerializeField] Renderer[] drums;                  // end rollers the belt wraps around; they get the same scrolling ribs

    IMachineIO io;
    Rigidbody rb;

    Material surfaceMaterial;   // instance of the belt material; holds the scrolling offset (shared with the drums)
    readonly System.Collections.Generic.List<Mesh> generatedMeshes = new System.Collections.Generic.List<Mesh>(); // belt + drum copies with UVs
    Texture2D ribTexture;       // generated in code, no image file
    float scroll;               // texture offset in tiles, kept in 0..1

    // Gets the signal source and makes the belt kinematic (it is moved by code, not by physics).
    // Fail fast: a wrong Inspector setup gives one clear error instead of an exception every frame.
    void Awake()
    {
        io = machineIOSource as IMachineIO;
        if (io == null)
        {
            Debug.LogError($"{name}: Machine IO Source is empty or is not an IMachineIO. Component disabled.", this);
            enabled = false;
            return;
        }

        rb = GetComponent<Rigidbody>();
        rb.isKinematic = true;

        SetUpSurface();
    }

    // Belt physics: the belt stays in place, but the physics engine sees a moving surface and carries the boxes.
    void FixedUpdate()
    {
        if (!io.MotorOn) return;

        Vector3 step = transform.right * speed * Time.fixedDeltaTime;
        rb.position -= step;
        rb.MovePosition(rb.position + step);
    }

    // Scrolls the texture while the motor runs, with the same speed and sign as the physics above,
    // so the ribs move together with the boxes. Stops exactly when the PLC stops the motor.
    void Update()
    {
        if (surfaceMaterial == null || !io.MotorOn) return;

        scroll = Mathf.Repeat(scroll + speed * Time.deltaTime / ribSpacing, 1f);   // tiles moved; wrap keeps float precision
        surfaceMaterial.mainTextureOffset = new Vector2(-scroll, 0f);              // minus: a feature at offset o is drawn at u = t - o
    }

    // The model has no UV coordinates (checked in the FBX 2026-11-29: 0 of 60 meshes), so a texture cannot be
    // mapped. This copies the belt mesh and adds UVs in tiles of ribSpacing: u along the belt direction
    // (transform.right, the direction FixedUpdate moves boxes), v across it. Needs Read/Write on pusher.fbx.
    void SetUpSurface()
    {
        MeshFilter filter = GetComponent<MeshFilter>();
        Renderer rend = GetComponent<Renderer>();
        if (filter == null || rend == null || filter.sharedMesh == null) return;   // no visible belt: physics only

        Mesh source = filter.sharedMesh;
        if (!source.isReadable)
        {
            Debug.LogWarning($"{name}: belt mesh is not readable (pusher.fbx Read/Write off). Belt texture will not scroll.", this);
            return;
        }

        Vector3 along = transform.right.normalized;                        // box travel direction (sign comes from speed)
        Vector3 across = Vector3.Cross(Vector3.up, along).normalized;      // horizontal, across the belt

        Mesh surfaceMesh = Instantiate(source);
        Vector3[] vertices = surfaceMesh.vertices;
        Vector2[] uv = new Vector2[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            Vector3 world = transform.TransformPoint(vertices[i]);         // metres, so the ribs are not stretched by object scale
            uv[i] = new Vector2(Vector3.Dot(world, along), Vector3.Dot(world, across)) / ribSpacing;
        }
        surfaceMesh.uv = uv;
        filter.sharedMesh = surfaceMesh;                                   // only this belt uses the copy
        generatedMeshes.Add(surfaceMesh);

        ribTexture = CreateRibTexture();
        surfaceMaterial = rend.material;                                   // per-object instance, the shared .mat stays untouched
        surfaceMaterial.mainTexture = ribTexture;                          // URP Lit: _BaseMap, multiplied with the material colour

        if (drums == null) return;
        foreach (Renderer drum in drums)
            if (drum != null) SetUpDrum(drum, along, across);
    }

    // Makes an end roller look like the belt wrapping around it: UVs follow the circumference (arc length =
    // angle x radius, in rib tiles), so the SAME texture offset moves the ribs over the top in the belt direction
    // and around the drum. The drum shares the belt's material instance: one offset drives belt and drums.
    // The texture seam (angle +-180 deg) lies at the bottom of the drum, where nobody looks.
    void SetUpDrum(Renderer drum, Vector3 along, Vector3 across)
    {
        MeshFilter filter = drum.GetComponent<MeshFilter>();
        if (filter == null || filter.sharedMesh == null || !filter.sharedMesh.isReadable)
        {
            Debug.LogWarning($"{name}: drum {drum.name} has no readable mesh. It keeps its plain material.", drum);
            return;
        }

        Vector3 centre = drum.bounds.center;                               // world centre of the roller
        float radius = drum.bounds.extents.y;                              // horizontal roller: half its height

        Mesh mesh = Instantiate(filter.sharedMesh);
        Vector3[] vertices = mesh.vertices;
        Vector2[] uv = new Vector2[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            Vector3 d = drum.transform.TransformPoint(vertices[i]) - centre;
            float angle = Mathf.Atan2(Vector3.Dot(d, along), Vector3.Dot(d, Vector3.up)); // 0 at the top, grows towards +along
            uv[i] = new Vector2(angle * radius, Vector3.Dot(d, across)) / ribSpacing;     // top: u grows with +along, like the belt
        }
        mesh.uv = uv;
        filter.sharedMesh = mesh;
        generatedMeshes.Add(mesh);

        drum.sharedMaterial = surfaceMaterial;                             // same instance as the belt: same texture, same offset
    }

    // One tile = one rib period: a bright cross rib (about a quarter of the period) on darker rubber.
    // Grey values only; the material colour decides the final tone. Repeat wrap tiles it along the belt.
    Texture2D CreateRibTexture()
    {
        const int width = 32, height = 4;                                  // u = along the belt, v = uniform across
        var tex = new Texture2D(width, height, TextureFormat.RGBA32, true)
        {
            name = "BeltRibs (generated)",
            wrapMode = TextureWrapMode.Repeat,
            filterMode = FilterMode.Trilinear,
            anisoLevel = 4                                                 // keeps the ribs sharp at flat camera angles
        };

        Color rubber = new Color(ribShade, ribShade, ribShade, 1f);
        for (int x = 0; x < width; x++)
        {
            Color c = x < width / 4 ? Color.white : rubber;                // rib on the first quarter of the tile
            for (int y = 0; y < height; y++) tex.SetPixel(x, y, c);
        }
        tex.Apply(true, true);                                             // build mipmaps, then free the CPU copy
        return tex;
    }

    // Frees the objects created at runtime (mesh copies, texture, material instance); Unity does not do it for us.
    void OnDestroy()
    {
        if (surfaceMaterial != null) Destroy(surfaceMaterial);
        foreach (Mesh m in generatedMeshes) if (m != null) Destroy(m);
        if (ribTexture != null) Destroy(ribTexture);
    }
}
