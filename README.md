# ConveyorTwin: virtual commissioning of a colour sorting conveyor

A real PLC program (CODESYS, IEC 61131-3 Structured Text) drives a Unity 3D plant model over OPC UA.
PLC bugs are found in simulation before any hardware exists.

> Work in progress. Architecture diagram, setup and video follow.

## Bugs found in virtual commissioning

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
