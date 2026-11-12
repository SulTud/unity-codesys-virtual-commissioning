# ConveyorTwin: virtual commissioning of a colour sorting conveyor

A real PLC program (CODESYS, IEC 61131-3 Structured Text) drives a Unity 3D plant model over OPC UA.
PLC bugs are found in simulation before any hardware exists.

> Work in progress. Architecture diagram, setup and video follow.

## Bugs found in virtual commissioning

### An E-stop sent the box being pushed into the good bin (2026-11-12)
- **Found by:** test T6 (PLC only) and live in the plant model (B5).
- **Symptom:** E-stop while a red box was in front of the pusher; after release, Reset and Start the pusher never extended and the box reached the good bin.
- **Cause:** on an E-stop or fault the sorter reset its sequence and forgot the box it was handling.
- **Fix:** the E-stop still removes energy at once (valve off, the spring retracts the cylinder), but the sequence is kept; after Reset and Start the push is repeated.
- **Design rule behind it:** the box in progress is always red or unknown, so pushing it later is always the safe direction. A wrong reject costs little; a wrong pass reaches the customer.

### A fault could be cleared through the E-stop path (2026-11-12)
- **Found by:** code review while writing the test plan, confirmed by test F6.
- **Symptom:** a FAULT may only be reset when the photo-eye is free. FAULT, then E-stop, release, Reset: the machine went to STOPPED and the fault was cleared although the beam was still blocked.
- **Cause:** one Reset signal cleared both the E-stop and the fault latch, and the E-stop path did not check the photo-eye.
- **Fix:** each stop needs its own Reset. The E-stop Reset clears only the E-stop; a pending fault brings the machine back to FAULT, which needs its own Reset with a free beam.

### A normal Stop sent a red box into the good bin: time-based tracking (2026-11-12)
- **Found by:** code review while writing the test plan, then confirmed by test T7 (PLC only) and live in the plant model (B6).
- **Symptom:** Stop pressed while a red box travelled from the photo-eye to the pusher; after Start the pusher never extended and the box reached the good bin.
- **Cause (two parts):** the sorter aborted its sequence whenever the conveyor was not RUNNING, so it could not tell a normal Stop from an E-stop or a fault. And box tracking used a timer that counts real time, so even a kept sequence would have pushed at the wrong moment after a pause.
- **Fix:** a normal Stop now pauses the sorting sequence (the valve keeps its state; only the E-stop removes energy), while E-stop and FAULT still abort it. The timer was replaced by a virtual encoder: belt running time that only grows while the belt moves.
- **Lesson:** this is exactly why real sortation lines track boxes with an encoder instead of a timer: an encoder stops counting when the belt stops.

### SPACING faults in normal flow: a bug in the plant model, not in the PLC (2026-11-12)
- **Symptom:** at a nominal feed rate (one box every 3 s) the machine went to FAULT (code SPACING) after a few red boxes.
- **Cause:** the simulated infeed counted real time, also while the PLC held the belt during a push (~2 s per red box). Every push shortened the gap to the next box until two boxes were between the photo-eye and the pusher. The PLC reacted exactly as designed: it detected the violated operating condition and stopped safely instead of sorting wrong.
- **Fix:** the infeed is modelled as coupled to the main belt motor; it only advances while `motorOn` is TRUE, so the spacing stays constant. On a real line the PLC would drive the infeed with its own output.
- **Lesson:** the simulation model needs testing too. A fault in a virtual commissioning run must first be isolated (PLC, communication or plant model) before the PLC code is changed.

### Pusher hit red boxes past their centre: I/O latency, not geometry (2026-11-12)
- **Symptom:** about half of the pushed red boxes hit the edge of the chute and fell out of the machine.
- **Measured, not guessed:** a temporary measuring script in Unity (`SortDiagnostics`, it only reads signals and never writes one) logged, for each push, the time from the photo-eye beam cut to the PLC's `pusherExtend` command and the box position relative to the pusher plate centre.
- **Result (10 red boxes):**
  - Geometry was right. The beam is 25 cm before the plate centre; the beam is cut by the box's front edge, so the box centre travels 25 + 15 (half the 0.3 m box) = 40 cm = 800 ms at 0.5 m/s, exactly the PLC's `positionDelay`.
  - The command reached the plant 900-1000 ms after the beam cut instead of 800 ms. The extra 100-200 ms is the round trip through the simulation's I/O: OPC UA write, PLC cycle (20 ms), OPC UA subscription (publishing interval ~100 ms) and Unity's physics step (20 ms).
  - The box offset matched the latency exactly (offset = extra delay x belt speed: +5.7 to +10.0 cm). Sliding after the belt stop was negligible (+0.3 cm).
  - Every box with a final offset of 10 cm or more was lost; every box at 9.3 cm or less landed in the chute.
- **Fix:** commissioning, not a model change: `positionDelay` reduced from 800 ms to 650 ms to compensate the measured average dead time (~155 ms).
- **Verified:** 30 red boxes with 650 ms, none lost. Logged sample after the fix: command 820-880 ms after the beam cut, box +1.0 to +4.0 cm from the plate centre (was +5.7 to +10.0 cm), at least 6 cm margin to the loss limit. The residual offset is still positive (real average latency closer to ~190 ms); left as is, because the margin is sufficient and tuning on a handful of samples would be over-fitting.
- **Limit of the simulation:** this value is specific to the virtual setup. Real I/O latency is a few milliseconds, so the parameter must be re-tuned during on-site commissioning (SAT). The delay is also measured from the box's front edge, so it depends on the box length (0.3 m here).
