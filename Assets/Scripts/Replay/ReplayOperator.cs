using System.Collections.Generic;
using UnityEngine;

// Plays the recorded operator and the recorded plant faults back into the scene (decisions 58, 59, 63b):
//   - HMI buttons light up while the recorded START / STOP / RESET is held; the HMI overlay cannot be clicked;
//   - the HMI event log shows the recorded lines up to the playhead (rebuilt on every jump, so it is right
//     also when the viewer scrubs backwards);
//   - the E-stop mushroom follows the recorded E-stop button;
//   - the pusher jam is re-created from the plant events (the PLC never knew about it).
// No machine logic: every value comes from the recording.
[RequireComponent(typeof(ReplayController), typeof(ReplayMachineIO))]
public class ReplayOperator : MonoBehaviour
{
    [SerializeField] HmiView hmiOverlay;      // clickable "HMI view" in live mode; locked here
    [SerializeField] HmiView hmiScreen;       // mirror on the 3D control box
    [SerializeField] HmiEventLog eventLog;    // shared by both HMI views
    [SerializeField] EStopVisual eStopVisual;
    [SerializeField] PusherActuator pusher;

    ReplayController controller;
    ReplayMachineIO io;
    List<ReplayEvents.LogLine> log;     // all HMI log lines of the recording, oldest first
    int shownLogCount = -1;              // how many lines are at or before the playhead (what is on screen)
    int jamState;                        // 0 none, 1 armed, 2 jammed: last state applied to the pusher
    readonly List<string> logBuffer = new();

    // Runs when ReplayMode activates the replay object, i.e. BEFORE the HMI views and the event log start
    // (ReplayMode runs first, DefaultExecutionOrder): so the overlay is locked before it connects its buttons.
    void Awake()
    {
        controller = GetComponent<ReplayController>();
        io = GetComponent<ReplayMachineIO>();
        if (hmiOverlay == null || hmiScreen == null || eventLog == null || eStopVisual == null || pusher == null)
        {
            Debug.LogError($"{name}: an HMI view, the Event Log, the E-stop Visual or the Pusher is not set. Component disabled.", this);
            enabled = false;
            return;
        }
        hmiOverlay.LockForReplay();          // the viewer watches, never presses (no live PLC on the web)
        eventLog.UseExternalFeed();          // the log comes from the recording, not from watching the IO
        eStopVisual.UseReplaySource(io);     // mushroom follows the recorded button, OperatorPanel is off
        controller.Loaded += OnLoaded;
        controller.Seeked += OnSeeked;
    }

    void OnDestroy()
    {
        if (controller == null) return;
        controller.Loaded -= OnLoaded;
        controller.Seeked -= OnSeeked;
    }

    void OnLoaded() => log = ReplayEvents.BuildLog(controller.File, controller.Duration);

    // A jump in time: the pusher cannot "travel" there, so it is put where it must be at the new time.
    void OnSeeked()
    {
        jamState = JamStateAt(controller.Time);
        pusher.SnapForReplay(jamState);
    }

    // Copies the recorded operator actions and plant faults into the scene for the current playhead.
    void Update()
    {
        if (!controller.IsLoaded || log == null) return;
        float now = controller.Time;

        // Recorded button positions: both HMI views show the same pressed state.
        ShowPress(HmiButton.Start, io.StartPressed);
        ShowPress(HmiButton.Stop, io.StopPressed);
        ShowPress(HmiButton.Reset, io.ResetPressed);

        // Event log: the newest lines at or before the playhead (only redrawn when the count changed).
        int count = CountAtOrBefore(now);
        if (count != shownLogCount)
        {
            shownLogCount = count;
            logBuffer.Clear();
            for (int i = count - 1; i >= 0 && logBuffer.Count < eventLog.MaxEntries; i--)
                logBuffer.Add(log[i].text);   // newest first, like the live log
            eventLog.SetEntries(logBuffer);
        }

        // Jam during normal play: arm and clear at the recorded times; the jam itself then strikes by the same
        // rule as live (rod passes 30 % on its way out). If it did not (frame timing), it is forced.
        int jam = JamStateAt(now);
        if (jam != jamState)
        {
            if (jam == 1) pusher.ArmJam();
            else if (jam == 0) pusher.ClearJam();
            else if (!pusher.IsJammed) pusher.SnapForReplay(2);
            jamState = jam;
        }
    }

    void ShowPress(HmiButton button, bool pressed)
    {
        hmiOverlay.ShowRecordedPress(button, pressed);
        hmiScreen.ShowRecordedPress(button, pressed);
    }

    // Number of log lines whose time is at or before t (the log is sorted by time).
    int CountAtOrBefore(float t)
    {
        int lo = 0, hi = log.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (log[mid].t <= t) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    // Jam state at time t from the last plant event at or before it (dense infeed events are ignored here).
    int JamStateAt(float t)
    {
        int state = 0;
        foreach (PlantEvent e in controller.File.plantEvents)
        {
            if (e.t > t) break;
            if (e.n == "jamArmed") state = 1;
            else if (e.n == "jammed") state = 2;
            else if (e.n == "jamCleared") state = 0;
        }
        return state;
    }
}
