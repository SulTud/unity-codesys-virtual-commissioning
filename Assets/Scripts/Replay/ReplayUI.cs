using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UIElements;

// Replay viewer UI (M4 PLAY step 3, decisions 58, 63b, 67): fills ReplayUI.uxml from the replay controller.
//   badge (top left)      : "REPLAY", recording date + PLC commit, "not live" note
//   caption (top centre)  : one short line for the latest event, shown for a few seconds
//   camera (top right)    : OrbitCamera presets
//   bar (bottom)          : play / pause, speed, time, timeline with clickable event markers
//   end card (centre)     : "End of recording" + Watch again (his finding: the end was not noticeable)
// Display and time control only: it never touches machine signals.
[RequireComponent(typeof(UIDocument))]
public class ReplayUI : MonoBehaviour
{
    [SerializeField] OrbitCamera orbit;              // camera presets; also asks IsPointerOverUi before it reacts to a drag
    [SerializeField] float captionSeconds = 4f;      // how long a caption stays after its event
    [SerializeField] float markerLeadSeconds = 1f;   // a marker click jumps this much before the event, so it is seen happening

    static readonly float[] Speeds = { 1f, 2f, 4f };

    ReplayController controller;
    VisualElement root, track, fill, playhead, markerLayer, endCard, cameraBar, speedBar;
    Label badgeInfo, caption, timeLabel, tooltip, endInfo;
    TransportIcon playIcon;
    List<ReplayEvents.Marker> markers;
    readonly List<Label> speedButtons = new();
    readonly List<Label> cameraButtons = new();
    bool dragging;
    int shownSecond = -1;     // time label is rebuilt only when the whole second changes
    int shownCaption = -2;    // index of the marker whose caption is on screen (-1 = none)

    // Finds the controller (on the parent Replay object) and waits for the recording.
    void Awake()
    {
        controller = GetComponentInParent<ReplayController>();
        if (controller == null)
        {
            Debug.LogError($"{name}: no ReplayController in the parents. Component disabled.", this);
            enabled = false;
            return;
        }
        controller.Loaded += OnLoaded;
    }

    void OnDestroy()
    {
        if (controller != null) controller.Loaded -= OnLoaded;
    }

    // Looks up the layout elements and connects the controls (UIDocument builds its tree in OnEnable).
    void OnEnable()
    {
        root = GetComponent<UIDocument>().rootVisualElement;
        root.pickingMode = PickingMode.Ignore;   // full-screen container drawn above the HMI: it must not hide the HMI from the mouse
        badgeInfo = root.Q<Label>("badge-info");
        caption = root.Q<Label>("caption");
        cameraBar = root.Q("camera-bar");
        endCard = root.Q("end-card");
        endInfo = root.Q<Label>("end-info");
        speedBar = root.Q("speed-bar");
        timeLabel = root.Q<Label>("time-label");
        track = root.Q("track");
        fill = root.Q("fill");
        playhead = root.Q("playhead");
        markerLayer = root.Q("markers");
        tooltip = root.Q<Label>("tooltip");
        VisualElement playButton = root.Q("play-button");
        if (track == null || playButton == null || caption == null || endCard == null)
        {
            Debug.LogError($"{name}: ReplayUI.uxml and ReplayUI.cs disagree (element missing). Component disabled.", this);
            enabled = false;
            return;
        }

        playIcon = new TransportIcon();
        playButton.Clear();
        playButton.Add(playIcon);
        playButton.RegisterCallback<ClickEvent>(_ => controller.TogglePlay());

        // Fullscreen (Web build only; the Editor has no browser fullscreen). PointerDown, not Click: the browser grants
        // fullscreen only inside a user gesture, and Unity issues the request on the following mouse-up.
        VisualElement fullscreenButton = root.Q("fullscreen-button");
        if (fullscreenButton != null)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            fullscreenIcon = new FullscreenIcon();
            fullscreenButton.Clear();
            fullscreenButton.Add(fullscreenIcon);
            fullscreenButton.RegisterCallback<PointerDownEvent>(_ => Screen.fullScreen = !Screen.fullScreen);
#else
            fullscreenButton.AddToClassList("rp-hidden");
#endif
        }
        root.Q<Button>("again-button").clicked += () => { controller.Seek(0f); controller.Play(); };

        speedBar.Clear();
        speedButtons.Clear();
        foreach (float s in Speeds)
        {
            var b = new Label($"{s:0}×");   // 1x, 2x, 4x with a real multiplication sign
            b.AddToClassList("rp-seg");
            b.RegisterCallback<ClickEvent>(_ => controller.SetSpeed(s));
            speedBar.Add(b);
            speedButtons.Add(b);
        }

        track.RegisterCallback<PointerDownEvent>(OnTrackDown);
        track.RegisterCallback<PointerMoveEvent>(OnTrackMove);
        track.RegisterCallback<PointerUpEvent>(OnTrackUp);

        BuildCameraButtons();
        uiBlocks.Clear();
        hmiFound = false;
        root.Query(className: "rp-block").ForEach(uiBlocks.Add);

        // Controls hint, always visible (his choice 2026-11-28: a visitor may look away and come back).
        hint = root.Q<Label>("hint");
        bool touchOnly = UnityEngine.InputSystem.Touchscreen.current != null && UnityEngine.InputSystem.Mouse.current == null;
        if (hint != null)
            hint.text = touchOnly
                ? "Drag: rotate   ·   Pinch: zoom"
                : "Left-drag: move   ·   Right-drag: look around   ·   Wheel: zoom   ·   Space: pause   ·   ← →: 5 s";

        if (controller.IsLoaded) OnLoaded();   // the UI was switched on after the recording arrived
    }

    Label hint;
    FullscreenIcon fullscreenIcon = null;   // stays null outside a Web build (explicit, so the Editor compile does not warn)

    // The recording is there: badge text, markers on the timeline.
    void OnLoaded()
    {
        if (root == null) return;
        ReplayHeader h = controller.File.header;
        string date = System.DateTime.TryParseExact(h.recordedAt, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out System.DateTime d) ? d.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : h.recordedAt;
        badgeInfo.text = $"Recorded {date}  ·  PLC commit {h.repoCommit}{(h.plcUncommitted ? " + local changes" : "")}";
        endInfo.text = $"{Clock(controller.Duration)}  ·  {controller.File.boxes.Count} boxes";

        markers = ReplayEvents.BuildMarkers(controller.File);
        markerLayer.Clear();
        for (int i = 0; i < markers.Count; i++) markerLayer.Add(CreateMarker(i));
    }

    // One marker: a wide invisible hit area with a thin coloured tick; hover = tooltip, click = jump there.
    VisualElement CreateMarker(int index)
    {
        ReplayEvents.Marker m = markers[index];
        var hit = new VisualElement { userData = index };
        hit.AddToClassList("rp-marker");
        hit.AddToClassList(m.kind switch
        {
            ReplayEvents.MarkerKind.EStop => "rp-marker--estop",
            ReplayEvents.MarkerKind.Fault => "rp-marker--fault",
            ReplayEvents.MarkerKind.Injection => "rp-marker--injection",
            _ => "rp-marker--operator",
        });
        var tick = new VisualElement { pickingMode = PickingMode.Ignore };
        tick.AddToClassList("rp-tick");
        hit.Add(tick);
        hit.style.left = Length.Percent(Fraction(m.t) * 100f);
        hit.pickingMode = PickingMode.Position;

        hit.RegisterCallback<PointerEnterEvent>(_ =>
        {
            tooltip.text = $"{m.title}   {Clock(m.t)}";
            tooltip.style.left = Length.Percent(Fraction(m.t) * 100f);
            tooltip.RemoveFromClassList("rp-hidden");
        });
        hit.RegisterCallback<PointerLeaveEvent>(_ => tooltip.AddToClassList("rp-hidden"));
        hit.RegisterCallback<ClickEvent>(evt =>
        {
            controller.Seek(m.t - markerLeadSeconds);
            if (m.focusPusher && orbit != null) orbit.GoToPreset(orbit.PusherPresetIndex);   // decision 63b
            evt.StopPropagation();
        });
        return hit;
    }

    // Camera buttons from the orbit camera's preset names (Overview + one per preset transform).
    void BuildCameraButtons()
    {
        cameraBar.Clear();
        cameraButtons.Clear();
        if (orbit == null) { cameraBar.AddToClassList("rp-hidden"); return; }
        IReadOnlyList<string> names = orbit.PresetNames;
        for (int i = 0; i < names.Count; i++)
        {
            int index = i;
            var b = new Label(names[i]);
            b.AddToClassList("rp-seg");
            b.RegisterCallback<ClickEvent>(_ => orbit.GoToPreset(index));
            cameraBar.Add(b);
            cameraButtons.Add(b);
        }
    }

    // Copies the playhead into the UI every frame (cheap: positions in percent, texts only when they change).
    void Update()
    {
        if (!controller.IsLoaded || root == null) return;
        float now = controller.Time;

        RefreshUiBlocks();
        playIcon.SetPlaying(controller.Playing);
        fullscreenIcon?.SetFullscreen(Screen.fullScreen);   // also follows Esc, which leaves fullscreen in the browser
        float pct = Fraction(now) * 100f;
        fill.style.width = Length.Percent(pct);
        playhead.style.left = Length.Percent(pct);

        int second = Mathf.FloorToInt(now);
        if (second != shownSecond)
        {
            shownSecond = second;
            timeLabel.text = $"{Clock(now)} / {Clock(controller.Duration)}";
        }

        for (int i = 0; i < speedButtons.Count; i++)
            speedButtons[i].EnableInClassList("rp-seg--active", Mathf.Approximately(controller.Speed, Speeds[i]));
        if (orbit != null)
            for (int i = 0; i < cameraButtons.Count; i++)
                cameraButtons[i].EnableInClassList("rp-seg--active", orbit.ActivePreset == i);

        UpdateCaption(now);

        bool ended = !controller.Playing && now >= controller.Duration - 0.05f;
        endCard.EnableInClassList("rp-hidden", !ended);
    }

    // Caption = the latest marker at or before now, for captionSeconds; otherwise faded out (text kept for the fade).
    void UpdateCaption(float now)
    {
        int index = -1;
        if (markers != null)
            for (int i = markers.Count - 1; i >= 0; i--)
                if (markers[i].t <= now) { if (now - markers[i].t <= captionSeconds) index = i; break; }
        if (index == shownCaption) return;
        shownCaption = index;
        if (index >= 0) caption.text = markers[index].caption;
        caption.EnableInClassList("rp-caption--hidden", index < 0);
    }

    // ---------- Timeline scrubbing: press, drag and release on the track ----------
    void OnTrackDown(PointerDownEvent evt)
    {
        if (evt.button != 0 || IsOnMarker(evt.target as VisualElement)) return;   // a marker handles its own click
        dragging = true;
        track.CapturePointer(evt.pointerId);
        SeekTo(evt.position);
    }

    void OnTrackMove(PointerMoveEvent evt)
    {
        if (dragging && track.HasPointerCapture(evt.pointerId)) SeekTo(evt.position);
    }

    void OnTrackUp(PointerUpEvent evt)
    {
        if (!dragging) return;
        dragging = false;
        if (track.HasPointerCapture(evt.pointerId)) track.ReleasePointer(evt.pointerId);
    }

    // Panel position -> fraction of the track width -> time in the recording.
    void SeekTo(Vector2 panelPosition)
    {
        float width = track.contentRect.width;
        if (width <= 0f) return;
        float x = track.WorldToLocal(panelPosition).x;
        controller.Seek(Mathf.Clamp01(x / width) * controller.Duration);
    }

    bool IsOnMarker(VisualElement e)
    {
        for (; e != null && e != track; e = e.parent)
            if (e.ClassListContains("rp-marker")) return true;
        return false;
    }

    // True if the screen position is inside one of the UI panels (replay blocks or the HMI panel): the camera must
    // not react then. Plain rectangle test with an explicit conversion: the panel's root covers the whole screen,
    // so panel units = screen pixels x (panel width / screen width); screen y starts at the bottom, panel y at the top.
    public bool IsPointerOverUi(Vector2 screenPosition)
    {
        if (root?.panel == null || Screen.width <= 0 || Screen.height <= 0) return false;
        Rect full = root.panel.visualTree.layout;
        var p = new Vector2(screenPosition.x * full.width / Screen.width,
                            (Screen.height - screenPosition.y) * full.height / Screen.height);
        foreach (VisualElement e in uiBlocks)
            if (e.panel != null && e.resolvedStyle.display != DisplayStyle.None && e.worldBound.Contains(p)) return true;
        return false;
    }

    // Collects the panels that block the camera. The HMI overlay is another UIDocument on the same panel and may
    // start after this one, so it is looked up until found.
    void RefreshUiBlocks()
    {
        if (hmiFound || root.panel == null) return;
        List<VisualElement> hmiPanels = root.panel.visualTree.Query(className: "panel").ToList();
        uiBlocks.AddRange(hmiPanels);
        hmiFound = hmiPanels.Count > 0;
    }

    readonly List<VisualElement> uiBlocks = new();
    bool hmiFound;

    float Fraction(float t) => controller.Duration > 0f ? Mathf.Clamp01(t / controller.Duration) : 0f;

    static string Clock(float seconds)
    {
        int s = Mathf.Max(0, Mathf.FloorToInt(seconds));
        return $"{s / 60:00}:{s % 60:00}";
    }

    // Play / pause icon drawn as vector shapes (no font glyphs: a Web build may not have them).
    class TransportIcon : VisualElement
    {
        bool playing;

        public TransportIcon()
        {
            pickingMode = PickingMode.Ignore;
            style.flexGrow = 1;
            generateVisualContent += Draw;
        }

        public void SetPlaying(bool value)
        {
            if (value == playing) return;
            playing = value;
            MarkDirtyRepaint();
        }

        void Draw(MeshGenerationContext ctx)
        {
            Rect r = contentRect;
            Vector2 c = r.center;
            float k = r.height / 34f;   // drawn for a 34 px button, scaled to the real size (USS decides it)
            Painter2D p = ctx.painter2D;
            p.fillColor = new Color(0.925f, 0.933f, 0.945f);
            if (playing)
            {
                // Pause: two bars.
                FillRect(p, new Rect(c.x - 6f * k, c.y - 7f * k, 4f * k, 14f * k));
                FillRect(p, new Rect(c.x + 2f * k, c.y - 7f * k, 4f * k, 14f * k));
            }
            else
            {
                // Play: a triangle, shifted right a little so it looks centred.
                p.BeginPath();
                p.MoveTo(new Vector2(c.x - 4f * k, c.y - 8f * k));
                p.LineTo(new Vector2(c.x + 8f * k, c.y));
                p.LineTo(new Vector2(c.x - 4f * k, c.y + 8f * k));
                p.ClosePath();
                p.Fill();
            }
        }

        static void FillRect(Painter2D p, Rect r)
        {
            p.BeginPath();
            p.MoveTo(new Vector2(r.xMin, r.yMin));
            p.LineTo(new Vector2(r.xMax, r.yMin));
            p.LineTo(new Vector2(r.xMax, r.yMax));
            p.LineTo(new Vector2(r.xMin, r.yMax));
            p.ClosePath();
            p.Fill();
        }
    }

    // Fullscreen icon: four corner brackets pointing out (enter) or in (exit), drawn as strokes.
    class FullscreenIcon : VisualElement
    {
        bool fullscreen;

        public FullscreenIcon()
        {
            pickingMode = PickingMode.Ignore;
            style.flexGrow = 1;
            generateVisualContent += Draw;
        }

        public void SetFullscreen(bool value)
        {
            if (value == fullscreen) return;
            fullscreen = value;
            MarkDirtyRepaint();
        }

        void Draw(MeshGenerationContext ctx)
        {
            Rect r = contentRect;
            Vector2 c = r.center;
            float k = r.height / 34f;
            float o = 8f * k;            // half size of the square the corners sit on
            float a = 4.5f * k;          // length of each bracket arm
            Painter2D p = ctx.painter2D;
            p.strokeColor = new Color(0.925f, 0.933f, 0.945f);
            p.lineWidth = 2f * k;
            p.lineCap = LineCap.Round;
            foreach (Vector2 dir in new[] { new Vector2(-1, -1), new Vector2(1, -1), new Vector2(1, 1), new Vector2(-1, 1) })
            {
                Vector2 corner = c + dir * o;
                // Enter: the arms run from the corner inwards along the edges. Exit: the corner moves inward,
                // arms point outwards, so the brackets "close" towards the middle.
                Vector2 tip = fullscreen ? c + dir * (o - a) : corner;
                float sx = fullscreen ? dir.x : -dir.x;
                float sy = fullscreen ? dir.y : -dir.y;
                p.BeginPath();
                p.MoveTo(tip + new Vector2(sx * a, 0f));
                p.LineTo(tip);
                p.LineTo(tip + new Vector2(0f, sy * a));
                p.Stroke();
            }
        }
    }
}
