"""Sorting, automated: TEST_PLAN.md A1-A5 and T5-T7b (decisions 24, 27b, 33, 34).

Black-box versions of the manual tests (decision 40): instead of the internal `sorter.step`
and `sorter.boxCount`, the tests watch the outputs (`pusherExtend`, `motorOn`, counters):
  - WAIT_POSITION = belt still running, pusherExtend FALSE;
  - EXTEND        = pusherExtend TRUE, belt held (motorOn FALSE);
  - a FIFO entry  = what happens to the next box (a lost entry makes it "unknown" -> pushed).
The PLC runs with its default parameters (positionDelay 650 ms, maxBlockedTime 1 s).
Every tracked box travels 2.3 s of belt running from the colour sensor to the eye (plant.BeltClock,
decision 49d), because the PLC checks the arrival time (decision 49).

Run from the tests folder:  uv run pytest -v

File map (each block below starts with a "--- N." comment):
  0. Imports and tolerances
  1. A1 green box passes
  2. A2 red box pushed; the PLC waits for the reed switches, not for time
  3. A3 unknown box pushed (fail-safe)
  4. A4 FIFO order with three boxes between the sensors
  5. A5 normal Stop keeps the FIFO
  6. T5 E-stop during a push: valve off, push repeated after Reset + Start, box behind keeps its colour
  7. T6 red box in the beam during an E-stop: still pushed after the restart
  8. T7 normal Stop while a red box travels: virtual encoder waits only the remaining travel
  9. T7b normal Stop while the pusher extends: valve stays on, sequence paused
"""

# --- 0. Imports and tolerances ---
import time

from plant import (
    BEAM_TIME,
    CLOSE_PITCH,
    STROKE_TIME,
    Cylinder,
    beam_pass,
    box_reaches_eye,
    colour_pass,
    pass_box_expect_passed,
    pass_box_expect_pushed,
    start_machine,
    stop_machine,
)
from plc import ESTOP, GREEN, NO_FAULT, POSITION_DELAY, RED, RESPONSE_TIMEOUT, STOPPED, Plc

TIMING_TOLERANCE = 0.15  # s, polling (50 ms) + OPC UA read/write time on both ends of a measurement
PUSH_DONE_TIMEOUT = 2 * STROKE_TIME + RESPONSE_TIMEOUT  # s, extend + retract once the valve is on


# --- 1. A1 Green box passes (decision 24) ---
def test_a1_green_box_passes(plc: Plc) -> None:
    """A green box goes on to the end bin: countPassed +1, no push, belt keeps running, no fault."""
    start_machine(plc)
    colour_pass(plc, GREEN)
    pass_box_expect_passed(plc)
    plc.stays({"pusherExtend": False, "motorOn": True, "faultCode": NO_FAULT}, POSITION_DELAY)


# --- 2. A2 Red box is pushed; the steps follow the reed switches, not time ---
def test_a2_red_box_pushed_steps_follow_reed_switches(plc: Plc, cylinder: Cylinder) -> None:
    """Red box: belt runs on for positionDelay, then EXTEND (belt held); the PLC waits for the switches.

    The cylinder is held for JAM_HOLD to show the PLC waits for the extended switch instead of a time.
    Time budget (decision 46): JAM_HOLD + 1 s stroke + I/O latency must stay below maxStrokeTime (2 s),
    otherwise this test would see EXTEND_TIMEOUT (that case is J1 in test_faults.py).
    """
    start_machine(plc)
    pushed_before = plc.read("countPushed")
    colour_pass(plc, RED)
    cylinder.jammed = True  # the rod will not move when the valve opens

    box_reaches_eye(plc)  # the box travels 2.3 s of belt to the eye (arrival window, decision 49)
    t_edge = time.monotonic()
    plc.write("photoEye", True)  # box front reaches the eye
    plc.check({"motorOn": True, "pusherExtend": False})  # WAIT_POSITION: the belt carries the box to the plate
    time.sleep(BEAM_TIME)  # a real box blocks the beam 0.6 s (+ 0.1 s input filter = 0.7 s, below maxBlockedTime 1 s)
    plc.write("photoEye", False)  # box has left the beam, on its way to the plate
    t_extend = plc.wait_for("pusherExtend", True, timeout=POSITION_DELAY + RESPONSE_TIMEOUT)
    delay = t_extend - t_edge
    assert POSITION_DELAY - 0.1 <= delay <= POSITION_DELAY + 0.3, f"push started {delay:.2f} s after the edge"
    plc.wait_for("motorOn", False)  # belt held (holdBelt reaches the conveyor one cycle later, decision 30)

    # Held: the extended switch does not come, so the PLC must keep waiting with the belt held (no step on time)
    JAM_HOLD = 0.3  # s; EXTEND then takes ~0.3 + 1.0 + ~0.2 = 1.5 s < maxStrokeTime 2 s
    plc.stays({"pusherExtend": True, "motorOn": False, "countPushed": pushed_before, "faultCode": NO_FAULT}, JAM_HOLD)

    cylinder.jammed = False  # rod moves: extended switch -> RETRACT -> retracted switch -> done
    plc.wait_for("pusherExtend", False, timeout=STROKE_TIME + RESPONSE_TIMEOUT)  # RETRACT after the extended switch
    plc.check({"motorOn": False})  # still held while the rod returns
    plc.wait_for("countPushed", pushed_before + 1, timeout=STROKE_TIME + RESPONSE_TIMEOUT)  # retracted switch
    plc.wait_for("motorOn", True)  # belt released


# --- 3. A3 Unknown box is pushed (fail-safe) ---
def test_a3_unknown_box_pushed(plc: Plc) -> None:
    """A box the colour sensor never saw (FIFO empty after the Reset) must not reach the good bin."""
    start_machine(plc)
    pass_box_expect_pushed(plc)  # no colour_pass before it


# --- 4. A4 FIFO order: each box is sorted by its OWN colour, oldest first ---
def test_a4_fifo_order(plc: Plc) -> None:
    """Three boxes between the sensors (red, green, red) leave in the same order with their own decisions."""
    start_machine(plc)
    for colour in (RED, GREEN, RED):
        colour_pass(plc, colour, pitch=CLOSE_PITCH)  # 1 s apart: all three are fed before the first reaches the eye (2.3 s)
    pass_box_expect_pushed(plc)  # 1st: red
    pass_box_expect_passed(plc)  # 2nd: green
    pass_box_expect_pushed(plc)  # 3rd: red


# --- 5. A5 A normal Stop keeps the FIFO (decision 27b) ---
def test_a5_normal_stop_keeps_fifo(plc: Plc) -> None:
    """Boxes stay where they are on a normal Stop, so the PLC must still remember their colours."""
    start_machine(plc)
    colour_pass(plc, GREEN)
    stop_machine(plc)
    start_machine(plc)
    pass_box_expect_passed(plc)  # remembered as green; a cleared FIFO would make it unknown -> pushed


# --- 6. T5 E-stop during a push (decisions 34, 64) ---
def test_t5_estop_during_push(plc: Plc) -> None:
    """E-stop removes energy at once (valve off) but keeps the push; Reset keeps the FIFO; Start repeats the push.

    Decision 64: the belt stood still during the E-stop, so the tracking is still right; the green box
    behind must pass. Old PLC (decision 27b): the Reset cleared the FIFO -> the green box was pushed.
    """
    start_machine(plc)
    colour_pass(plc, RED)  # box at the pusher
    colour_pass(plc, GREEN)  # box behind it, still between the sensors
    pushed_before = plc.read("countPushed")
    beam_pass(plc)
    plc.wait_for("pusherExtend", True, timeout=POSITION_DELAY + RESPONSE_TIMEOUT)  # EXTEND, rod moving

    plc.write("eStop", True)
    plc.wait_for("state", ESTOP)
    plc.wait_for("pusherExtend", False)  # valve off, the spring retracts the rod
    plc.check({"motorOn": False, "redLamp": True})

    plc.write("eStop", False)
    plc.pulse("resetButton")  # accepted; the E-stop Reset keeps the FIFO (decision 64): the green entry stays
    plc.wait_for("state", STOPPED)
    plc.check({"countPushed": pushed_before})  # the aborted push was not counted

    start_machine(plc)
    plc.wait_for("pusherExtend", True)  # the remembered push is repeated right after Start
    plc.wait_for("motorOn", False)
    plc.wait_for("countPushed", pushed_before + 1, timeout=PUSH_DONE_TIMEOUT)
    plc.wait_for("motorOn", True)

    pass_box_expect_passed(plc)  # the green box kept its entry -> passes (old PLC: entry cleared -> pushed)


# --- 7. T6 Red box sitting in the beam during an E-stop (finding #4) ---
def test_t6_red_box_in_beam_during_estop(plc: Plc) -> None:
    """The box is still in the beam when the E-stop comes; after Reset + Start there is no new edge, it is pushed anyway."""
    start_machine(plc)
    colour_pass(plc, RED)
    pushed_before = plc.read("countPushed")

    box_reaches_eye(plc)
    plc.write("photoEye", True)  # the box enters the beam ...
    time.sleep(0.2)  # ... and is still in it (a box blocks it 0.6 s) when the E-stop comes
    plc.write("eStop", True)
    plc.wait_for("state", ESTOP)
    plc.check({"pusherExtend": False, "motorOn": False})

    plc.write("eStop", False)
    plc.pulse("resetButton")  # an E-stop Reset does not need a free beam (only a FAULT Reset does)
    plc.wait_for("state", STOPPED)

    start_machine(plc)  # the beam is still blocked: no new rising edge
    plc.wait_for("pusherExtend", True, timeout=POSITION_DELAY + RESPONSE_TIMEOUT)  # remaining travel, then EXTEND
    plc.write("photoEye", False)  # the box has moved out of the beam toward the plate
    plc.wait_for("countPushed", pushed_before + 1, timeout=PUSH_DONE_TIMEOUT)
    plc.wait_for("motorOn", True)
    plc.check({"faultCode": NO_FAULT})


# --- 8. T7 Normal Stop while a red box travels to the pusher (finding #5, virtual encoder) ---
def test_t7_stop_while_red_box_travels(plc: Plc) -> None:
    """Stop pauses the box tracking; after Start only the REMAINING travel time is waited, then the push.

    Measured from RUNNING to EXTEND: ~0 s would mean the clock ran on during the Stop (old TON),
    ~0.65 s would mean the travel restarted; the virtual encoder gives positionDelay minus the part already travelled.
    """
    start_machine(plc)
    colour_pass(plc, RED)
    pushed_before = plc.read("countPushed")

    box_reaches_eye(plc)
    t_edge = time.monotonic()
    plc.write("photoEye", True)  # box front at the eye; it stays in the beam while the belt is stopped
    time.sleep(0.3)  # the box travels 0.3 s of its 0.65 s ...
    t_stop = time.monotonic()
    plc.pulse("stopButton")  # ... then a normal Stop
    plc.wait_for("state", STOPPED)
    plc.stays({"state": STOPPED, "pusherExtend": False}, 1.5)  # paused: no push while the belt stands

    t_running = start_machine(plc)
    t_extend = plc.wait_for("pusherExtend", True, timeout=POSITION_DELAY + RESPONSE_TIMEOUT)
    plc.write("photoEye", False)  # box left the beam on its way to the plate
    remaining = POSITION_DELAY - (t_stop - t_edge)
    measured = t_extend - t_running
    assert abs(measured - remaining) <= TIMING_TOLERANCE, (
        f"push started {measured:.2f} s after RUNNING, expected the remaining {remaining:.2f} s"
    )
    plc.wait_for("countPushed", pushed_before + 1, timeout=PUSH_DONE_TIMEOUT)
    plc.wait_for("motorOn", True)


# --- 9. T7b Normal Stop while the pusher extends (finding #5) ---
def test_t7b_stop_while_pusher_extends(plc: Plc) -> None:
    """A normal Stop does not remove energy: the valve stays on, the rod reaches its end, the PLC waits for Start."""
    start_machine(plc)
    colour_pass(plc, RED)
    pushed_before = plc.read("countPushed")
    beam_pass(plc)
    plc.wait_for("pusherExtend", True, timeout=POSITION_DELAY + RESPONSE_TIMEOUT)  # EXTEND

    stop_machine(plc)
    plc.stays({"state": STOPPED, "pusherExtend": True}, STROKE_TIME + 0.5)  # valve stays on; the rod gets to its end
    plc.check({"pusherExtended": True, "countPushed": pushed_before})  # at the end, but paused: no RETRACT yet

    start_machine(plc)
    plc.wait_for("pusherExtend", False)  # RETRACT right after Start
    plc.wait_for("countPushed", pushed_before + 1, timeout=STROKE_TIME + RESPONSE_TIMEOUT)
    plc.wait_for("motorOn", True)
