using System.Collections.Generic;
using UnityEngine;

// The third IMachineIO source (decisions 2, 59): instead of the live PLC (OpcUaMachineIO) or the keyboard,
// the PLC outputs come from a recording, at the replay controller's playhead. The scene scripts (stack light,
// belt, pusher, HMI) run unchanged and cannot tell the difference: that is the point of the interface.
// Writes are ignored: in a replay nobody controls the machine (no live PLC on the web, IEC 62443), and the
// plant model's sensor writes have no receiver. The recorded operator inputs (buttons, E-stop) are offered
// as extra read-only values, so the HMI and the E-stop mushroom can show what the operator did.
[RequireComponent(typeof(ReplayController))]
public class ReplayMachineIO : MonoBehaviour, IMachineIO
{
    ReplayController controller;

    // One time-ordered track per recorded signal: value v[i] holds from t[i] until t[i + 1].
    class Track
    {
        public float[] t;
        public int[] v;
    }

    readonly Dictionary<string, Track> tracks = new();

    // Gets the controller on the same GameObject and waits for the recording.
    void Awake()
    {
        controller = GetComponent<ReplayController>();
        controller.Loaded += BuildTracks;
    }

    void OnDestroy() => controller.Loaded -= BuildTracks;

    // Splits the recorded signal list (all signals mixed, in time order) into one track per signal name,
    // so each lookup is a binary search in a short array instead of a scan of the whole file.
    void BuildTracks()
    {
        var times = new Dictionary<string, List<float>>();
        var values = new Dictionary<string, List<int>>();
        foreach (SignalEvent e in controller.File.signals)
        {
            if (!times.TryGetValue(e.n, out List<float> tl))
            {
                times[e.n] = tl = new List<float>();
                values[e.n] = new List<int>();
            }
            tl.Add(e.t);
            values[e.n].Add(e.v);
        }
        tracks.Clear();
        foreach (var pair in times)
            tracks[pair.Key] = new Track { t = pair.Value.ToArray(), v = values[pair.Key].ToArray() };
    }

    // Value of a recorded signal at the playhead: the last entry at or before it.
    // Before the first entry (or without a recording) the given default is returned.
    public int Value(string signal, int fallback)
    {
        if (!controller.IsLoaded || !tracks.TryGetValue(signal, out Track track)) return fallback;
        int i = System.Array.BinarySearch(track.t, controller.Time);
        if (i < 0) i = ~i - 1;   // not an exact hit: ~i is the first later entry, so the one before it holds now
        else while (i + 1 < track.t.Length && track.t[i + 1] == track.t[i]) i++;   // several entries at the same time: the last wins
        return i >= 0 ? track.v[i] : fallback;
    }

    bool Bool(string signal) => Value(signal, 0) != 0;

    // ---------- IMachineIO reads: the recorded PLC outputs at the playhead ----------
    // Defaults before the first entry match "not connected" (-1 = unknown, as in OpcUaMachineIO).
    public bool MotorOn => Bool("motorOn");
    public bool GreenLamp => Bool("greenLamp");
    public bool YellowLamp => Bool("yellowLamp");
    public bool RedLamp => Bool("redLamp");
    public int State => Value("state", -1);
    public bool PusherExtend => Bool("pusherExtend");
    public int CountPassed => Value("countPassed", 0);
    public int CountPushed => Value("countPushed", 0);
    public int FaultCode => Value("faultCode", -1);
    public bool IsConnected => Bool("isConnected");

    // ---------- Recorded operator inputs (read by ReplayOperator and EStopVisual, not part of IMachineIO) ----------
    public bool StartPressed => Bool("startButton");
    public bool StopPressed => Bool("stopButton");
    public bool ResetPressed => Bool("resetButton");
    public bool EStopPushedIn => Bool("eStop");

    // ---------- IMachineIO writes: ignored in a replay ----------
    public void SetStartButton(bool pressed) { }
    public void SetStopButton(bool pressed) { }
    public void SetEStop(bool pressed) { }
    public void SetResetButton(bool pressed) { }
    public void SetPhotoEye(bool blocked) { }
    public void SetColourCode(int code) { }
    public void SetPusherExtended(bool reached) { }
    public void SetPusherRetracted(bool reached) { }
}
