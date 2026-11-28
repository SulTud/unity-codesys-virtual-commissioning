using System;
using System.Collections.Generic;
using UnityEngine;

// Event log of the HMI: remembers the last few PLC state changes and PLC link changes, with the PC time.
// Display only: it watches IMachineIO and writes nothing. One log feeds both HMI views (3D screen and overlay),
// so they always show the same lines.
public class HmiEventLog : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;
    [SerializeField] int maxEntries = 5;

    IMachineIO io;
    readonly List<string> entries = new();   // newest first
    bool externalFeed;                       // replay: lines come from the recording (SetEntries), not from watching io

    // Last values seen, to detect changes. -1 = nothing logged yet.
    bool wasConnected;
    int lastKey = -1;

    // Newest first. Views read it; only this class changes it.
    public IReadOnlyList<string> Entries => entries;

    // How many lines the log keeps; a view creates this many rows.
    public int MaxEntries => maxEntries;

    // Grows by one on every new line. A view redraws the list only when this changed (no work every frame).
    public int Version { get; private set; }

    // Gets the signal source once. Fail fast on a wrong Inspector setup (same pattern as StackLight).
    void Awake()
    {
        io = machineIOSource as IMachineIO;
        if (io == null)
        {
            Debug.LogError($"{name}: Machine IO Source is empty or is not an IMachineIO. Component disabled.", this);
            enabled = false;
        }
    }

    // Replay (decision 66): stop watching io; ReplayOperator sets the lines from the recording, so they carry the
    // recorded times and stay right when the viewer scrubs backwards (watching io would log a jump as a new line).
    public void UseExternalFeed() => externalFeed = true;

    // Replay: replaces all lines at once (newest first, at most maxEntries are kept).
    public void SetEntries(IReadOnlyList<string> newestFirst)
    {
        entries.Clear();
        for (int i = 0; i < newestFirst.Count && i < maxEntries; i++) entries.Add(newestFirst[i]);
        Version++;
    }

    // Compares the PLC link, state and fault code with the last frame and adds a line when they change.
    void Update()
    {
        if (externalFeed) return;

        // Link changes first: while not connected, state and faultCode are -1 and mean nothing.
        bool connected = io.IsConnected;
        if (connected != wasConnected)
        {
            Add(connected ? "PLC link up" : "PLC link lost");
            wasConnected = connected;
            lastKey = -1;   // after a reconnect, log the current state again
        }
        if (!connected) return;

        int state = io.State;
        int fault = io.FaultCode;
        if (state < 0) return;   // value not received yet

        // FAULT is logged only together with its code. State and code arrive as two separate OPC UA values,
        // so for a moment the state may already be FAULT while the code is still 0: wait for the code
        // instead of logging "FAULT code 0".
        if (state == HmiText.Fault && fault <= 0) return;

        // One number per situation: a plain state (0..4), or 100 + fault code while in FAULT.
        // A new fault code inside FAULT is therefore a new line too.
        int key = state == HmiText.Fault ? 100 + fault : state;
        if (key == lastKey) return;
        lastKey = key;

        Add(state == HmiText.Fault ? $"FAULT {HmiText.FaultName(fault)}" : HmiText.StateName(state));
    }

    // Logs an operator action on the HMI (his request 2026-11-26), e.g. "RESET pressed".
    // A press is not an acceptance: if the PLC refuses (e.g. RESET with the E-stop still in), no state line follows,
    // and the operator can see that in the list. The E-stop is not logged here: the HMI cannot see the hardwired
    // button, it shows up as the PLC state ESTOP.
    public void AddOperatorAction(string text) => Add(text);

    // Puts a time-stamped line at the top and drops the oldest one beyond maxEntries.
    void Add(string text)
    {
        entries.Insert(0, $"{DateTime.Now:HH:mm:ss}  {text}");
        if (entries.Count > maxEntries) entries.RemoveAt(entries.Count - 1);
        Version++;
    }
}
