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
