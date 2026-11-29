# ConveyorTwin architecture

How the PLC, the communication layer, the plant model, the tests and the replay fit together, and why they are
built this way. The project overview is in the [README](../README.md); test evidence is in [TEST_PLAN.md](TEST_PLAN.md).

## 1. The one rule

**All machine logic lives in the PLC.** Unity is only the plant model: it simulates what the PLC would see and drive on
real hardware (belt, sensors, cylinder, buttons, lamps) and shows the result. No state machine, timer or interlock in
Unity. This is what makes the simulation a test of the PLC program: the same Structured Text would run against real I/O.

```mermaid
flowchart TB
    subgraph PLC["CODESYS Control Win V3 x64, MainTask 20 ms"]
        PRG["PLC_PRG: OPC UA signals, RETAIN counters, wiring"]
        CONV["FB_Conveyor: machine state, lamps, Reset rules"]
        SORT["FB_Sorter: input filter, tracking, arrival window,<br/>pusher sequence, fault detection"]
        PRG --> CONV --> SORT
    end
    PLC <--> SRV(("OPC UA server<br/>opc.tcp://:4840"))
    SRV <--> OPCIO["OpcUaMachineIO<br/>(only class that knows OPC UA)"]
    SRV <--> TESTS["tests/: Python asyncua<br/>plant.py plays the plant"]
    OPCIO --> REC["RecordingMachineIO (decorator)"]
    RIO["ReplayMachineIO<br/>(reads a recording)"] -.->|"replay mode"| REC
    REC --> IFACE{{"IMachineIO"}}
    IFACE --> SCENE["Scene scripts: ConveyorBelt, PhotoEye, ColourSensor,<br/>PusherActuator, StackLight, OperatorPanel, HmiView, BoxSpawner"]
```

## 2. PLC program

### Structure
| POU | Responsibility |
|---|---|
| `PLC_PRG` | Composition root. Holds the 17 OPC UA signals (their node IDs are `PLC_PRG.<name>`, so they stay here), calls the FBs, maps outputs, counts the sorter's pulses into `VAR RETAIN` counters. |
| `FB_Conveyor` | Owns the machine state (`E_ConveyorState`: STOPPED, STARTING, RUNNING, ESTOP, FAULT), the start warning, the stack light and the Reset rules. |
| `FB_Sorter` | Only reports: it never changes the machine state, it raises `fault` + `faultCode` and `FB_Conveyor` decides. Contains the box tracking and the pusher sequence. |
| DUTs | `E_ConveyorState`, `E_SortStep` (IDLE, WAIT_POSITION, EXTEND, RETRACT), `E_Colour`, `E_FaultCode`. |

**Call order matters.** `FB_Conveyor` runs before `FB_Sorter`, so a fault Reset and the clearing of the fault latch
happen in the same cycle (otherwise the machine would fall straight back into FAULT). The price: `holdBelt` from the
sorter reaches the conveyor one cycle (20 ms, ~1 cm of belt) late, an unavoidable scan-order delay in a feedback loop.

### Machine states
```mermaid
stateDiagram-v2
    [*] --> STOPPED
    STOPPED --> STARTING: Start edge (no Stop held)
    STARTING --> RUNNING: 3 s warning done
    STARTING --> STOPPED: Stop
    RUNNING --> STOPPED: Stop (tracking paused, kept)
    STOPPED --> ESTOP: E-stop
    STARTING --> ESTOP: E-stop
    RUNNING --> ESTOP: E-stop
    FAULT --> ESTOP: E-stop
    RUNNING --> FAULT: sorter fault
    ESTOP --> STOPPED: released + Reset
    ESTOP --> FAULT: released + Reset, fault still pending
    FAULT --> STOPPED: Reset, photo-eye free and rod home
```
E-stop has the highest priority, then FAULT. Leaving ESTOP or FAULT never restarts the belt: a separate Start is
needed (IEC 60204-1). Stop is level-based and dominates the edge-based Start.

### Box tracking in FB_Sorter
1. **Input filter:** off-delay filter (TOF, 100 ms) on the colour sensor and the photo-eye. A rising edge passes at
   once, a drop counts only after 100 ms low, so signal chatter cannot create phantom boxes.
2. **Belt odometer:** `beltTime` grows by the cycle time only while the belt really moves (enabled and not held). This
   is the virtual encoder: a Stop freezes it, so positions stay right.
3. **FIFO:** each colour edge stores the colour and the odometer stamp (8 entries; overflow is a fault).
4. **Arrival window:** the oldest entry must reach the photo-eye after 2300 ms +/- 200 ms of belt travel. Too old and no
   box: `BOX_MISSING`. A box arriving too early has no entry of its own: pushed as unknown, the entry stays.
5. **Pusher sequence:** at the photo-eye edge, red or unknown starts WAIT_POSITION (650 ms of belt travel to the plate
   centre), then holds the belt, EXTEND until `pusherExtended`, RETRACT until `pusherRetracted`, release the belt.
   Green passes. A stroke longer than 2 s is a jam (`EXTEND_TIMEOUT` / `RETRACT_TIMEOUT`).
6. **Stops:** a normal Stop pauses the sequence (valve keeps its state). E-stop and FAULT abort it: valve off at once,
   but `step` and the travel are kept, so the push repeats after Reset + Start.
7. **Faults are first-out:** the first fault code is kept until its Reset (the root cause, not the consequences).
   Only the Reset of a fault that broke the tracking clears the FIFO (`SPACING`, `BOX_TOO_LONG`, `FIFO_OVERFLOW`,
   `BOX_MISSING`); E-stop and cylinder faults keep it.

### Parameters (FB inputs with defaults)
| Parameter | Value | Meaning | Re-tune on site? |
|---|---|---|---|
| `positionDelay` | 650 ms | photo-eye edge to plate centre (40 cm at 0.5 m/s = 800 ms, minus ~150 ms measured simulation latency) | yes |
| `arrivalTime` / `arrivalTolerance` | 2300 / 200 ms | colour sensor to photo-eye, 1.15 m | yes |
| `maxBlockedTime` | 1 s | photo-eye blocked longer = `BOX_TOO_LONG` (a 0.3 m box takes 0.6 s + filter) | if box size changes |
| `maxStrokeTime` | 2 s | cylinder stroke timeout (normal stroke 1 s) | yes |
| `sensorFilterTime` | 100 ms | input off-delay | rarely |

## 3. Communication: OPC UA

- **Server:** the CODESYS OPC UA server, configured by the Symbol Configuration. Buttons and sensor inputs ReadWrite,
  outputs Read; internal variables and parameters are not exposed (least privilege).
- **Security:** Sign & Encrypt plus username / password, no anonymous login, certificates trusted by hand on both sides.
  The Unity client uses **Basic256Sha256**, because Unity's Mono runtime lacks RSA-PSS and RSA-OAEP-SHA256 (proven
  with a test program on Unity's own runtime); the Python client uses Aes256_Sha256_RsaPss.
- **Reads:** one subscription (publishing interval ~100 ms). The callbacks run on a background thread and only store
  values; scene scripts read the stored values on Unity's main thread.
- **Writes:** on change only (never every frame). On connect the operator panel sends the true position of every button
  once, because a real button is wired to the PLC and the PLC must never keep a stale value.
- **Mono workarounds, documented:** the OPC Foundation .NET library is pinned to 1.5.375.457 (newer socket code fails on
  Mono), the client connects to `127.0.0.1` instead of `localhost`, and the client certificate is created outside Unity
  by `tools/CertGen` (the library cannot create certificates on Mono). All three are worth revisiting when Unity moves
  to CoreCLR.
- **Connection loss:** Unity shows a safe state (belt stopped, lamps off) and logs it; no automatic reconnect yet.

### Latency budget (measured in the simulation)
OPC UA write + PLC cycle (20 ms) + subscription (~100 ms) + physics step (20 ms) = **100-200 ms** from a sensor edge to
the plant seeing the PLC's reaction. Real I/O is a few milliseconds, which is why `positionDelay` is a commissioning
value, not a constant.

## 4. Plant model (Unity)

### IMachineIO
One interface between the scene and any signal source: 9 PLC outputs as read-only properties, 8 setters for buttons and
sensors, and `IsConnected`. Sources:

| Source | Use |
|---|---|
| `OpcUaMachineIO` | live PLC (the only class that references the OPC UA library) |
| `KeyboardMachineIO` | manual check of the scene without a PLC; forces values, never imitates PLC logic |
| `ReplayMachineIO` | a recording (Web build) |
| `RecordingMachineIO` | decorator around any source: forwards everything and records it |

The split is enforced by the compiler: the scene scripts live in the assembly `ConveyorTwin`, which has no reference to
the OPC UA library; only `ConveyorTwin.OpcUa` has. The Web build excludes `ConveyorTwin.OpcUa` completely.

### What the plant simulates
- **Belt:** a kinematic rigidbody moved back and forth each physics step, so the physics engine carries the boxes while
  the belt stays in place; runs only while `motorOn`. The rubber texture and the end drums scroll at the same speed.
- **Sensors:** the photo-eye is a raycast that any collider can break (a real beam); the colour sensor reads only boxes.
- **Pneumatic pusher:** single-acting cylinder with spring return: extends while `pusherExtend`, retracts on its own
  when the valve closes (also on E-stop), reports both reed switches.
- **Infeed:** spawns boxes at an interval of belt running time (coupled to the belt motor).
- **Fault injection** (`FaultInjector`, keys): `D` dense infeed, `C` operator clears the belt, `J` the pusher rod jams
  mid-stroke. These are plant faults: the PLC is not told and must detect them itself.

### HMI and operator panel
- One UI Toolkit layout shown twice by the same view class: on a 3D screen on the control box (where a real HMI sits)
  and as a readable overlay (for video and browser). The two can never differ.
- `OperatorPanel` is the single writer of the operator signals: START / STOP / RESET by mouse on the HMI (momentary),
  E-stop only on a key (latching, like a real mushroom button). The HMI only reports presses and holds no logic.

## 5. Replay and Web build

- **Recording format:** one JSON file: header (format version, date, sample rate, repository commit, "PLC uncommitted"
  flag, scene), every PLC output change and every write to the PLC, plant events (jam, dense infeed, belt cleared), and
  box poses at 25 Hz.
- **Why this hybrid:** PLC signals are replayed through `IMachineIO` into the normal scene scripts (so the replay also
  proves the interface), while boxes are replayed as recorded poses without physics. Re-simulating physics would differ
  per frame rate and could show a push failure that never happened.
- **Viewer:** timeline with event markers (click = jump), automatic captions generated from the recorded signals (a
  RESET is called "refused" only if the recorded state did not change, with the recorded reason), an optional caption
  file per recording that replaces or adds captions, orbit camera with presets and a pan limit, and an automatic camera
  that flies to jams and faults only while the viewer is not moving the camera.
- **Web build:** the same scene, switched by a `ReplayMode` component (always replay on the web); OPC UA excluded, no
  audio, served from GitHub Pages.

## 6. Tests

- **Black-box:** the tests use only the 17 external signals, like Unity. No internal variable is exposed for testing.
- **The test is the plant:** `tests/plant.py` simulates the cylinder (a background thread that answers `pusherExtend`
  with the reed switches, with a jam switch) and a belt clock that only runs while `motorOn`, so boxes arrive at
  physically possible times.
- **Known state through signals:** before each test: idle inputs, E-stop press and release, Reset, check STOPPED; if
  that fails, the test does not start. Counters are checked as differences (they are retained).
- **Timing:** "within N ms", never "exactly now"; a "test too slow" guard keeps a slow harness from looking like a PLC
  result.
- **Proof before fix:** for every PLC defect since the suite existed, the new test was run on the old PLC first and had
  to fail.

## 7. Key decisions (why this, not that)

| Decision | Rejected alternative | Reason |
|---|---|---|
| Virtual encoder for tracking | TON timer in real time | a timer keeps counting during a Stop |
| E-stop = abort + valve off, sequence kept | forget the box on E-stop | the box in progress is red or unknown: pushing it later is always safe |
| Own Reset per stop | one Reset for everything | a fault could be cleared through the E-stop path |
| Faults reported by the sorter, state owned by the conveyor FB | each FB changes the state | one owner of the machine state |
| Retain tracking through E-stop and jams | clear it on every Reset | belt held, no box moved; follows real tracking specifications |
| Basic256Sha256 for Unity | a separate .NET bridge to keep Aes256 | standard, current policy; a bridge would add a process to secure and run |
| Recorder as a decorator | recording inside the OPC UA class | OPC UA callbacks run on a background thread without Unity's clock |
| Replay of recorded box poses | re-simulating physics | physics differs per frame rate; a replay must show what happened |
| Reset Warm before each session | Unity presses Stop on exit / heartbeat watchdog | a plant never presses its own Stop; the watchdog is the next step |
