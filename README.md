# ConveyorTwin: virtual commissioning of a colour sorting conveyor

A real PLC program (CODESYS, IEC 61131-3 Structured Text) drives a Unity 3D plant model over encrypted OPC UA.
The PLC was commissioned against the simulation before any hardware existed: **6 PLC logic defects and 4 commissioning
issues were found and fixed, and every PLC defect was reproduced by a failing test before it was fixed.**

- **Watch the replay in your browser:** https://sultud.github.io/unity-codesys-virtual-commissioning/
  (a recording of a real PLC run, not a live PLC; best viewed on desktop)
- **Video (about 1 min):** [watch on LinkedIn](https://www.linkedin.com/feed/update/urn:li:activity:7533795541286019072/)
- **Details:** [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) (design), [docs/TEST_PLAN.md](docs/TEST_PLAN.md) (test evidence and findings log)

## What it is

| Part | Technology | Role |
|---|---|---|
| Controller | CODESYS V3.5 SP22, CODESYS Control Win V3 x64 (soft PLC), Structured Text | **All machine logic:** state machine, box tracking, sorting, fault detection, interlocks |
| Plant model | Unity 6 (URP), C# | The "factory": belt physics, sensors, pneumatic pusher, operator panel, HMI. No machine logic |
| Communication | OPC UA (CODESYS server, OPC Foundation .NET client) | Basic256Sha256, Sign & Encrypt, user login, mutual certificate trust |
| Automated tests | Python, asyncua, pytest | 31 black-box tests against the running PLC (CODESYS soft PLC; the script plays the plant) |
| Web replay | Unity Web build | Plays back a recorded PLC run through the same scene scripts |

The rule that makes it virtual commissioning: **Unity contains no state machines, timers or interlocks.** It only shows
PLC outputs and sends sensor and button inputs, through one interface (`IMachineIO`). The PLC program would run
unchanged against real I/O.

```mermaid
flowchart LR
    subgraph PLC["CODESYS soft PLC (20 ms task)"]
        PRG["PLC_PRG<br/>I/O signals + counters"] --> CONV["FB_Conveyor<br/>state machine"]
        PRG --> SORT["FB_Sorter<br/>tracking + pusher"]
    end
    PLC <-->|"OPC UA server<br/>Sign & Encrypt"| OPC(("opc.tcp<br/>:4840"))
    OPC <-->|"live"| IO["OpcUaMachineIO"]
    OPC <-->|"tests"| PY["Python asyncua<br/>31 tests"]
    subgraph UNITY["Unity plant model"]
        IO --> REC["RecordingMachineIO<br/>(decorator)"]
        REC --> SCENE["Scene scripts via IMachineIO<br/>belt, sensors, pusher, HMI"]
    end
    REC -.->|"JSON recording"| FILE[("Replays/*.json")]
    FILE -.-> RIO["ReplayMachineIO<br/>(Web build)"] -.-> SCENE
```

## The machine

A 0.5 m/s belt carries red and green boxes. A colour sensor reads each box; a photo-eye in front of a pneumatic pusher
tells the PLC when a box arrives. Red boxes are pushed into a chute, green boxes pass to the end bin.
**Unknown boxes are pushed too (fail-safe): a wrong reject is cheap, a wrong pass reaches the customer.**

- **Box tracking:** a FIFO of colours between the two sensors. Box position comes from a virtual encoder (belt running
  time that only grows while the belt moves), so a Stop does not lose track of a box.
- **Arrival window:** each box must reach the photo-eye 2.3 s (+/- 0.2 s) of belt travel after its colour was read.
  Late: `BOX_MISSING` fault. Early: the box has no entry of its own and is pushed as unknown.
- **Pusher:** the PLC steps on reed switches (`pusherExtended`, `pusherRetracted`), not on time; a 2 s timeout per
  stroke detects a jammed cylinder.
- **Faults (first-out):** `SPACING`, `BOX_TOO_LONG`, `FIFO_OVERFLOW`, `EXTEND_TIMEOUT`, `RETRACT_TIMEOUT`, `BOX_MISSING`.
  Every fault stops the belt safely ("detect, don't guess") and needs a Reset once its cause is gone.

Signals (names identical in the PLC, in Unity and in the tests):

| Written by the plant (Unity / tests) | Read by the plant |
|---|---|
| `startButton`, `stopButton`, `eStop`, `resetButton` | `motorOn`, `pusherExtend` |
| `photoEye`, `colourCode` (0 none, 1 red, 2 green) | `redLamp`, `yellowLamp`, `greenLamp` |
| `pusherExtended`, `pusherRetracted` | `state`, `faultCode`, `countPassed`, `countPushed` |

## Bugs found in virtual commissioning

Every entry was found in this project's simulation. PLC defects were reproduced by a failing test before the fix
and re-tested after it (evidence: [findings log](docs/TEST_PLAN.md#findings-log)).

### PLC logic defects

#### 1. A normal Stop sent a red box into the good bin: time-based tracking
- **Found by:** code review while writing the test plan, confirmed by test T7 and live in the plant model.
- **Symptom:** Stop pressed while a red box travelled from the photo-eye to the pusher; after Start the pusher never
  extended and the box reached the good bin.
- **Cause (two parts):** the sorter aborted its sequence whenever the conveyor was not RUNNING, so it could not tell a
  normal Stop from an E-stop or a fault. And box tracking used a timer that counts real time, so even a kept sequence
  would have pushed at the wrong moment after a pause.
- **Fix:** a normal Stop pauses the sorting sequence (the valve keeps its state; only the E-stop removes energy). The
  timer was replaced by a virtual encoder: belt running time that only grows while the belt moves.
- **Lesson:** this is why real sortation lines track boxes with an encoder instead of a timer.

#### 2. An E-stop sent the box being pushed into the good bin
- **Found by:** test T6 (PLC only) and live in the plant model.
- **Symptom:** E-stop while a red box was in front of the pusher; after release, Reset and Start the pusher never
  extended and the box reached the good bin.
- **Cause:** on an E-stop or fault the sorter reset its sequence and forgot the box it was handling.
- **Fix:** the E-stop still removes energy at once (valve off, the spring retracts the cylinder), but the sequence is
  kept; after Reset and Start the push is repeated. The box in progress is always red or unknown, so pushing it later
  is always the safe direction.

#### 3. A fault could be cleared through the E-stop path
- **Found by:** code review, confirmed by test F6.
- **Symptom:** a fault may only be reset with the photo-eye free. Fault, then E-stop, release, Reset: the machine went
  to STOPPED and the fault was cleared although the beam was still blocked.
- **Cause:** one Reset cleared both the E-stop and the fault latch, and the E-stop path did not check the photo-eye.
- **Fix:** each stop needs its own Reset. The E-stop Reset clears only the E-stop; a pending fault brings the machine
  back to FAULT, which needs its own Reset with its own condition (like acknowledging every alarm separately).

#### 4. Sensor chatter could shift the tracking silently
- **Found by:** code review; proven by automated tests CH1 / CH2, which **failed** on the old PLC (a green box was
  pushed; a phantom push started).
- **Cause:** every rising edge counted as a new box. A colour signal that flickers 1-0-1 under one box created a phantom
  FIFO entry, and every later box was sorted by its neighbour's colour, with no fault.
- **Fix:** an off-delay input filter (100 ms) on both sensors: a rising edge is accepted at once (push timing
  unchanged), "box gone" only after 100 ms low. 100 ms = 5 cm of belt, far below the real minimum gap (~20 cm).

#### 5. A box removed or added between the sensors shifted every later box
- **Found by:** code review; proven by tests W1 / W2, which **failed** on the old PLC (W1: no fault at all; W2: an added
  red box took a green entry and passed).
- **Cause:** the PLC gave the oldest FIFO entry to whatever box reached the photo-eye next; it never checked *when* that
  box should arrive.
- **Fix:** an arrival window (common practice in tracking systems). Each entry is stamped with the belt odometer at the
  colour sensor; nominal travel 2300 ms (1.15 m, measured in the model) +/- 200 ms. Late: `BOX_MISSING` fault. Early:
  the box is pushed as unknown and the entry waits for its real box. The tolerance must stay below the shortest time
  between two boxes, otherwise the next box is taken for a missing one.

#### 6. After a pusher jam, the next good box was scrapped (found by the replay recorder)
- **Found by:** the first replay recording (built for the Web demo), reviewed frame by frame; proven by test J3, which
  **failed** on the old PLC.
- **Symptom:** red box pushed, the rod jams, `EXTEND_TIMEOUT`, rod freed, Reset, Start: the red push repeated
  (correct), but the green box behind it was pushed into the chute.
- **Cause:** every accepted Reset cleared the FIFO, a rule written before the arrival window existed. The belt was held
  during the jam and no box moved, so valid tracking was thrown away and good product scrapped.
- **Fix:** tracking is kept through E-stop and cylinder faults; only the Reset of a fault that itself broke the tracking
  (`SPACING`, `BOX_TOO_LONG`, `FIFO_OVERFLOW`, `BOX_MISSING`) clears it. This follows real tracking specifications,
  e.g. an airport baggage handling bid specification (2025): *"In case of ... an E-Stop condition or a power outage
  ... the PLC shall retain all baggage tracking information."* The arrival window still checks every box afterwards.

**Caught in design review, before the code was written:** the `BOX_TOO_LONG` watchdog would have reset while the belt
was held for a push (touching boxes missed), and a timed clean-up in the plant model would have deleted boxes still on
the belt (a desync that would have looked like a PLC bug).

### Commissioning and plant-model issues

#### 7. Pusher hit red boxes past their centre: I/O latency, not geometry
- **Symptom:** about half of the pushed red boxes hit the edge of the chute and fell out of the machine.
- **Measured, not guessed:** a read-only measuring script (`SortDiagnostics`) logged, for each push, the time from the
  beam cut to the PLC's `pusherExtend` command and the box position relative to the pusher plate.
- **Result:** geometry was right (40 cm from beam cut to plate centre = 800 ms at 0.5 m/s, the PLC's `positionDelay`).
  The command reached the plant 900-1000 ms after the beam cut: 100-200 ms of simulation I/O latency (OPC UA write,
  PLC cycle, ~100 ms subscription interval, physics step). The box offset matched latency x belt speed exactly.
- **Fix:** a commissioning value, not a model change: `positionDelay` 800 -> 650 ms. Verified with 30 red boxes, none lost.
- **Limit:** real I/O latency is a few milliseconds, so this value must be re-tuned on site (SAT).

#### 8. SPACING faults in normal flow: a bug in the plant model, not in the PLC
- **Cause:** the simulated infeed kept counting while the PLC held the belt for a push, so every push shortened the gap
  to the next box. The PLC reacted exactly as designed: it detected the violated operating condition and stopped safely.
- **Fix:** the infeed only advances while `motorOn` is TRUE (coupled to the main belt motor).
- **Lesson:** isolate a fault (PLC, communication or plant model) before changing PLC code.

#### 9. The E-stop was out of the operator's reach
- The control station of the first 3D layout stood behind the belt, facing away: the operator would reach across the
  running belt to hit the E-stop. Moved to the operator side (IEC 60204-1: E-stop readily accessible).

#### 10. A stray second OPC UA client
- While wiring the recorder, an unreferenced OPC UA client component was found on the stack light object, opening a
  second PLC session on every run since the first setup. Removed (least privilege: one client, one session).

## Safety and fault handling

- **E-stop** (IEC 60204-1): removes energy at once (belt off, valve off, spring retracts the cylinder). Releasing it does
  not restart anything: Reset, then a separate Start. The E-stop is a hardwired device only, never an HMI button
  (a frozen screen must not disable it).
- **Every stop has its own Reset**, accepted only when its cause is gone: E-stop released; photo-eye free; pusher rod home.
- **Stop is level-based and dominant, Start is edge-based:** holding Stop and pressing Start never starts the machine.
- **Start warning:** yellow blinks for 3 s before the belt moves.
- **Stack light:** green = running, yellow blinking = start warning, yellow steady = fault, red = emergency stop.
- **HMI** styled after ISA-101 (high-performance HMI): grey and calm, colour only for abnormal states; fault name plus
  an operator hint ("what to do"); event log with operator presses. The HMI holds no logic.

## Automated tests

31 black-box tests in `tests/` (Python, asyncua, pytest). The test script plays the plant (sensors, reed switches, a
simulated cylinder and a belt clock) against the running PLC, using only the 17 external signals that Unity uses.

| File | Covers |
|---|---|
| `test_conveyor.py` | Start warning, Stop, Stop dominance, E-stop, Reset rules (7) |
| `test_sorter.py` | Green passes, red and unknown pushed, FIFO order, Stop and E-stop during tracking (9) |
| `test_faults.py` | Fault codes, Reset refused / accepted, first-out, E-stop during a fault, jam timeouts, jam keeps tracking (10) |
| `test_chatter.py`, `test_window.py` | Sensor chatter, removed and added boxes (4) |
| `test_flow.py` | 100 random boxes, every box sorted right (1, marked `slow`) |

Checks are written as "within N ms", never "exactly now" (OPC UA latency is real), and every test starts from a known
state reached through signals only. Manual tests that cannot be automated (Reset Warm / Cold, live plant) are in
[docs/TEST_PLAN.md](docs/TEST_PLAN.md).

## Security (IEC 62443 principles)

- **Encrypted, authenticated OPC UA:** Sign & Encrypt plus username / password; no anonymous access.
- **Mutual certificate trust, by hand:** no auto-accept. Every certificate was trusted only after its thumbprint was
  checked against an independent source; the test client pins the server certificate by thumbprint.
- **Least privilege:** only buttons and sensor inputs are writable over OPC UA; outputs are read-only, internal
  variables and machine parameters are not exposed.
- **No live PLC on the web:** the Web build is a replay of a recording, and the OPC UA client is excluded from it.
- **Secrets stay out of git:** credentials, certificates and private keys are git-ignored; only an empty
  `opcua-credentials.example.json` template is committed.

## Design trade-offs

- **No "clear tracking" button.** After the operator clears the belt, the PLC still finishes the push it was doing (an
  empty push). Cost ~2 s, always the safe direction; a purge button would cost more than it brings.
- **Counters survive power loss, tracking does not.** Production counters are `RETAIN`; box tracking is cleared on
  power-up, because boxes may have been moved while the machine was off.
- **No plant-communication watchdog (heartbeat).** If the plant model stops while the PLC keeps state, the next run
  starts from a known state by procedure (Reset Warm, below). A fieldbus-style I/O watchdog is the professional fix and
  a possible next step.
- **Timed tracking instead of stop-and-push.** Stopping the belt at every box would remove the latency dependency but
  halve the throughput; tracking with an encoder is how real sortation lines work.
- **Two counters with two meanings.** `countPassed` counts the decision at the photo-eye, `countPushed` the completed
  push; a real line would count at a confirmation sensor in each bin.

## Known limitations

- `positionDelay` (650 ms) and `arrivalTime` (2300 ms) are tuned to the simulation's latency and to 0.3 m boxes; they
  must be re-tuned on site, and box length is not measured.
- Since the sensor input filter, dense infeed with gaps under ~5 cm is seen as one long object and gives
  `BOX_TOO_LONG` instead of `SPACING`. Both are safe stops.
- Two boxes swapped by hand during a stop are not detected (the colours stay in FIFO order).
- A box placed into the beam while the machine is stopped gives no new edge after Start.
- No automatic reconnect of the OPC UA client yet.
- The Web replay is built for desktop browsers; on phones it is untested.

## How to run

Requirements: Windows, CODESYS V3.5 SP22 with CODESYS Control Win V3 x64, Unity 6000.3, .NET 8 SDK (client
certificate tool), [uv](https://docs.astral.sh/uv/) (tests).

1. **PLC:** open `plc/ConveyorPLC.project`, start the Control Win runtime, log in and download. The OPC UA server
   needs a certificate (Security Screen > Devices) and a device user for the login.
2. **Credentials:** copy `opcua-credentials.example.json` to `opcua-credentials.json` (project root, git-ignored) and
   enter the OPC UA user.
3. **Unity client certificate:** `dotnet run --project tools/CertGen` (creates it in the ignored `pki/` folder; Unity's
   Mono runtime cannot create certificates itself). Then trust both sides: move the Unity certificate from
   Quarantined to Trusted in CODESYS, and the server certificate into `pki/trusted/certs`, after comparing thumbprints.
4. **Before every simulation session: CODESYS Online > Reset Warm, then Start.** Unity always starts with an empty belt,
   so the PLC must not keep tracking from the last session (a real machine is powered up after the belt was emptied).
5. **Play** the `SampleScene` with `ReplayMode > Replay` unticked (live). START / STOP / RESET on the HMI panel (mouse),
   E-stop on key `E`. Fault injection: `D` dense infeed, `C` clear the belt, `J` jam the pusher.
6. **Tests:** Unity not running; `cd tests`, `uv run python make_cert.py` once (trust it in CODESYS), then
   `uv run pytest -v -m "not slow"` (~5.5 min) and `uv run pytest -v -m slow` (100 boxes, ~4 min).

## How the replay recording was made

The Web replay plays `Assets/StreamingAssets/Replays/run_20261129_152954.json`, recorded from a live run of this PLC
program. The recorder sits between the scene and the OPC UA source as a decorator: it logs every PLC output change and
every write to the PLC, plus box poses at 25 Hz. The file header names the repository commit the run used
(`b3e3053`, no uncommitted PLC changes); the run started after a Reset Cold so the counters begin at 0. In replay mode
the same scene scripts read the recording through a third `IMachineIO` source instead of the PLC.

A recording is not proof on its own. The proof is reproducibility: with CODESYS (free) and this repository you can run
the same PLC and plant model, record your own run (`Recorder > Record`), and run the automated test suite.

## Repository layout

```
plc/ConveyorPLC.project      CODESYS project (PLC_PRG, FB_Conveyor, FB_Sorter, DUTs, Symbol Configuration)
Assets/Scripts/IO/           IMachineIO, OPC UA and keyboard sources
Assets/Scripts/Machine/      plant model: belt, sensors, pusher, stack light, operator panel, fault injector
Assets/Scripts/Hmi/          HMI view (UI Toolkit), event log
Assets/Scripts/Replay/       recorder, replay source, replay UI, orbit camera
tests/                       Python asyncua tests and the simulated plant for them
tools/CertGen/               client certificate tool (.NET)
docs/                        architecture, test plan and findings log
```

## Author

**Süleyman Nizamoğlu** · [LinkedIn](https://www.linkedin.com/in/s%C3%BCleyman-nizamo%C4%9Flu-98531123b/) · GitHub [SulTud](https://github.com/SulTud)

Copyright © 2026 Süleyman Nizamoğlu. All rights reserved. You are welcome to read and evaluate the code; no licence is
granted for reuse.
