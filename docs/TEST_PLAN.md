# ConveyorTwin test plan: sorting and FAULT handling

Virtual commissioning test plan for the conveyor + colour sorting station.
The PLC program (`plc/ConveyorPLC.project`: `PLC_PRG` as the I/O layer, `FB_Conveyor`, `FB_Sorter`) is tested in two parts:

- **Part A, PLC only:** Unity is not running; every input is written by hand with CODESYS Write Values. Proves the logic in isolation.
- **Part B, live plant model:** Unity drives the inputs with real box flow over OPC UA. Run only after Part A has passed.

Design references: decisions 6 and 8 (Start/Stop/E-stop, IEC 60204-1), 24 (sorting), 26 (detect, don't guess), 27 (FAULT state), 30 (FB_Conveyor) in the project notes.
This plan is also the regression suite: after any PLC change, run it again.
Results go into the summary table and every FAIL into the findings log at the end.

Version under test: uncommitted, based on 552df48 / PLC build 2026-11-11 evening, after the FB_Conveyor refactor.
Tester: Süleyman  Date: 2026-11-11

---

## 0. Conventions and setup

### How to write a value (CODESYS, online)
1. In the PLC_PRG online view, click the **Prepared value** cell of the variable and enter the value.
2. Debug > **Write Values** (Ctrl+F7). All prepared values are written in the same cycle.

Internal FB variables are written the same way after expanding `sorter` in the PLC_PRG online view (e.g. `sorter.boxCount`).

### Where to write
- Inputs (`colourCode`, `photoEye`, buttons, reed switches) are written at the TOP level of PLC_PRG, never as `conveyor.<input>` or `sorter.<input>`: PLC_PRG passes its own value into the FBs every cycle and would overwrite it. Only the variables named `sorter.<name>` in the steps are written inside the FB.

### Expected values of E_FaultCode
NONE = 0, SPACING = 1, BOX_TOO_LONG = 2, FIFO_OVERFLOW = 3, EXTEND_TIMEOUT = 4, RETRACT_TIMEOUT = 5, BOX_MISSING = 6.

Note (2026-11-24): since the arrival window (findings log #9) a box must reach the photo-eye 2.3 s +/- 0.2 s of belt running after its colour edge. The manual Part A steps write the eye right after the colour, so in a manual run that box is "early" and pushed as unknown. The automated suite (`tests/`, belt clock in `plant.py`) is the reference for Part A now.

### Part A setup (do once, and again where a test says "Reset Warm")
1. Unity is NOT in Play mode (otherwise Unity overwrites the inputs).
2. CODESYS: Online > Login, then Online > **Reset Warm**, then Debug > Start.
3. Write `pusherRetracted := TRUE` (the cylinder is home; nobody else writes it in Part A).
4. Write `sorter.maxBlockedTime := T#30S`. Reason: writing `photoEye` TRUE then FALSE by hand takes 2-3 s, a real box blocks the beam for 0.6 s; with the default 1 s every manual test would end in BOX_TOO_LONG. F2 sets it back to 1 s.
5. Check: `state` = STOPPED, all lamps FALSE, `sorter.boxCount` = 0, `faultCode` = NONE.

Do steps 3-4 once now. Rule for later: a Reset Warm (or a new download) sets every variable back to its initial value (exception since decision 47: the RETAIN counters `countPassed` / `countPushed` survive a Reset Warm), so your hand-written values are lost (`pusherRetracted` FALSE again, `maxBlockedTime` 1 s, `positionDelay` 800 ms). Only if you do a Reset Warm in the middle of Part A, write steps 3-4 again before the next test.

---

## Part A: PLC only (Write Values)

### A0 Conveyor basics (Start / Stop / E-stop / Reset, IEC 60204-1)
Purpose: the 7 conveyor tests of 2026-10-27, now written down; they cover FB_Conveyor directly. Start each from STOPPED with no box (`photoEye` FALSE).

**A0.1 Start warning, then run**
1. Write `startButton := TRUE`, then `startButton := FALSE`.
2. Look, during 3 s: `state` = STARTING, `yellowLamp` toggles about every 0.5 s, `motorOn` FALSE, `greenLamp` FALSE.
3. Look, after 3 s: `state` = RUNNING, `greenLamp` TRUE, `motorOn` TRUE, `yellowLamp` FALSE.

Result: Passed

**A0.2 Stop while running**
1. (RUNNING.) Write `stopButton := TRUE`, then `stopButton := FALSE`.
2. Look: `state` = STOPPED, all lamps FALSE, `motorOn` FALSE.

Result: Passed

**A0.3 Stop dominates Start**
1. Write `stopButton := TRUE` and leave it.
2. Write `startButton := TRUE`, then `startButton := FALSE`. Look: `state` stays STOPPED.
3. Write `stopButton := FALSE`. Look: `state` stays STOPPED (Start acts on the edge only, the edge is gone).

Result: Passed

**A0.4 Stop during the start warning**
1. Write `startButton := TRUE`, then `startButton := FALSE`. Within 3 s, write `stopButton := TRUE`, then `stopButton := FALSE`.
2. Look: `state` = STOPPED, `motorOn` never TRUE.

Result: Passed

**A0.5 E-stop while running; Reset refused while the E-stop is still pushed in**
1. Start the machine: write `startButton := TRUE`, then `startButton := FALSE`, wait 3 s (`state` = RUNNING).
2. Write `eStop := TRUE`. Look: `state` = ESTOP, `redLamp` TRUE, `yellowLamp` FALSE, `greenLamp` FALSE, `motorOn` FALSE.
3. Write `resetButton := TRUE`, then `resetButton := FALSE`. Look: `state` stays ESTOP.
4. Write `startButton := TRUE`, then `startButton := FALSE`. Look: `state` stays ESTOP.

Result: Passed

**A0.6 Release + Reset; Reset does not start the machine**
1. (From A0.5.) Write `eStop := FALSE`. Look: `redLamp` TRUE and `yellowLamp` TRUE steady (waiting for reset), `state` still ESTOP.
2. Write `startButton := TRUE`, then `startButton := FALSE`. Look: `state` stays ESTOP (Start without Reset is ignored).
3. Write `resetButton := TRUE`, then `resetButton := FALSE`. Look: `state` = STOPPED, all lamps FALSE, `motorOn` FALSE.
4. Write `startButton := TRUE`, then `startButton := FALSE`. Look: a FULL 3 s warning (STARTING), then RUNNING.

Result: Passed

**A0.7 E-stop during the start warning**
1. From STOPPED: write `startButton := TRUE`, then `startButton := FALSE`. Within 3 s, write `eStop := TRUE`.
2. Look: `state` = ESTOP, `motorOn` never TRUE.
3. Write `eStop := FALSE`, then `resetButton := TRUE`, then `resetButton := FALSE`. Look: STOPPED.

Result: Passed

### A1 (T1) Green box passes
Purpose: a green box goes on to the end bin without a push (decision 24).
1. Write `startButton := TRUE`, then `startButton := FALSE`, wait 3 s (`state` = RUNNING).
2. Write `colourCode := 2`, then `colourCode := 0`. Look: `sorter.boxCount` = 1.
3. Write `photoEye := TRUE`, then `photoEye := FALSE`. Look: `countPassed` +1, `sorter.boxCount` = 0, `sorter.step` = IDLE.
4. Throughout: `pusherExtend` FALSE, `motorOn` TRUE, `faultCode` NONE.

Result: Passed
(Earlier run on the code BEFORE the FB_Conveyor refactor: PASS. countPassed 0 -> 1, boxCount 1 -> 0, step IDLE, no fault.)


### A2 (T2) Red box is pushed, steps follow the reed switches
Purpose: red = reject; the sequence waits for the end-position switches, not for time.
1. Write `colourCode := 1`, then `colourCode := 0`. Look: `sorter.boxCount` = 1.
2. Write `photoEye := TRUE`, then `photoEye := FALSE`. Look: `sorter.step` = WAIT_POSITION, `motorOn` still TRUE.
3. After 0.8 s. Look: `sorter.step` = EXTEND, `pusherExtend` TRUE, `motorOn` FALSE (belt held).
4. Wait 5 s. Look: nothing changes (no timeout, it waits for the switch; known gap "no timeout in EXTEND").
5. Write `pusherRetracted := FALSE` and `pusherExtended := TRUE` together (one Ctrl+F7). Look: `sorter.step` = RETRACT, `pusherExtend` FALSE, `motorOn` still FALSE.
6. Write `pusherExtended := FALSE` and `pusherRetracted := TRUE` together (one Ctrl+F7). Look: `countPushed` +1, `sorter.step` = IDLE, `motorOn` TRUE.

Result: Passed

### A3 (T3) Unknown box is pushed (fail-safe)
Purpose: a box the colour sensor never saw must not reach the good bin.
1. Check `sorter.boxCount` = 0.
2. Write `photoEye := TRUE`, then `photoEye := FALSE`. Look: `sorter.boxColour` = 0, `sorter.step` = WAIT_POSITION, then EXTEND.
3. Write `pusherRetracted := FALSE` + `pusherExtended := TRUE`, then `pusherExtended := FALSE` + `pusherRetracted := TRUE`. Look: `countPushed` +1, `sorter.step` = IDLE.

Result: Passed

### A4 (T4) FIFO order with several boxes between the sensors
Purpose: each box is sorted by its OWN colour, oldest first.
1. Write `colourCode := 1`, then `colourCode := 0`, Write `colourCode := 2`, then `colourCode := 0`, Write `colourCode := 1`, then `colourCode := 0`. Look: `sorter.boxCount` = 3; the three `sorter.fifo` slots starting at `sorter.head` hold 1, 2, 1.
2. Write `photoEye := TRUE`, then `photoEye := FALSE`. Look: push sequence starts (WAIT_POSITION, EXTEND). write `pusherRetracted := FALSE` + `pusherExtended := TRUE`, then `pusherExtended := FALSE` + `pusherRetracted := TRUE`. Look: `countPushed` +1.
3. Write `photoEye := TRUE`, then `photoEye := FALSE`. Look: `countPassed` +1, no push, `sorter.step` stays IDLE.
4. Write `photoEye := TRUE`, then `photoEye := FALSE`. Look: push sequence; write `pusherRetracted := FALSE` + `pusherExtended := TRUE`, then `pusherExtended := FALSE` + `pusherRetracted := TRUE`. Look: `countPushed` +1, `sorter.boxCount` = 0.

Result: Passed

### A5 A normal Stop keeps the FIFO
Purpose: decision 27b, a normal Stop must not forget boxes that are still on the belt.
1. Write `colourCode := 2`, then `colourCode := 0`. Look: `sorter.boxCount` = 1.
2. Write `stopButton := TRUE`, then `stopButton := FALSE`. Look: `state` = STOPPED, `sorter.boxCount` still 1.
3. Write `startButton := TRUE`, then `startButton := FALSE`, wait 3 s (`state` = RUNNING). Write `photoEye := TRUE`, then `photoEye := FALSE`. Look: `countPassed` +1, `sorter.boxCount` = 0.

Result: Passed

### F1 FAULT SPACING
Purpose: decision 27d code 1, a new box at the eye while the previous one is still handled.
1. Write `colourCode := 1`, then `colourCode := 0`. Write `photoEye := TRUE`, then `photoEye := FALSE`. Look: `sorter.step` reaches EXTEND (no reed switch is written, so it stays there).
2. Write `photoEye := TRUE` (second box arrives; leave it TRUE).
3. Look:
   - `sorter.fault` TRUE, `faultCode` = SPACING;
   - `state` = FAULT;
   - `motorOn` FALSE, `pusherExtend` FALSE (valve off, spring retracts);
   - `yellowLamp` TRUE steady, `greenLamp` FALSE, `redLamp` FALSE.
4. Keep this state for F4.

Result: Passed

### F4 Reset refused while the photo-eye is blocked, accepted when free
Purpose: decision 27 addition, Reset needs the cause to be gone (like releasing the E-stop).
1. (From F1, `photoEye` still TRUE.) Write `resetButton := TRUE`, then `resetButton := FALSE`. Look: `state` stays FAULT, `faultCode` still SPACING.
2. Write `photoEye := FALSE` (operator cleared the belt).
3. Write `pusherExtended := FALSE` + `pusherRetracted := TRUE` (the spring retracted the cylinder; may already be so if no reed switch was written in F1).
4. Write `resetButton := TRUE`, then `resetButton := FALSE`. Look: `state` = STOPPED, `faultCode` = NONE, `sorter.fault` FALSE, `sorter.boxCount` = 0, all lamps FALSE.
5. Look: `motorOn` stays FALSE (Reset never starts the machine). Write `startButton := TRUE`, then `startButton := FALSE`, wait 3 s (`state` = RUNNING): the 3 s warning runs again.

Result: Passed

**Regression after fixes #3/#4 (2026-11-12):** same as F1 + F4 with `maxBlockedTime` 30 s. New since fix #4: after the accepted Reset `sorter.step` stays EXTEND, and after Start the push is repeated (`pusherExtend` TRUE); finish it with the reed switches (`pusherRetracted := FALSE` + `pusherExtended := TRUE`, then `pusherExtended := FALSE` + `pusherRetracted := TRUE`), otherwise the next test gives SPACING. Reset refused with the beam blocked, accepted when free: PASS.

### F2 FAULT BOX_TOO_LONG (watchdog)
Purpose: decision 27d code 2, the beam is blocked longer than any single box (touching boxes or jam).
F2a, green box, belt running:
1. Write `sorter.maxBlockedTime := T#1S`.
2. Conveyor RUNNING. Write `colourCode := 2`, then `colourCode := 0` (green, so `sorter.step` stays IDLE and SPACING cannot fire).
3. Write `photoEye := TRUE` and leave it. Look: after 1 s, `faultCode` = BOX_TOO_LONG, `state` = FAULT, `motorOn` FALSE, yellow steady.
4. Write `photoEye := FALSE`, press `resetButton`. Look: STOPPED.

F2b, the timer also counts while the belt is held (plan-review finding):
1. Write `startButton := TRUE`, then `startButton := FALSE`, wait 3 s (`state` = RUNNING). Write `colourCode := 1`, then `colourCode := 0`.
2. Write `photoEye := TRUE` and leave it. Look: WAIT_POSITION, then EXTEND (`motorOn` FALSE because of the hold).
3. Look: about 1 s after step 2, `faultCode` = BOX_TOO_LONG, `state` = FAULT.
4. Write `photoEye := FALSE`, press `resetButton`. Look: STOPPED.

F2c, no count while not RUNNING:
1. In STOPPED, write `photoEye := TRUE`, wait 3 s. Look: no fault (`enable` is FALSE).
2. Write `photoEye := FALSE`.

Result: F2a Passed F2b Passed F2c Passed

### F3 FAULT FIFO_OVERFLOW
Purpose: decision 27d code 3, a 9th box would lose its colour.
1. In STOPPED: Write `colourCode := 1`, then `colourCode := 0`, Write `colourCode := 2`, then `colourCode := 0`. Look: `sorter.boxCount` = 2 (the FIFO also fills while stopped).
2. Write `sorter.boxCount := 8` (shortcut: forces a full FIFO instead of 6 more edges).
3. Write `colourCode := 1`, then `colourCode := 0`. Look: `faultCode` = FIFO_OVERFLOW, `state` = FAULT, `sorter.boxCount` stays 8.
4. Write `resetButton := TRUE`, then `resetButton := FALSE` (`photoEye` FALSE). Look: STOPPED, `sorter.boxCount` = 0.

Result: Passed

### F5 First-out: the first fault is kept
Purpose: the HUD must show the ROOT cause, not a follow-up fault.
1. Produce BOX_TOO_LONG as in F2a (leave `photoEye` TRUE). Look: `faultCode` = BOX_TOO_LONG.
2. Write `sorter.boxCount := 8`, then Write `colourCode := 1`, then `colourCode := 0` (would be FIFO_OVERFLOW).
3. Look: `faultCode` still BOX_TOO_LONG.
4. Write `photoEye := FALSE`, press `resetButton`. Look: STOPPED, `faultCode` = NONE, `sorter.boxCount` = 0.

Result: Passed

### F6 E-stop during FAULT
Purpose: E-stop has the highest priority; exit from ESTOP follows IEC 60204-1.
1. Produce BOX_TOO_LONG as in F2a (leave `photoEye` TRUE).
2. Write `eStop := TRUE`. Look: `state` = ESTOP, `redLamp` TRUE, `yellowLamp` FALSE.
3. Write `eStop := FALSE`. Look: `redLamp` TRUE + `yellowLamp` TRUE steady (waiting for reset).
4. With `photoEye` STILL TRUE, press `resetButton`. Look and record: does `state` go to STOPPED, and is `sorter.fault` cleared?
   - Prediction from code review: YES. The ESTOP branch of `resetAccepted` does not check the photo-eye, and `clearFault` clears the fault latch. So the FAULT condition "Reset only with a free photo-eye" can be bypassed through an E-stop. If it happens: findings log.
5. Write `photoEye := FALSE`; if still in FAULT, write `resetButton := TRUE`, then `resetButton := FALSE`.
6. Write `sorter.maxBlockedTime := T#30S` (back to the manual-test value: T5-T7 hold `photoEye` TRUE for several seconds on purpose; with 1 s they would end in BOX_TOO_LONG). Write `photoEye := FALSE` BEFORE lowering `maxBlockedTime` again anywhere: a TON whose PT drops below its elapsed time sets Q at once. Check: `state` = STOPPED, `faultCode` = NONE.

Result: FAIL (old code, finding #3)

**Retest after the fix of finding #3 (each stop needs its own Reset), 2026-11-12:**
1. Write `startButton := TRUE`, then `startButton := FALSE`. Wait 3 s. Look: RUNNING.
2. Write `colourCode := 2`, then `colourCode := 0` (green box).
3. Write `photoEye := TRUE` and leave it. After 1 s look: FAULT, `faultCode` = BOX_TOO_LONG (`maxBlockedTime` = 1 s, the default after a download).
4. Write `eStop := TRUE`. Look: ESTOP, `redLamp` TRUE.
5. Write `eStop := FALSE`.
6. With `photoEye` STILL TRUE: write `resetButton := TRUE`, then `resetButton := FALSE`. Look: `state` = FAULT (not STOPPED), yellow steady, `faultCode` = BOX_TOO_LONG.
7. Press `resetButton` again. Look: still FAULT (beam blocked).
8. Write `photoEye := FALSE`, then press `resetButton`. Look: STOPPED, `faultCode` = NONE.

Result: PASS. Regression A0.5 + A0.6 (E-stop without a fault: Reset goes straight to STOPPED): PASS.

### T5 E-stop during a push
Purpose: the E-stop removes energy at once (valve off, belt off), but the box being pushed is not forgotten: after Reset + Start the push is repeated (finding #4). Since decision 64 (finding #10, 2026-11-28) the E-stop Reset KEEPS the FIFO: in step 6 `sorter.boxCount` stays 1 (the green box), not 0. Automated version: `tests/test_sorter.py` T5 (the green box must pass).

1. Write `startButton := TRUE`, then `startButton := FALSE`. Wait 3 s. Look: `state` = RUNNING.
2. Write `colourCode := 1`, then `colourCode := 0`.
3. Write `colourCode := 2`, then `colourCode := 0`.
4. Write `photoEye := TRUE`, then `photoEye := FALSE`. Wait 1 s. Look: `sorter.step` = EXTEND, `pusherExtend` TRUE, `sorter.boxCount` = 1.
5. Write `eStop := TRUE`. Look: `state` = ESTOP, `pusherExtend` FALSE, `motorOn` FALSE, `redLamp` TRUE, `sorter.step` = EXTEND.
6. Write `eStop := FALSE`, then `resetButton := TRUE`, then `resetButton := FALSE`. Look: `state` = STOPPED, `sorter.boxCount` = 0, `sorter.step` = EXTEND.
7. Write `startButton := TRUE`, then `startButton := FALSE`. Wait 3 s. Look: RUNNING, `pusherExtend` TRUE, `motorOn` FALSE.
8. Write `pusherRetracted := FALSE` + `pusherExtended := TRUE` (one Ctrl+F7).
9. Write `pusherExtended := FALSE` + `pusherRetracted := TRUE` (one Ctrl+F7). Look: `countPushed` +1, `sorter.step` = IDLE.

Result: PASS (2026-11-12, after fix #4)

> History (old code, do not run): before fix #4 the E-stop set `sorter.step` = IDLE and the push was lost. Result then: Passed (that behaviour was expected at the time).

### T6 Red box sitting in the beam during an E-stop
Purpose: the red box in the beam is still pushed after E-stop, Reset and Start (finding #4).

1. Write `sorter.positionDelay := T#5S` (time to act by hand). Check `sorter.maxBlockedTime` = T#30S (a Reset Warm sets it back to 1 s; with 1 s the beam held TRUE in step 7 gives BOX_TOO_LONG after 1 s, seen 2026-11-12).
2. If not RUNNING: write `startButton := TRUE`, then `startButton := FALSE`. Wait 3 s. Look: `state` = RUNNING.
3. Write `colourCode := 1`, then `colourCode := 0`.
4. Write `photoEye := TRUE` and LEAVE it TRUE (the box stands in the beam). Look: `sorter.step` = WAIT_POSITION.
5. Within 5 s: write `eStop := TRUE`. Look: `state` = ESTOP, `sorter.step` = WAIT_POSITION.
6. Write `eStop := FALSE`, then `resetButton := TRUE`, then `resetButton := FALSE`. Look: `state` = STOPPED.
7. Write `startButton := TRUE`, then `startButton := FALSE`. Wait 3 s warning + up to 5 s. Look: `sorter.step` = EXTEND, `pusherExtend` TRUE.
8. Write `pusherRetracted := FALSE` + `pusherExtended := TRUE` (one Ctrl+F7).
9. Write `pusherExtended := FALSE` + `pusherRetracted := TRUE` (one Ctrl+F7). Look: `countPushed` +1, `sorter.step` = IDLE.
10. Clean-up: write `photoEye := FALSE`, then `sorter.positionDelay := T#650MS`.

Result: PASS (2026-11-12, after fix #4). EXTEND seen after the restart. A BOX_TOO_LONG followed because `maxBlockedTime` was 1 s after a Reset Warm (setup error, PLC reacted correctly; check added to step 1).

> History (old code, do not run): before fix #4 the pusher never extended and the red box would have reached the good bin. Result then: FAIL (known gap).

### T7 Normal Stop while a red box is on its way to the pusher (predicted FAIL, new)
Purpose: same root as T6, found in code review: `FB_Sorter` section 6 sets `step := IDLE` whenever `enable` drops, so a normal Stop also drops the box being handled (its FIFO entry was already read).
1. Write `sorter.positionDelay := T#5S`.
2. Write `startButton := TRUE`, then `startButton := FALSE`, wait 3 s (`state` = RUNNING). Write `colourCode := 1`, then `colourCode := 0`. Write `photoEye := TRUE`, then `photoEye := FALSE` (the box passed the beam and travels to the plate). Look: WAIT_POSITION.
3. Within 5 s, press `stopButton`. Look: STOPPED, `sorter.step` = IDLE, `sorter.boxCount` = 0.
4. Write `startButton := TRUE`, then `startButton := FALSE`, wait 3 s (`state` = RUNNING). Wait 10 s. Look: `pusherExtend` never TRUE. In the real machine the red box passes the plate into the good bin.
5. Write `sorter.positionDelay := T#650MS` (restore the commissioned value, finding #8; a value written online stays until the next download).

Expected (prediction): FAIL. Result: FAIL as expected

**Retest after the fix (2026-11-12, finding #5: a normal Stop PAUSES the sorter, `travelTime` = virtual encoder that grows only while the belt runs):**
1-2. As above (`positionDelay` 5 s, red box, photo-eye edge, WAIT_POSITION).
3. Within 5 s, press `stopButton`. Look: STOPPED, `sorter.step` STAYS WAIT_POSITION, `sorter.travelTime` stops growing.
4. Start, wait for the 3 s warning. Look: after the REMAINING delay, `sorter.step` = EXTEND, `pusherExtend` TRUE.
5. Restore `sorter.positionDelay := T#650MS`.

Result: PASS (2026-11-12)

### T7b Normal Stop while the pusher extends (new with the fix of finding #5)
Purpose: a normal Stop does not remove energy (only the E-stop does): the valve stays ON, the sequence is paused, not aborted.
1. As T2 up to EXTEND (`pusherExtend` TRUE, `motorOn` FALSE).
2. Press `stopButton`. Look: STOPPED, `sorter.step` stays EXTEND, `pusherExtend` stays TRUE.
3. Write `pusherRetracted := FALSE` + `pusherExtended := TRUE` (one Ctrl+F7). Look: `sorter.step` does NOT change (paused).
4. Start, wait for the 3 s warning. Look: `sorter.step` = RETRACT, `pusherExtend` FALSE.
5. Write `pusherExtended := FALSE` + `pusherRetracted := TRUE`. Look: `countPushed` +1, `sorter.step` = IDLE.

Regression with the same download: T2 (normal push) and T5 (E-stop during a push still aborts: step IDLE, valve off) unchanged.

Result: PASS (2026-11-12), T2 + T5 regression PASS

### End of Part A
Online > Reset Warm (restores `maxBlockedTime` and `positionDelay`, clears all hand-written values). Then Debug > Start.

---

## Part B: live plant model (Unity + OPC UA)

### Part B setup
0. **Every simulation session starts with a CODESYS Online > Reset Warm, then Debug > Start (F5), BEFORE Unity Play (decision 65).** Reset Warm = a simulated power-up of the PLC: box tracking (FIFO) and an unfinished push are cleared, the production counters (RETAIN) are kept. Unity always starts with an empty belt, so the PLC must start without old tracking too, like a real machine powered up after the belt was emptied. Forgotten: the first Start gives one BOX_MISSING (safe); Reset clears it.
1. Part A done; PLC freshly Reset Warm + Start. **Check the parameters online before Play:** `sorter.positionDelay` = T#650MS, `sorter.maxBlockedTime` = T#1S. Values written by hand in Part A (5 s, 30 s) stay until a Reset Warm or download; forgetting this twice gave false results (F2 on 2026-11-11, B6 retest on 2026-11-12).
2. Unity: Play. Look: HUD "CONNECTED", state STOPPED. (Since M3, decision 53, 2026-11-25: the HUD is replaced by the HMI panel, and in B0-B6 "press S / X / R" means "click START / STOP / RESET on the HMI"; E stays key E. The results below were recorded with the old keys.)
3. BoxSpawner (Inspector): `spawning` ON, `interval` 3, `redChance` 0.5 unless a test says otherwise. Spawner values can be changed during Play.
4. Keep the Unity Console visible (KillPlane warnings = lost boxes).

### B0 Normal flow, 20 boxes
Purpose: no wrong sort and no false fault under normal conditions; baseline for the pusher off-centre finding.
1. Start (S key). Let 20 boxes pass.
2. Look: every green box in the end bin, every red box in the chute; `countPassed + countPushed` = boxes that reached the photo-eye; no FAULT.
3. Count the Console warnings `[BinSink] ... lost box` (pushed boxes falling past the chute). Record the number; this measures the open finding "pusher hits past the box centre".
4. Look: boxes in the bins disappear about 2 s after landing (BinSink).

Result: Result: wrong sorts 0 / lost boxes 9 pushed red boxes (KillPlane warnings, e.g. Box_Red_004, 006, 013) / false faults 0 at interval 5. At interval 3: SPACING in normal flow, caused by the spawner (findings #7). BinSink first failed (Awake checked only the first collider), fixed during the test (findings #6).


### B1 SPACING with dense red boxes
Purpose: F1 under real flow (the original gap 4b).
1. Running. Set `redChance` 1, `interval` 0.7 (spacing 0.35 m: the next box reaches the eye while the previous one is still waiting for the plate).
2. Look: FAULT, HUD shows SPACING, belt stops, yellow steady, green off.
3. If no fault after 10 boxes, set `interval` 0.65 and record it.
4. Set `spawning` OFF. Delete all boxes on the belt (Hierarchy: click the first `Box_...`, Shift+click the last, Delete). Required: the beam must be free for the Reset; deleting all gives B2 a clean belt. Press R. Look: STOPPED. Set `interval` 3, `redChance` 0.5, `spawning` ON.

Result: Passed

### B2 Jam: a box stuck in the beam (BOX_TOO_LONG)
Purpose: F2 as a real jam (also the base of the jam fault scenario).
1. Running, `redChance` 0 (green boxes, so SPACING cannot fire), `interval` 3.
2. When a box is in the beam (Scene view: beam gizmo red), press Pause in Unity, select the box, tick Rigidbody > **Is Kinematic**, unpause. (The belt can no longer carry it: it is stuck.)
3. Look: FAULT, HUD shows BOX_TOO_LONG, belt stops. Note: the PLC keeps running while Unity is paused, so the fault may already appear during the pause; record which.
4. Keep this state for B3.

Result: Passed I didnt stopped unity for it

### B3 Reset refused while the jam is still there
1. (From B2.) Press R. Look: still FAULT.
2. Delete the stuck box. Press R. Look: STOPPED. Press S: 3 s warning, then RUNNING.

Result: Passed and according to reset it pushed green boxes with unknown colourcode for safety aswell

### B4 Touching boxes of different colour (original gap 4c, observational)
Purpose: check that two touching boxes never cause a wrong sort; they must give a FAULT instead.
1. `redChance` 0.5, `interval` 0.62 (gap about 1 cm).
2. Watch 20 boxes. Record: faults (code), wrong sorts.
3. Pass = no wrong sort. A FAULT (SPACING or BOX_TOO_LONG) is the intended reaction; record which.

Result: wrong sorts 0 / faults SPACING

### B5 (T5 live) E-stop during a push
1. `interval` 3, `redChance` 1. When the pusher is extending, press E.
2. Look: belt stops, pusher returns (spring), red lamp, HUD ESTOP.
3. Press E (release), R, S. Look: runs again; the box in front of the plate is handled as in T6 (record what happens).

Result: The red box got in to the good box bin as expected

**Retest after the fix of finding #4. NEW expected:** after E (release), R, S and the 3 s warning, the pusher extends again and the red box goes into the CHUTE.

Result (retest): PASS (2026-11-12). The plate retracted on E-stop; after E, R, S and the 3 s warning it extended again and pushed the red box into the chute.

### B6 (T6/T7 live) Stop while a red box travels to the plate
1. `redChance` 1. Right after a red box passes the eye, press X (Stop). Then S.
2. Record: is the box pushed, or does it reach the end bin?

Expected (prediction, as T7): reaches the end bin. Result: reaches the end bin just like B5 as expected

**Retest after the fix of finding #5 (2026-11-12):** (a) X right after a red box passes the eye, wait, S: after the 3 s warning the box travels the remaining way and is pushed into the chute. (b) X while the pusher extends, S: the box goes into the chute, the pusher retracts after Start. Result: PASS. (A first attempt failed because `positionDelay` was still 5 s from T7: the red box passed the plate, then SPACING; a test-setup error, not a code error. Part B setup now checks the parameters.)

### B7 HMI panel (M3, decisions 50-55, new 2026-11-25)
Purpose: the HMI shows the PLC data correctly on both views (overlay + 3D screen), the HMI buttons are momentary and reach the PLC, E-stop works only by key E, and nothing in the HMI decides machine logic.
Setup: Part B setup done (PLC running, parameters checked). CODESYS online with a Watch list showing `startButton`, `stopButton`, `resetButton`, `eStop`, `state`, `faultCode`. Unity: Play.
1. Look: overlay "HMI view" on the right shows `PLC LINK OK`, Machine `STOPPED`, Events list `PLC link up` and `STOPPED` (with the PC time). The 3D screen on the control box shows the same values.
2. Click and HOLD the HMI button START for about 2 s. Look while holding: the button looks pressed, CODESYS `startButton` = TRUE. Release. Look: `startButton` = FALSE, Machine `STARTING` (about 3 s), then `RUNNING`; Events list adds `STARTING` and `RUNNING`.
3. Press the mouse on START, move the mouse OFF the button, then release. Look: `startButton` goes back to FALSE (the release is caught outside the button).
4. Press key E. Look: the 3D mushroom moves into the box; CODESYS `eStop` = TRUE; Machine `ESTOP` (red); red alarm box "EMERGENCY STOP"; stack light red; Events `ESTOP`.
5. Click RESET while the E-stop is still pushed in. Look: Machine stays `ESTOP` (the PLC refuses; the HMI did not grey the button, decision 52).
6. Press key E again (release). Look: mushroom back out, `eStop` = FALSE, Machine still `ESTOP`. Click RESET. Look: Machine `STOPPED`, alarm box gone, belt does not move. Click START. Look: 3 s warning, then `RUNNING`.
7. Press key D (dense infeed). Look: top-left label "Fault injection: dense infeed"; soon Machine `FAULT`, amber alarm box "FAULT: SPACING" with the hint text; Events `FAULT SPACING`; CODESYS `faultCode` = 1 (SPACING).
8. Press key C (clear belt). Click RESET. Look: Machine `STOPPED`. Click START. Look: `RUNNING`, normal sorting.
9. Press keys S, X and R. Look: nothing happens (`startButton`, `stopButton`, `resetButton` stay FALSE): these keys were removed (decision 53).
10. Click STOP. Look: Machine `STOPPED`. Stop Play. Look: CODESYS `startButton`, `stopButton`, `resetButton` all FALSE.

Since 2026-11-26 the Events list also shows each HMI button press as its own line ("START pressed", "STOP pressed", "RESET pressed"; presses only, E-stop not, it appears as the PLC state ESTOP). A RESET refused by the PLC (step 5) shows "RESET pressed" with no state line after it.

Expected: all steps as written. Result (first run 2026-11-26): steps OK except step 7: dense infeed gave FAULT BOX_TOO_LONG instead of SPACING (see PROJECT_STATE open findings; likely the chatter filter merging touching boxes), and the 3D screen stayed grey (being diagnosed). Re-run after the fixes (2026-11-26: material assigned to the 3D screen, RESET press logging, E-stop refusal): **PASS except step 7** (explained finding: dense infeed gives BOX_TOO_LONG, open finding, decided in M6).

### B8 Pusher jam live (M4, decisions 62-63, new 2026-11-26)
Purpose: the J fault-injection key jams the pusher rod in the plant model; the PLC must detect the missing reed switch by itself (EXTEND_TIMEOUT, decision 46), refuse Reset until the rod is home, and repeat the push after Start. The rod shudders while the valve still pushes, and stops shuddering when the PLC closes the valve.
Setup: Part B setup done (PLC running, parameters checked). In the scene, FaultInjector > Pusher = Pusher_Rod. CODESYS online with a Watch list showing `faultCode`, `pusherExtend`, `pusherExtended`, `pusherRetracted`, `countPushed`. Unity: Play, HMI shows `PLC LINK OK`.
1. Click START. Look: 3 s warning, then `RUNNING`, belt moves.
2. Press key J. Look: top-left label "Fault injection: pusher jam armed (next push sticks)".
3. Wait for the next red box. Look: the rod stops at about 30 % of its stroke and shudders; label "PUSHER JAMMED".
4. Look within about 2 s: the shudder stops, belt stopped, yellow lamp, HMI `FAULT` with EXTEND_TIMEOUT. CODESYS: `faultCode` = 4, `pusherExtend` = FALSE, `pusherExtended` = FALSE, `pusherRetracted` = FALSE.
5. Click RESET. Look: Machine stays `FAULT`; Events show "RESET pressed" with no state line after it (rod not home, decision 46c).
6. Press key J. Look: the rod returns home, label gone; CODESYS `pusherRetracted` = TRUE.
7. Click RESET. Look: Machine leaves `FAULT`, `faultCode` = 0.
8. Click START. Look: after the warning the rod pushes the same box again; `countPushed` + 1.
9. Press J, then J again before any push. Look: label gone; the next push is normal.
Expected: all steps as written. Result: **PASS** (2026-11-26, all steps, run by Süleyman).

### B9 Jam keeps the tracking live (finding #10, decision 64, new 2026-11-28)
Purpose: after a pusher jam (cylinder fault) the boxes behind keep their colours: a green box that passed the colour sensor before the jam must go to the END bin after Reset + Start, not into the chute. Same scenario as finding #10 in the first replay recording.
Setup: Part B setup done (PLC running with the decision 64 code, parameters checked). Inspector: BoxSpawner `redChance` 0.5 (mixed colours). Unity: Play, HMI shows `PLC LINK OK`.
1. Click START. Look: 3 s warning, then `RUNNING`.
2. Watch the belt: when a RED box is about to reach the photo-eye and a GREEN box is already past the colour sensor behind it, press key J.
3. Look: the red box's push sticks at about 30 %, then FAULT EXTEND_TIMEOUT.
4. Press key J (rod goes home). Click RESET. Look: Machine `STOPPED`.
5. Click START. Look: after the warning the red box is pushed again into the chute.
6. Look at the GREEN box behind it: it passes the pusher and reaches the END bin (`countPassed` + 1).
Expected: step 6 as written. Old PLC (before decision 64): the green box was pushed into the chute. Result: **PASS** (2026-11-28, run by Süleyman after Reset Warm (decision 65): the red push repeated, the green box behind it reached the END bin). Same run: recorder save log shows the real length "(116.0 s)" (save-log fix verified).

---

## Part C: manual checks the automated suite cannot do

The Python suite (`tests/`, decision 40) is black-box over OPC UA: it cannot press CODESYS Reset Warm / Reset Cold. These checks stay manual.

### C1 Counters survive Reset Warm, box tracking does not (decision 47)
Why: production counters are `VAR RETAIN` in PLC_PRG; the FIFO in FB_Sorter is plain VAR on purpose (boxes may be moved while the machine is off).
Setup: Unity NOT in Play mode. CODESYS logged in, application running. Both counters must be above 0: run the quick Python suite first (`uv run pytest -v -m "not slow"` in `tests`), or write values to them with Write Values.
1. In the PLC_PRG online view, write down `countPassed` and `countPushed`.
2. Expand `sorter`, write `sorter.boxCount := 1` (Write Values, Ctrl+F7) and check it shows 1. This stands for one box being tracked.
3. Online > **Reset Warm**, confirm the dialog. Then Debug > Start (F5).
4. Check: `countPassed` and `countPushed` = the values from step 1 (kept). `sorter.boxCount` = 0 (tracking cleared).
5. Online > **Reset Cold**, confirm the dialog. Then Debug > Start (F5).
6. Check: `countPassed` = 0 and `countPushed` = 0 (RETAIN is reset by Reset Cold, as designed).
Nothing to restore (no parameter was written by hand).
Not covered: a hard power cut of the PC (the soft-PLC on Windows has no battery-backed memory; not tested).
Result: **PASS** (2026-11-23: counters 6 / 14 kept after Reset Warm, `sorter.boxCount` 1 -> 0; both counters 0 after Reset Cold). Quick Python suite 25/25 on the same build.

---

## Results summary

| Test | Expected | Result | Notes |
|---|---|---|---|
| A0.1 start warning, run | PASS | PASS | |
| A0.2 stop while running | PASS | PASS | |
| A0.3 stop dominates start | PASS | PASS | |
| A0.4 stop during warning | PASS | PASS | |
| A0.5 E-stop, reset refused while pushed in | PASS | PASS | |
| A0.6 release + reset, no auto start | PASS | PASS | |
| A0.7 E-stop during warning | PASS | PASS | |
| A1 T1 green passes | PASS | PASS | |
| A2 T2 red pushed, reed steps | PASS | PASS | |
| A3 T3 unknown pushed | PASS | PASS | |
| A4 T4 FIFO order | PASS | PASS | |
| A5 Stop keeps FIFO | PASS | PASS | |
| F1 SPACING | PASS | PASS | |
| F4 Reset refused / accepted | PASS | PASS | |
| F2 BOX_TOO_LONG a/b/c | PASS | PASS | countPassed counted before the fault, finding #1 |
| F3 FIFO_OVERFLOW | PASS | PASS | |
| F5 first-out | PASS | PASS | |
| F6 E-stop during FAULT | see prediction | FAIL | Prediction confirmed, finding #3 |
| T5 E-stop during push | PASS | PASS | Aborted push not counted, finding #1 |
| T6 box in beam after E-stop | FAIL (known gap) | FAIL | As expected, finding #4 |
| F6 retest after fix #3 | PASS | PASS | E-stop Reset returns to FAULT; FAULT Reset only with a free beam. Regression A0.5, A0.6, F1 + F4 PASS (2026-11-12) |
| T5 + T6 retest after fix #4 | PASS | PASS | Push repeated after E-stop, Reset, Start; red box in the beam pushed (2026-11-12) |
| T7 Stop during WAIT_POSITION | FAIL (prediction) | FAIL | Prediction confirmed, finding #5 |
| T7 retest after fix #5 | PASS | PASS | Step stays WAIT_POSITION while stopped; EXTEND after the remaining delay (2026-11-12) |
| T7b Stop while extending (new) | PASS | PASS | Valve stays ON, sequence paused; T2 + T5 regression PASS |
| B0 normal flow 20 boxes | PASS | PASS (sorting) | 0 wrong sorts, 0 false faults at interval 5; 9 pushed red boxes lost (#8); SPACING at interval 3 caused by the spawner (#7); BinSink bug fixed (#6) |
| B1 SPACING live | PASS | PASS | |
| B2 jam live | PASS | PASS | Box made kinematic without pausing Unity |
| B3 Reset refused live | PASS | PASS | After Reset, boxes between the sensors were pushed as unknown (fail-safe, decision 27b) |
| B4 touching boxes | no wrong sort | PASS | 0 wrong sorts; reaction SPACING |
| B5 E-stop during push live | PASS | PASS (E-stop) / FAIL (sorting) | The red box in front of the plate reached the GOOD bin after restart (#4 confirmed live) |
| B6 Stop during travel live | FAIL (prediction) | FAIL | Red box reached the good bin (#5 confirmed live) |
| B5 retest after fix #4 | PASS | PASS | E-stop during the push, then E, R, S: red box pushed into the chute (2026-11-12) |
| B6 retest after fix #5 | PASS | PASS | Stop during travel and during extend: box pushed into the chute after Start (2026-11-12) |
| B7 HMI panel (M3) | PASS | PASS except step 7 | Overlay + 3D screen, momentary buttons, E-stop key only, removed S/X/R keys; step 7 dense infeed gives BOX_TOO_LONG instead of SPACING (open finding) (2026-11-26) |
| B8 pusher jam live (M4) | PASS | PASS | J key: rod sticks at 30 % and shudders, EXTEND_TIMEOUT, Reset refused until the rod is home, push repeated after Start (2026-11-26) |
| CH1/CH2 sensor chatter (automated) | FAIL on old PLC, then PASS | FAIL -> PASS | Finding #2; old PLC: green box pushed (CH1), phantom push (CH2); after the input filter 2/2 (2026-11-23) |
| W1/W2 arrival window (automated) | FAIL on old PLC, then PASS | FAIL -> PASS | Finding #9; old PLC: W1 no fault (stayed RUNNING), W2 early box took the green entry and passed; after the fix 2/2 (2026-11-24) |
| J3 jam keeps tracking + T5 new expectation (automated) | FAIL on old PLC, then PASS | FAIL -> PASS | Finding #10; old PLC: both green boxes pushed (countPassed did not rise); after the fix quick 30/30 + 100 boxes 1/1 (2026-11-28) |
| Regression after #9 (automated) | PASS | PASS | Quick suite 29/29 (282 s), 100-box run 1/1 (253 s), with the new belt clock in the tests (2026-11-24) |

## Findings log
One row per FAIL or surprise. These feed the README section "Bugs found in virtual commissioning".

| # | Test | What happened | Expected | Cause (if known) | Status |
|---|---|---|---|---|---|
| 1 | F1, F2a, F2b, T5 | After a fault, the green box at the eye was already counted in `countPassed` (3 -> 4 in F2a), while aborted red pushes were NOT counted in `countPushed` (F1, F2b, T5). Boxes removed by the operator are not counted anywhere. | Counters with one clear meaning | `countPassed` counts the DECISION at the photo-eye; `countPushed` counts the COMPLETED push (reed switch). Two different meanings. Not a logic bug; design ambiguity. Real lines count at a confirmation sensor in the bin. | Observation, open (found by Süleyman) |
| 2 | F5 discussion (code review, not run) | Sensor chatter: a flickering `colourCode` (1-0-1 under one box) or `photoEye` (two edges for one box in IDLE) creates a phantom FIFO entry or consumes one too many. The FIFO shifts by one and a later red box can be sorted as green into the good bin, with NO fault. | Implausible sensor signals are detected and lead to FAULT (decision 26) | Every rising edge counts as a new box; no input debounce, no plausibility check (min time between edges ~0.6 s, max boxes between the sensors). | FIXED 2026-11-23 (decision 48): off-delay input filter (TOF, 100 ms) on both sensors in FB_Sorter; a rising edge is accepted at once, "box gone" only after 100 ms low. Proof: `tests/test_chatter.py` CH1/CH2 FAILED on the old PLC, PASS after the fix. The related case of a box removed or added between the sensors: see #9. |
| 3 | F6 | FAULT (photo-eye blocked) -> E-stop -> release -> Reset with `photoEye` still TRUE: state STOPPED, `sorter.fault` cleared. The FAULT exit condition "photo-eye free" was bypassed through the E-stop path. | Reset from FAULT only with a free photo-eye, also when an E-stop came in between (decision 27 addition) | The ESTOP branch of `resetAccepted` checks only `NOT eStop`; `clearFault := resetAccepted` then clears the fault latch. | CONFIRMED 2026-11-12 (predicted by code review). Options: A one Reset needs both conditions; B (recommended) E-stop reset clears only the E-stop, the machine falls back to FAULT and needs its own Reset. Decide in the findings review. FIXED 2026-11-12 (his decision, option B): each stop needs its own Reset. FB_Conveyor: new output `faultReset` (= resetAccepted in FAULT); the ESTOP Reset goes to FAULT when a sorter fault is pending, else STOPPED. FB_Sorter: `clearFifo` (any accepted Reset) and `clearFault` (FAULT Reset only) are separate. Retest F6 PASS; regression A0.5, A0.6, F1 + F4 PASS. Rejected: A, one Reset checking both conditions (hides the two separate causes from the operator). |
| 4 | T6 | Red box sitting in the beam during an E-stop: after release, Reset and Start the pusher never extends; the box would reach the good bin. | Every red box is pushed | No new photo-eye edge after restart; FB_Sorter section 6 aborts the sequence (`step := IDLE`) when `enable` drops, and the Reset clears the FIFO. | CONFIRMED 2026-11-12 (known gap). Also live in B5: a red box reached the good bin. Same root as #5. Fix options for the findings review, incl. his idea: accept the E-stop Reset only with a free photo-eye. FIXED 2026-11-12 (his decision, option A): on `abort` (ESTOP/FAULT) FB_Sorter only switches the valve off; `step`, `travelTime` and `holdBelt` are kept, so after Reset + Start the push is repeated or the travel continues. Principle: the box in progress is red or unknown, so pushing it later is always the safe direction (a wrong reject is cheap, a wrong pass is not). Reset still clears the FIFO. Retest T5, T6, B5: PASS. Rejected: B, E-stop Reset only with a free photo-eye (does not save a box that already passed the beam). Side effect: a sequence left unfinished survives a Reset; only a Reset Warm clears it (manual tests must finish the reed switch steps; a cylinder timeout comes with the fault scenarios). |
| 5 | T7 | Normal Stop while a red box travels from the eye to the plate (WAIT_POSITION): after Start the pusher never extends; the box would reach the good bin. | A normal Stop keeps every box's handling (decision 27b keeps the FIFO, but the box in progress is lost) | FB_Sorter section 6 sets `step := IDLE` whenever `enable` drops; the box's FIFO entry was already read. | CONFIRMED 2026-11-12 (predicted by code review). Also live in B6. Same root as #4. FIXED 2026-11-12 (his decision, option A): FB_Sorter distinguishes `abort` (ESTOP/FAULT, from FB_Conveyor `abortSequence`: abort + valve off) from a normal Stop (`enable` FALSE only: pause, valve keeps its state); `positionTimer` (TON, real time) replaced by `travelTime`, a virtual encoder that grows only while the belt runs. Retest T7, T7b, T2, T5, B6: PASS. Rejected: B save the remaining time and restart the TON (patchy), C delay the Stop until the push is done (belt keeps running after Stop). |
| 6 | B0 setup | Console: "[BinSink] Chute_Bin / Bin_End / KillPlane needs a Collider with Is Trigger = ON" although each has a trigger; BinSink disabled itself, boxes were never removed. | BinSink accepts an object with a solid collider plus a trigger volume | `Awake` used `GetComponent<Collider>()`, which returns only the FIRST collider (the solid MeshCollider of the bin). | FIXED 2026-11-12 during the test: check all colliders (`GetComponents`). Unity code, not PLC. |
| 7 | B0 | SPACING fault in normal flow at spawner interval 3 s. | No fault at nominal flow | Plant model: the spawner keeps its timer running while the belt is held (~2 s per push), so box spacing shrinks after every red box until the operating condition is violated. The PLC reacted correctly (decision 26). | FIXED 2026-11-12 (his decision, option A): BoxSpawner counts its interval only while `MotorOn` is TRUE (infeed modelled as coupled to the main belt motor). Retest by him: interval 3, redChance 0.5, ~20 boxes: no FAULT, constant spacing, no lost box; after Stop no new box spawned. Rejected: B gap check in the spawner (control logic in Unity), D accept interval 5. Later option: C, PLC drives the infeed with its own output (as on real lines). |
| 8 | B0 | 9 pushed red boxes fell past the chute into the KillPlane instead of the chute bin (about half of the red boxes). | Every pushed box lands in the chute bin | MEASURED 2026-11-12 with `SortDiagnostics.cs` (10 red boxes, interval 5): geometry is right (beam -> plate centre 25 cm + half box 15 cm = 40 cm = 800 ms). The `pusherExtend` command reached Unity 900-1000 ms after the beam cut: 100-200 ms simulation I/O latency (OPC UA write + PLC cycle + subscription ~100 ms + physics step). Box offset at the command +5.7 to +10.0 cm, matching latency x 0.5 m/s; slide after belt stop +0.3 cm. Boxes with final offset >= 10 cm were lost (4 of 10), <= 9.3 cm landed. | FIXED 2026-11-12 (his decision, option A): `positionDelay` 800 -> 650 ms (compensates the measured dead time). Verified: 650 via Write Values, 30 red boxes, 0 lost; then FB_Sorter default changed, downloaded; logged sample: command 820-880 ms, offset +1.0 to +4.0 cm (>= 6 cm margin). Diagnostics component disabled in the scene. Rejected for now: B lower the OPC UA publishing interval (only if A is not enough). README entry written. |
| 9 | Code review 2026-11-09, proven by W1/W2 2026-11-24 | A box taken off the belt between the colour sensor and the photo-eye leaves its FIFO entry behind; the next box reads it, every later box is shifted, a red box can pass to the good bin with NO fault (W1). A box put on the belt between the sensors takes the next box's entry the same way (W2). | Every box is sorted by its own colour, or the machine stops | The PLC gave the oldest FIFO entry to whatever box reached the eye next; it never checked WHEN the box should arrive. | FIXED 2026-11-24 (decision 49, his decisions 49a-d): arrival window. Belt odometer `beltTime` (grows only while the belt moves), each FIFO entry stamped at the colour edge; nominal arrival 2300 ms (1.15 m at 0.5 m/s, measured in the model) +/- 200 ms. Late (entry older than 2.5 s, no box) -> FAULT `BOX_MISSING` (6); early (entry younger than 2.1 s) -> the box is unknown and pushed, the entry stays for its real box. Proof: `tests/test_window.py` W1/W2 FAILED on the old PLC, PASS after the fix; regression 29/29 + 100 boxes. Common industry practice (tracking window), no IEC clause. Tolerance must stay < the shortest time between two boxes (~0.4 s); re-tune `arrivalTime` on site. |
| 10 | First replay recording 2026-11-26 (`run_20261126_222318.json`, found by Süleyman), proven by J3 2026-11-28 | Red box pushed, the rod jams (key J) -> EXTEND_TIMEOUT -> rod home -> Reset -> Start: the red push repeats (correct), but the GREEN box behind it, whose colour was stored before the jam, is pushed into the chute. | A cylinder fault must not change how the boxes behind are sorted: the belt was held, no box moved | Every accepted Reset (ESTOP or FAULT) cleared the FIFO (decision 27b, written before the arrival window existed): the green box became unknown -> fail-safe push. Safe direction, but valid tracking was thrown away and good product scrapped after every jam and every E-stop. | FIXED 2026-11-28 (decision 64, his choice "do what the industry does"): tracking is retained through E-stop and cylinder faults (EXTEND/RETRACT_TIMEOUT); only the Reset of a fault that broke the tracking clears the FIFO (SPACING, BOX_TOO_LONG, FIFO_OVERFLOW, BOX_MISSING; any future fault code clears too, fail-safe default). The arrival window checks every box after a retained Reset. Reference: a real airport BHS specification (2025): "In case of ... an E-Stop condition or a power outage ... the PLC shall retain all baggage tracking information". FB_Sorter input `clearFifo` removed; the decision is taken from `faultCode` at `clearFault`. Proof: J3 (new) and T5 (new expectation) FAILED on the old PLC, PASS after the fix; quick 30/30, 100 boxes 1/1. Live check: B9. |
| | | | | | |
