using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

// Recording decorator (decision 61): sits between the scene scripts and the real machine IO source.
// Every IMachineIO call is passed on unchanged to the inner source (OpcUaMachineIO), so the machine behaves
// exactly as without it; on the way the recorder writes down what happened. The inner source is not changed.
// Records (decisions 59, 60):
//   - PLC outputs, whenever they change (polled here every frame, so no change is missed);
//   - every write to the PLC (buttons, sensors, reed switches), at the moment a scene script makes it;
//   - box poses at sampleRate (boxes move by physics, which cannot be replayed exactly);
//   - plant events from the fault injection (jam, dense infeed), which the PLC never sees.
// Everything uses Unity's main-thread clock (Time.time), so signals and boxes line up in the replay.
// On Play stop it writes one JSON file to Assets/StreamingAssets/Replays/.
// Put it on its own GameObject: dragging that object into a "Machine IO Source" field then picks this component.
public class RecordingMachineIO : MonoBehaviour, IMachineIO
{
    [SerializeField] MonoBehaviour innerSource;   // the real source: OpcUaMachineIO (KeyboardMachineIO also works)
    [SerializeField] bool record = true;          // off: only forwards, writes no file
    [SerializeField] float sampleRate = 25f;      // box samples per second (decision 59)
    [SerializeField] PusherActuator pusher;       // read-only: jam state for the plant events
    [SerializeField] FaultInjector faultInjector; // read-only: dense infeed state for the plant events

    // PLC outputs polled every frame. Order must match ReadOutputs().
    static readonly string[] OutputNames =
        { "motorOn", "greenLamp", "yellowLamp", "redLamp", "state", "pusherExtend",
          "countPassed", "countPushed", "faultCode", "isConnected" };

    IMachineIO inner;
    readonly ReplayFile file = new ReplayFile();
    readonly int[] outputs = new int[10];       // this frame's output values
    readonly int[] lastOutputs = new int[10];   // last recorded output values
    bool haveOutputs;                           // false until the first snapshot is written
    float startTime;
    float lastFrameTime;                        // Now at the last recorded frame; Time.time is not reliable during Play stop
    float nextSample;
    int jamState;                               // 0 none, 1 armed, 2 jammed (last recorded)
    bool denseState;                            // last recorded dense infeed state
    int clearCount;                             // last recorded number of belt clears (key C)
    bool saved;

    // Boxes are tracked by their GameObject, not by BoxColour: the C key removes BoxColour first
    // and then animates the box away, and that animation must be in the recording too.
    readonly List<TrackedBox> tracked = new List<TrackedBox>();
    readonly HashSet<int> seen = new HashSet<int>();  // instance ids of boxes already given a replay id
    int nextBoxId = 1;

    class TrackedBox
    {
        public int id;
        public Transform tr;
    }

    // Resolves the inner source. Fail fast: without it every scene script would get NullReferenceExceptions,
    // so one clear error names the cause. Missing pusher / injector only lose the plant events (warning).
    void Awake()
    {
        inner = innerSource as IMachineIO;
        if (inner == null || ReferenceEquals(innerSource, this))
        {
            Debug.LogError($"{name}: Inner Source is empty, not an IMachineIO, or this recorder itself. Component disabled.", this);
            enabled = false;
            return;
        }
        if (pusher == null || faultInjector == null)
            Debug.LogWarning($"{name}: Pusher or Fault Injector not set: jam / dense infeed will not be recorded.", this);

        startTime = Time.time;
        file.header.sampleRate = sampleRate;
        file.header.scene = gameObject.scene.name;
    }

    // Called by ReplayMode BEFORE this component's Awake (decision 66): forward to the replay source instead of
    // the live PLC, and record nothing (a replay of a replay would only copy the file).
    public void ConfigureForReplay(MonoBehaviour replaySource)
    {
        innerSource = replaySource;
        record = false;
    }

    // Seconds since the recording started; the time base of every entry in the file.
    float Now => Time.time - startTime;

    // ---------- IMachineIO: reads are passed through unchanged ----------
    public bool MotorOn => inner.MotorOn;
    public bool GreenLamp => inner.GreenLamp;
    public bool YellowLamp => inner.YellowLamp;
    public bool RedLamp => inner.RedLamp;
    public int State => inner.State;
    public bool PusherExtend => inner.PusherExtend;
    public int CountPassed => inner.CountPassed;
    public int CountPushed => inner.CountPushed;
    public int FaultCode => inner.FaultCode;
    public bool IsConnected => inner.IsConnected;

    // ---------- IMachineIO: writes are noted first, then passed on ----------
    public void SetStartButton(bool pressed)      { Note("startButton", pressed);     inner.SetStartButton(pressed); }
    public void SetStopButton(bool pressed)       { Note("stopButton", pressed);      inner.SetStopButton(pressed); }
    public void SetEStop(bool pressed)            { Note("eStop", pressed);           inner.SetEStop(pressed); }
    public void SetResetButton(bool pressed)      { Note("resetButton", pressed);     inner.SetResetButton(pressed); }
    public void SetPhotoEye(bool blocked)         { Note("photoEye", blocked);        inner.SetPhotoEye(blocked); }
    public void SetColourCode(int code)           { Note("colourCode", code);         inner.SetColourCode(code); }
    public void SetPusherExtended(bool reached)   { Note("pusherExtended", reached);  inner.SetPusherExtended(reached); }
    public void SetPusherRetracted(bool reached)  { Note("pusherRetracted", reached); inner.SetPusherRetracted(reached); }

    // Adds one signal entry (bool as 0/1). Ignored when recording is off or the file is already written.
    void Note(string signal, bool value) => Note(signal, value ? 1 : 0);
    void Note(string signal, int value)
    {
        if (!record || saved) return;
        file.signals.Add(new SignalEvent { t = Now, n = signal, v = value });
    }

    // Once per frame, after physics, Update and coroutines have moved everything: record what changed.
    // LateUpdate so the box poses of this frame are final (the C key's shrink animation runs after Update).
    void LateUpdate()
    {
        if (!record || saved) return;
        lastFrameTime = Now;  // recording length for the save log
        RecordOutputs();
        RecordPlantEvents();
        if (Time.time >= nextSample)
        {
            nextSample = Mathf.Max(nextSample + 1f / sampleRate, Time.time);  // at most one sample per frame
            SampleBoxes();
        }
    }

    // Writes every PLC output that differs from its last recorded value; the first call writes all of them,
    // so the replay starts from a complete, known state.
    void RecordOutputs()
    {
        ReadOutputs();
        for (int i = 0; i < outputs.Length; i++)
        {
            if (haveOutputs && outputs[i] == lastOutputs[i]) continue;
            file.signals.Add(new SignalEvent { t = Now, n = OutputNames[i], v = outputs[i] });
            lastOutputs[i] = outputs[i];
        }
        haveOutputs = true;
    }

    // Fills `outputs` from the inner source, in the order of OutputNames.
    void ReadOutputs()
    {
        outputs[0] = inner.MotorOn ? 1 : 0;
        outputs[1] = inner.GreenLamp ? 1 : 0;
        outputs[2] = inner.YellowLamp ? 1 : 0;
        outputs[3] = inner.RedLamp ? 1 : 0;
        outputs[4] = inner.State;
        outputs[5] = inner.PusherExtend ? 1 : 0;
        outputs[6] = inner.CountPassed;
        outputs[7] = inner.CountPushed;
        outputs[8] = inner.FaultCode;
        outputs[9] = inner.IsConnected ? 1 : 0;
    }

    // Turns changes of the injected plant faults into named events (jam: none -> armed -> jammed -> cleared;
    // dense infeed on / off; belt cleared by the operator).
    void RecordPlantEvents()
    {
        if (pusher != null)
        {
            int jam = pusher.IsJammed ? 2 : pusher.JamArmed ? 1 : 0;
            if (jam != jamState)
            {
                string evt = jam == 1 ? "jamArmed" : jam == 2 ? "jammed" : "jamCleared";
                file.plantEvents.Add(new PlantEvent { t = Now, n = evt });
                jamState = jam;
            }
        }
        if (faultInjector != null && faultInjector.IsDense != denseState)
        {
            denseState = faultInjector.IsDense;
            file.plantEvents.Add(new PlantEvent { t = Now, n = denseState ? "denseOn" : "denseOff" });
        }
        if (faultInjector != null && faultInjector.ClearCount != clearCount)
        {
            clearCount = faultInjector.ClearCount;
            file.plantEvents.Add(new PlantEvent { t = Now, n = "beltCleared" });   // the replay caption "Operator clears the belt"
        }
    }

    // Registers boxes that appeared since the last sample, then writes the pose of every box still alive.
    // FindObjectsByType 25 times per second is fine for ~10 boxes; a box registry would be needed for hundreds.
    void SampleBoxes()
    {
        foreach (BoxColour box in FindObjectsByType<BoxColour>(FindObjectsSortMode.None))
        {
            if (!seen.Add(box.gameObject.GetInstanceID())) continue;  // already tracked
            var tb = new TrackedBox { id = nextBoxId++, tr = box.transform };
            tracked.Add(tb);
            file.boxes.Add(new BoxInfo { id = tb.id, c = box.Code, t = Now });
        }

        float now = Now;
        for (int i = tracked.Count - 1; i >= 0; i--)
        {
            Transform tr = tracked[i].tr;
            if (tr == null) { tracked.RemoveAt(i); continue; }  // destroyed (bin, kill plane, C key): no more samples
            Vector3 p = tr.position;
            Quaternion r = tr.rotation;
            file.samples.Add(new BoxSample
            {
                t = now, id = tracked[i].id,
                px = p.x, py = p.y, pz = p.z,
                rx = r.x, ry = r.y, rz = r.z, rw = r.w,
                s = tr.localScale.x,  // boxes are uniform cubes
            });
        }
    }

    // Play stop disables every component: write the file once. Writes that other scripts make in their own
    // OnDisable after this point (button releases) are not in the file; the replay ends at this moment anyway.
    void OnDisable()
    {
        if (!record || saved || inner == null) return;
        saved = true;
        Save();
    }

    // Fills the header and writes the JSON file. Errors are logged, never thrown: a failed save
    // must not break stopping Play.
    void Save()
    {
        try
        {
            file.header.recordedAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
            file.header.repoCommit = GitInfo.ShortCommit();
            file.header.plcUncommitted = GitInfo.HasChanges("plc");

            string dir = Path.Combine(Application.streamingAssetsPath, "Replays");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"run_{DateTime.Now:yyyyMMdd_HHmmss}.json");
            File.WriteAllText(path, JsonUtility.ToJson(file));
            Debug.Log($"[Recorder] Saved {file.signals.Count} signals, {file.plantEvents.Count} plant events, " +
                      $"{file.boxes.Count} boxes, {file.samples.Count} box samples ({lastFrameTime:F1} s) to StreamingAssets/Replays/{Path.GetFileName(path)}");
        }
        catch (Exception e)
        {
            Debug.LogError($"[Recorder] Could not save the recording: {e.Message}");
        }
    }
}

// Reads the git state for the replay header (traceability, decision 60). Editor only: a build has no repository.
// Any failure (git not installed, not a repository) gives "unknown" instead of an error.
static class GitInfo
{
    // Short hash of the current commit, e.g. "3f322ec".
    public static string ShortCommit()
    {
        string hash = Run("rev-parse --short HEAD");
        return string.IsNullOrEmpty(hash) ? "unknown" : hash;
    }

    // True if the given folder has uncommitted changes (git status prints one line per changed file).
    public static bool HasChanges(string folder) => !string.IsNullOrEmpty(Run($"status --porcelain -- {folder}"));

    // Runs git in the project folder and returns its output, or null. Waits at most 3 s.
    static string Run(string args)
    {
#if UNITY_EDITOR
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git", args)
            {
                WorkingDirectory = Directory.GetParent(Application.dataPath).FullName,  // project root, never written to the file
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            string output = p.StandardOutput.ReadToEnd().Trim();
            return p.WaitForExit(3000) && p.ExitCode == 0 ? output : null;
        }
        catch (Exception)
        {
            return null;
        }
#else
        return null;
#endif
    }
}
