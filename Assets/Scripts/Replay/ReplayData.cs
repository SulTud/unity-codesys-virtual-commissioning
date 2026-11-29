using System;
using System.Collections.Generic;

// Data layout of one replay recording (decision 60): one JSON file written by RecordingMachineIO
// and read by the replay source (M4 part 2). Plain [Serializable] classes because Unity's JsonUtility
// only serializes public fields of such classes (no dictionaries, no properties).
// Field names are short on purpose: the box samples repeat ~25 times per second per box,
// so every character of a key name is written tens of thousands of times.

// Whole file: header + four time-ordered lists. Times are seconds since the recording started.
[Serializable]
public class ReplayFile
{
    public ReplayHeader header = new ReplayHeader();
    public List<SignalEvent> signals = new List<SignalEvent>();   // PLC outputs (on change) + every write to the PLC
    public List<PlantEvent> plantEvents = new List<PlantEvent>(); // injected plant faults (jam, dense infeed)
    public List<BoxInfo> boxes = new List<BoxInfo>();             // one entry per box ever seen
    public List<BoxSample> samples = new List<BoxSample>();       // box poses at the sample rate
}

// Traceability (decision 60): which code produced this run, and how it was sampled.
// Must never contain the PC name, the Windows user or local paths: the file is shipped in the Web build.
[Serializable]
public class ReplayHeader
{
    public int formatVersion = 1;   // bump when the layout changes, so an old file is rejected instead of misread
    public string recordedAt;       // local date and time, ISO 8601
    public float sampleRate;        // box samples per second
    public string repoCommit;       // git HEAD at recording time ("unknown" outside the Editor or without git)
    public bool plcUncommitted;     // true if plc/ had uncommitted changes: the run used code not in repoCommit
    public string scene;            // Unity scene name
}

// One signal value at one time. n = PLC signal name (exactly as in the PLC, plus "isConnected").
// v = value as int: bools 0/1, INT signals as they are (-1 = unknown, like IMachineIO).
[Serializable]
public class SignalEvent
{
    public float t;
    public string n;
    public int v;
}

// One plant-model event: "jamArmed", "jammed", "jamCleared", "denseOn", "denseOff", "beltCleared".
// The replay re-creates the jam from these (the PLC never knew about it) and shows them as timeline markers.
[Serializable]
public class PlantEvent
{
    public float t;
    public string n;
}

// A box that appeared during the run. c = colour code as the colour sensor reports it (BoxColour: 1 red, 2 green).
[Serializable]
public class BoxInfo
{
    public int id;
    public int c;
    public float t;   // first time the box was seen
}

// Pose of one box at one time: position, rotation (quaternion) and uniform scale (the C key shrinks boxes away).
// A box is visible in the replay between its first and its last sample.
[Serializable]
public class BoxSample
{
    public float t;
    public int id;
    public float px, py, pz;
    public float rx, ry, rz, rw;
    public float s;
}

// ---------- Caption override file (decision 67 C, extended 2026-11-29 to option B: replace AND add) ----------
// Optional hand-written file next to a recording: <recording name>.captions.json. The automatic captions work for
// any recording; this file lets the final recording say more where it matters. Not part of the recording itself,
// so re-recording never loses it silently: an entry that no longer matches is reported as a warning.

// Whole file: a list of entries (JsonUtility needs a class around the list).
[Serializable]
public class CaptionFile
{
    public List<CaptionEntry> captions = new List<CaptionEntry>();
}

// One entry. With `match`: replaces the automatic marker with that title (e.g. "RESET refused") nearest to t
// (within 1 s). Without `match`: adds a new note marker at t. Empty fields keep the automatic value.
// camera = preset name to fly to ("Overview", "Sensors", "Pusher", "HMI"), "none" = no camera move.
[Serializable]
public class CaptionEntry
{
    public float t;
    public string match;
    public string title;
    public string caption;
    public string camera;
}
