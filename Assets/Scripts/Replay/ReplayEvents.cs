using System;
using System.Collections.Generic;
using System.Globalization;

// Turns a recording into the lines a viewer reads (pure functions, no Unity objects, so it can be checked alone).
// Part 1 (now): the HMI event log lines, built with the SAME rules as the live HmiEventLog, so a replayed HMI
// shows what the operator saw. Part 2 (M4 PLAY step 3): timeline markers and captions (decision 67).
public static class ReplayEvents
{
    // One HMI event log line: when it appears in the recording, and its text with the recorded clock time.
    public struct LogLine
    {
        public float t;
        public string text;
    }

    // Builds every HMI log line of the recording, oldest first. Rules as in HmiEventLog:
    //   - PLC link up / lost;
    //   - every new state, FAULT only together with its fault code (never "FAULT code 0");
    //   - operator presses of START / STOP / RESET (presses only; the E-stop shows up as the state ESTOP).
    // Clock: recordedAt is written when the recording is saved (Play stop), i.e. at its END, so the recording
    // started at recordedAt - duration. Lines show that wall-clock time, like the live HMI did.
    public static List<LogLine> BuildLog(ReplayFile file, float duration)
    {
        var lines = new List<LogLine>();
        DateTime start = StartClock(file.header.recordedAt, duration);

        bool connected = false;
        int state = -1, fault = -1, lastKey = -1;
        foreach (SignalEvent e in file.signals)
        {
            switch (e.n)
            {
                case "isConnected":
                    bool now = e.v != 0;
                    if (now != connected)
                    {
                        connected = now;
                        Add(lines, e.t, start, connected ? "PLC link up" : "PLC link lost");
                        lastKey = -1;   // after a reconnect the current state is logged again
                    }
                    break;
                case "state": state = e.v; break;
                case "faultCode": fault = e.v; break;
                case "startButton": if (e.v != 0) Add(lines, e.t, start, "START pressed"); break;
                case "stopButton": if (e.v != 0) Add(lines, e.t, start, "STOP pressed"); break;
                case "resetButton": if (e.v != 0) Add(lines, e.t, start, "RESET pressed"); break;
                default: continue;   // other signals do not change the log
            }

            // Same state rule as HmiEventLog.Update, applied after every change of link, state or code.
            if (!connected || state < 0) continue;
            if (state == HmiText.Fault && fault <= 0) continue;   // code not there yet: wait for it
            int key = state == HmiText.Fault ? 100 + fault : state;
            if (key == lastKey) continue;
            lastKey = key;
            Add(lines, e.t, start, state == HmiText.Fault ? $"FAULT {HmiText.FaultName(fault)}" : HmiText.StateName(state));
        }
        return lines;
    }

    // ---------- Part 2: timeline markers and captions (decision 67: automatic, short) ----------

    // Colour group of a marker on the timeline. Info = a note added by the caption file (no machine event).
    public enum MarkerKind { Operator, EStop, Fault, Injection, Info }

    // Camera preset names used by the automatic markers (must match the preset objects of OrbitCamera).
    public const string CamPusher = "Pusher", CamSensors = "Sensors";

    // One moment worth explaining: where it sits on the timeline, a short title (tooltip) and a one-line caption.
    public struct Marker
    {
        public float t;
        public MarkerKind kind;
        public string title;
        public string caption;
        public string camera;      // preset to show this moment (click, or automatic while the viewer is idle); null = none
    }

    const float ReactionWindow = 1.0f;   // s: a PLC reaction (state change) to a button press arrives within this

    // Builds the markers of a recording, in time order. Every caption is derived from recorded values only,
    // e.g. a RESET is called "refused" when the state did not change within 1 s, and the reason is the recorded
    // input that blocked it (E-stop still in, photo-eye blocked, rod not home). Presses that change nothing
    // (STOP while stopped, START while running) get no marker, so the timeline stays readable.
    public static List<Marker> BuildMarkers(ReplayFile file)
    {
        var tracks = new Dictionary<string, List<SignalEvent>>();
        foreach (SignalEvent e in file.signals)
        {
            if (!tracks.TryGetValue(e.n, out List<SignalEvent> list)) tracks[e.n] = list = new List<SignalEvent>();
            list.Add(e);
        }
        int At(string n, float t, int fallback = 0) => ValueAt(tracks, n, t, fallback);

        var markers = new List<Marker>();
        int lastState = -1;
        int lastEStop = 0;   // the panel writes the real button position on connect (decision 19): eStop = 0 then is not a release
        foreach (SignalEvent e in file.signals)
        {
            switch (e.n)
            {
                case "startButton" when e.v != 0:
                {
                    int s = At("state", e.t, -1);
                    if (s == HmiText.Stopped)
                        markers.Add(Make(e.t, MarkerKind.Operator, "START", "START: 3 s warning, then the belt runs"));
                    else if (s == HmiText.EStop || s == HmiText.Fault)
                        markers.Add(Make(e.t, MarkerKind.Operator, "START", "START ignored: RESET first"));
                    break;
                }
                case "stopButton" when e.v != 0:
                {
                    int s = At("state", e.t, -1);
                    if (s == HmiText.Running || s == HmiText.Starting)
                        markers.Add(Make(e.t, MarkerKind.Operator, "STOP", "STOP: belt pauses, box tracking is kept"));
                    break;
                }
                case "resetButton" when e.v != 0:
                {
                    Marker? m = ResetMarker(e.t, At);
                    if (m.HasValue) markers.Add(m.Value);
                    break;
                }
                case "eStop":
                    // Only real changes: found 2026-11-29, the connect write (eStop = 0) made a false "released" marker at 0.4 s.
                    if (e.v != 0 && lastEStop == 0)
                        markers.Add(Make(e.t, MarkerKind.EStop, "E-STOP", "E-stop: power off at once, belt and valve stop"));
                    else if (e.v == 0 && lastEStop != 0)
                        markers.Add(Make(e.t, MarkerKind.EStop, "E-stop released", "E-stop released: still stopped until RESET"));
                    lastEStop = e.v;
                    break;
                case "state":
                    if (e.v == HmiText.Fault && lastState != HmiText.Fault)
                    {
                        int code = FirstFaultCode(tracks, e.t);
                        markers.Add(FaultMarker(e.t, code));
                    }
                    lastState = e.v;
                    break;
            }
        }

        foreach (PlantEvent p in file.plantEvents)
        {
            switch (p.n)
            {
                case "jammed": markers.Add(Make(p.t, MarkerKind.Injection, "Pusher jam", "Injected: pusher rod sticks (PLC not told)", CamPusher)); break;
                case "jamCleared": markers.Add(Make(p.t, MarkerKind.Injection, "Rod freed", "Maintenance frees the rod, spring pulls it home", CamPusher)); break;
                case "denseOn": markers.Add(Make(p.t, MarkerKind.Injection, "Dense infeed", "Injected: boxes fed with no gap", CamSensors)); break;
                case "beltCleared": markers.Add(Make(p.t, MarkerKind.Injection, "Belt cleared", "Operator clears the belt")); break;
            }
        }

        markers.Sort((a, b) => a.t.CompareTo(b.t));
        return markers;
    }

    // RESET: accepted if the state left ESTOP / FAULT within the reaction window; refused otherwise, with the
    // recorded reason. A RESET in STOPPED / RUNNING has nothing to reset: no marker.
    static Marker? ResetMarker(float t, Func<string, float, int, int> at)
    {
        int before = at("state", t, -1);
        if (before != HmiText.EStop && before != HmiText.Fault) return null;
        bool accepted = at("state", t + ReactionWindow, -1) != before;
        if (accepted)
        {
            if (before == HmiText.EStop)
                return Make(t, MarkerKind.Operator, "RESET", "RESET accepted: START is needed to run");
            int code = at("faultCode", t, 0);
            bool keepsTracking = code == 4 || code == 5;   // cylinder faults keep the box tracking (decision 64)
            return Make(t, MarkerKind.Operator, "RESET", keepsTracking
                ? "RESET accepted: box tracking kept, START needed"
                : "RESET accepted: box tracking cleared, START needed");
        }
        string reason = before == HmiText.EStop ? "E-stop still pushed in"
            : at("photoEye", t, 0) != 0 ? "photo-eye still blocked"
            : at("pusherRetracted", t, 1) == 0 ? "pusher rod not home"
            : "cause still present";
        return Make(t, MarkerKind.Operator, "RESET refused", $"RESET refused: {reason}");
    }

    // FAULT entry: one short line per fault code (names as in the PLC and HmiText).
    static Marker FaultMarker(float t, int code) => code switch
    {
        1 => Make(t, MarkerKind.Fault, "FAULT SPACING", "FAULT SPACING: boxes too close, safe stop", CamSensors),
        2 => Make(t, MarkerKind.Fault, "FAULT BOX_TOO_LONG", "FAULT BOX_TOO_LONG: photo-eye blocked too long", CamSensors),
        3 => Make(t, MarkerKind.Fault, "FAULT FIFO_OVERFLOW", "FAULT FIFO_OVERFLOW: too many boxes tracked"),
        4 => Make(t, MarkerKind.Fault, "FAULT EXTEND_TIMEOUT", "FAULT EXTEND_TIMEOUT: PLC detects the jam itself", CamPusher),
        5 => Make(t, MarkerKind.Fault, "FAULT RETRACT_TIMEOUT", "FAULT RETRACT_TIMEOUT: rod did not return", CamPusher),
        6 => Make(t, MarkerKind.Fault, "FAULT BOX_MISSING", "FAULT BOX_MISSING: a tracked box never arrived"),
        _ => Make(t, MarkerKind.Fault, "FAULT", "FAULT: machine stopped safely"),
    };

    // State and fault code are two OPC UA values: the code may arrive a moment after the state. First code > 0
    // within the reaction window, else whatever was there.
    static int FirstFaultCode(Dictionary<string, List<SignalEvent>> tracks, float t)
    {
        if (tracks.TryGetValue("faultCode", out List<SignalEvent> list))
            foreach (SignalEvent e in list)
                if (e.t >= t && e.t <= t + ReactionWindow && e.v > 0) return e.v;
        return ValueAt(tracks, "faultCode", t, 0);
    }

    // Value of a recorded signal at time t (last entry at or before t), or the fallback before its first entry.
    static int ValueAt(Dictionary<string, List<SignalEvent>> tracks, string n, float t, int fallback)
    {
        if (!tracks.TryGetValue(n, out List<SignalEvent> list)) return fallback;
        int value = fallback;
        foreach (SignalEvent e in list)
        {
            if (e.t > t) break;
            value = e.v;
        }
        return value;
    }

    static Marker Make(float t, MarkerKind kind, string title, string caption, string camera = null) =>
        new Marker { t = t, kind = kind, title = title, caption = caption, camera = camera };

    const float MatchWindow = 1.0f;   // s: a caption entry replaces the marker with its title nearest to t, within this

    // Applies the optional caption file to the automatic markers (decision 67, option B 2026-11-29):
    //   entry with `match` -> replaces caption / title / camera of the marker with that title nearest to t (within 1 s);
    //   entry without      -> adds a note marker (kind Info) at t.
    // Empty fields keep the automatic value; camera "none" removes the camera move. Returns one warning per entry
    // that could not be applied, so a typo or a re-recorded run never drops a caption silently.
    public static List<string> ApplyCaptions(List<Marker> markers, CaptionFile file)
    {
        var warnings = new List<string>();
        if (file?.captions == null) return warnings;

        foreach (CaptionEntry c in file.captions)
        {
            if (c == null) continue;
            if (string.IsNullOrEmpty(c.match))
            {
                if (string.IsNullOrEmpty(c.caption)) { warnings.Add($"t={c.t:F1}: note without caption, skipped"); continue; }
                markers.Add(Make(c.t, MarkerKind.Info, string.IsNullOrEmpty(c.title) ? "Note" : c.title, c.caption, CameraOf(c.camera, null)));
                continue;
            }

            int best = -1;
            float bestGap = MatchWindow;
            for (int i = 0; i < markers.Count; i++)
            {
                float gap = Math.Abs(markers[i].t - c.t);
                if (gap <= bestGap && string.Equals(markers[i].title, c.match, StringComparison.OrdinalIgnoreCase))
                {
                    best = i;
                    bestGap = gap;
                }
            }
            if (best < 0) { warnings.Add($"t={c.t:F1}: no marker \"{c.match}\" within {MatchWindow:F0} s, skipped"); continue; }

            Marker m = markers[best];
            if (!string.IsNullOrEmpty(c.caption)) m.caption = c.caption;
            if (!string.IsNullOrEmpty(c.title)) m.title = c.title;
            m.camera = CameraOf(c.camera, m.camera);
            markers[best] = m;   // struct: write the changed copy back
        }

        markers.Sort((a, b) => a.t.CompareTo(b.t));
        return warnings;
    }

    // Camera field of a caption entry: empty = keep the current value, "none" = no camera move, else a preset name.
    static string CameraOf(string entry, string current) =>
        string.IsNullOrEmpty(entry) ? current
        : string.Equals(entry, "none", StringComparison.OrdinalIgnoreCase) ? null
        : entry;

    // Wall-clock time of t = 0. If the header time cannot be read, the lines show the run time from 00:00:00.
    static DateTime StartClock(string recordedAt, float duration)
    {
        if (DateTime.TryParseExact(recordedAt, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime end))
            return end.AddSeconds(-duration);
        return DateTime.Today;
    }

    static void Add(List<LogLine> lines, float t, DateTime start, string text) =>
        lines.Add(new LogLine { t = t, text = $"{start.AddSeconds(t):HH:mm:ss}  {text}" });
}
