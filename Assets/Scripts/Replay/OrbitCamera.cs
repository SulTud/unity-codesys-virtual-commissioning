using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

// Viewer camera for the replay (decision 58): orbit around a point, zoom, pan, and fly to presets.
//   Mouse : left drag = move (pan), right drag = look around (orbit), wheel = zoom (his choice 2026-11-28)
//   Touch : one finger = orbit, two fingers = pinch zoom
// Presets: "Overview" = the camera pose the scene starts with (the live / video framing), plus one per preset
// transform (an empty object placed where the camera should look from; its name is the button text).
// Lives on the Replay object, so it only exists in replay mode; the live camera stays untouched.
// Uses unscaled time: the camera keeps moving while the replay is paused (timeScale 0).
public class OrbitCamera : MonoBehaviour
{
    [SerializeField] Camera cam;                       // empty = Camera.main
    [SerializeField] Transform[] presets;              // e.g. Sensors, Pusher, HMI (object name = button text)
    [SerializeField] ReplayUI ui;                      // drags that start on a UI panel are not camera drags
    [SerializeField] float orbitDegreesPerPixel = 0.25f;
    [SerializeField] float panFactor = 0.0015f;        // pan speed relative to the distance
    [SerializeField] float zoomStep = 0.12f;           // part of the distance per wheel notch
    [SerializeField] float minDistance = 0.8f, maxDistance = 15f;
    [SerializeField] float minPitch = 5f, maxPitch = 85f;
    [SerializeField] float fallbackDistance = 4f;      // pivot distance when the view ray hits nothing
    [SerializeField] float transitionSeconds = 0.6f;
    [SerializeField] float panMargin = 1f;             // m the pivot may go beyond the machine footprint
    [SerializeField] float maxPivotHeight = 2.5f;      // m above the floor; the pivot never goes below the floor

    struct View
    {
        public Vector3 pivot;
        public float yaw, pitch, distance;
    }

    View current, from, to;
    readonly List<View> presetViews = new();
    float transitionT = 1f;          // 1 = no preset flight running
    bool orbiting, panning;
    float lastPinch;
    Bounds panArea;                  // the box the pivot must stay in while the viewer pans
    bool hasPanArea;

    // Index of the preset the camera shows (-1 after the viewer moved it by hand). Read by ReplayUI.
    public int ActivePreset { get; private set; }
    // Button texts: "Overview" + the names of the preset transforms. Built on demand, so the order of
    // Awake calls between this and ReplayUI does not matter.
    public IReadOnlyList<string> PresetNames
    {
        get
        {
            var names = new List<string> { "Overview" };
            if (presets != null)
                foreach (Transform t in presets) if (t != null) names.Add(t.name);
            return names;
        }
    }

    // Index of the first preset whose name contains `name` (ignoring case), e.g. "Pusher" for the jam markers
    // (decision 63b); -1 if there is none, so a wrong name in the caption file moves nothing.
    public int PresetIndexOf(string name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        IReadOnlyList<string> names = PresetNames;
        for (int i = 0; i < names.Count; i++)
            if (names[i].IndexOf(name, System.StringComparison.OrdinalIgnoreCase) >= 0) return i;
        return -1;
    }

    // Seconds since the viewer last moved the camera by hand (unscaled: also counts while paused). The replay UI
    // flies to an event's camera preset only when this is long enough: it never takes the camera out of a viewer's hand.
    public float IdleSeconds => Time.unscaledTime - lastManualMove;
    float lastManualMove = float.NegativeInfinity;   // never moved yet = idle

    // Reads the start pose as the Overview preset and converts every preset transform into an orbit view.
    void Awake()
    {
        if (cam == null) cam = Camera.main;
        if (cam == null)
        {
            Debug.LogError($"{name}: no camera. Component disabled.", this);
            enabled = false;
            return;
        }
        presetViews.Clear();
        presetViews.Add(ViewFrom(cam.transform));
        if (presets != null)
            foreach (Transform t in presets) if (t != null) presetViews.Add(ViewFrom(t));
        current = presetViews[0];
        ActivePreset = 0;
        hasPanArea = MeasurePanArea(out panArea);
    }

    // Pan limit: the machine's footprint (every renderer of the model the ConveyorBelt belongs to: belt, bins,
    // control station) plus panMargin around it, from the floor (lowest model point) up to maxPivotHeight.
    // Measured at start, so it follows the model if the layout changes. Same idea as the floor tool (SceneDressing).
    bool MeasurePanArea(out Bounds area)
    {
        area = default;
        ConveyorBelt belt = FindAnyObjectByType<ConveyorBelt>();
        Renderer[] renderers = belt != null ? belt.transform.root.GetComponentsInChildren<Renderer>() : null;
        if (renderers == null || renderers.Length == 0)
        {
            Debug.LogWarning($"{name}: machine not found, panning is not limited.", this);
            return false;
        }

        Bounds b = renderers[0].bounds;
        foreach (Renderer r in renderers) b.Encapsulate(r.bounds);
        float floorY = b.min.y;
        Vector3 min = new Vector3(b.min.x - panMargin, floorY, b.min.z - panMargin);
        Vector3 max = new Vector3(b.max.x + panMargin, floorY + maxPivotHeight, b.max.z + panMargin);
        area.SetMinMax(min, max);
        return true;
    }

    // Orbit view that matches a camera pose: the pivot is where the view ray hits the machine.
    View ViewFrom(Transform pose)
    {
        Vector3 fwd = pose.forward;
        float distance = Physics.Raycast(pose.position, fwd, out RaycastHit hit, 50f, Physics.DefaultRaycastLayers,
            QueryTriggerInteraction.Ignore) ? hit.distance : fallbackDistance;
        Vector3 e = Quaternion.LookRotation(fwd).eulerAngles;
        return new View
        {
            pivot = pose.position + fwd * distance,
            yaw = e.y,
            pitch = e.x > 180f ? e.x - 360f : e.x,
            distance = Mathf.Clamp(distance, minDistance, maxDistance),
        };
    }

    // Flies smoothly to a preset (camera buttons, jam markers).
    public void GoToPreset(int index)
    {
        if (index < 0 || index >= presetViews.Count) return;
        from = current;
        to = presetViews[index];
        transitionT = 0f;
        ActivePreset = index;
    }

    void LateUpdate()
    {
        bool moved = HandleMouse() | HandleTouch();
        if (moved)
        {
            transitionT = 1f;      // the viewer took over: stop a running preset flight
            ActivePreset = -1;
            lastManualMove = Time.unscaledTime;
        }
        else if (transitionT < 1f)
        {
            transitionT = Mathf.Min(1f, transitionT + Time.unscaledDeltaTime / transitionSeconds);
            float k = Mathf.SmoothStep(0f, 1f, transitionT);
            current.pivot = Vector3.Lerp(from.pivot, to.pivot, k);
            current.yaw = Mathf.LerpAngle(from.yaw, to.yaw, k);
            current.pitch = Mathf.Lerp(from.pitch, to.pitch, k);
            current.distance = Mathf.Lerp(from.distance, to.distance, k);
        }
        Apply();
    }

    // Mouse orbit / pan / zoom. A drag counts only if it started INSIDE the game view and outside the UI panels.
    // Inside: in the Editor the Input System also reports presses outside the Game view (e.g. dragging the
    // window border to resize it), which would otherwise turn the camera.
    bool HandleMouse()
    {
        Mouse m = Mouse.current;
        if (m == null) return false;
        Vector2 pos = m.position.ReadValue();
        bool inside = Application.isFocused && pos.x >= 0f && pos.y >= 0f && pos.x < Screen.width && pos.y < Screen.height;
        bool usable = inside && !(ui != null && ui.IsPointerOverUi(pos));

        if (m.leftButton.wasPressedThisFrame) panning = usable;     // left = move
        if (m.rightButton.wasPressedThisFrame) orbiting = usable;   // right = look around
        if (!m.leftButton.isPressed) panning = false;
        if (!m.rightButton.isPressed) orbiting = false;

        bool moved = false;
        Vector2 d = m.delta.ReadValue();
        if (orbiting && d != Vector2.zero) { Orbit(d); moved = true; }
        if (panning && d != Vector2.zero) { Pan(d); moved = true; }

        float wheel = m.scroll.ReadValue().y;   // notch size differs between platforms: only the sign is used
        if (wheel != 0f && usable) { Zoom(Mathf.Sign(wheel)); moved = true; }
        return moved;
    }

    // Touch: one finger orbits, two fingers pinch to zoom. The UI check uses the first finger.
    bool HandleTouch()
    {
        Touchscreen ts = Touchscreen.current;
        if (ts == null) return false;
        var active = new List<UnityEngine.InputSystem.Controls.TouchControl>();
        foreach (var t in ts.touches) if (t.isInProgress) active.Add(t);
        if (active.Count == 0) { lastPinch = 0f; return false; }
        if (ui != null && ui.IsPointerOverUi(active[0].position.ReadValue())) return false;

        if (active.Count == 1)
        {
            Vector2 d = active[0].delta.ReadValue();
            if (d == Vector2.zero) return false;
            Orbit(d);
            return true;
        }
        float pinch = Vector2.Distance(active[0].position.ReadValue(), active[1].position.ReadValue());
        bool moved = false;
        if (lastPinch > 0f && Mathf.Abs(pinch - lastPinch) > 0.5f)
        {
            current.distance = Mathf.Clamp(current.distance * lastPinch / pinch, minDistance, maxDistance);
            moved = true;
        }
        lastPinch = pinch;
        return moved;
    }

    void Orbit(Vector2 pixels)
    {
        current.yaw += pixels.x * orbitDegreesPerPixel;
        current.pitch = Mathf.Clamp(current.pitch - pixels.y * orbitDegreesPerPixel, minPitch, maxPitch);
    }

    // Moves the pivot in the camera plane, then keeps it inside the pan area: at the edge the camera simply stops
    // (no drifting off into the fog, no pivot under the floor). Preset flights are not clamped; they look at the machine.
    void Pan(Vector2 pixels)
    {
        Transform t = cam.transform;
        current.pivot -= (t.right * pixels.x + t.up * pixels.y) * (panFactor * current.distance);
        if (hasPanArea) current.pivot = panArea.ClosestPoint(current.pivot);   // inside: unchanged; outside: nearest point on the box
    }

    void Zoom(float direction) =>
        current.distance = Mathf.Clamp(current.distance * (1f - zoomStep * direction), minDistance, maxDistance);

    // Puts the camera on the orbit: behind the pivot at the given distance, looking at it.
    void Apply()
    {
        Quaternion rot = Quaternion.Euler(current.pitch, current.yaw, 0f);
        cam.transform.SetPositionAndRotation(current.pivot - rot * Vector3.forward * current.distance, rot);
    }
}
