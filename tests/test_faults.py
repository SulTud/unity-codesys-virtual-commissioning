"""FAULT handling, automated: TEST_PLAN.md F1-F6 (decisions 26, 27, 34, 35).

Black-box (decision 40): faults are seen through `state`, `faultCode`, the lamps and the motor;
a cleared FIFO is seen through the next box (unknown -> pushed). F3 fills the FIFO with 9 real
colour edges instead of the manual shortcut `sorter.boxCount := 8`.
The PLC runs with its default parameters (maxBlockedTime 1 s): no hand-written values to restore.
A tracked box travels 2.3 s of belt to the eye (plant.BeltClock, decision 49d); F3/F5 feed colours
while the belt stands with a marked test shortcut (colour_pass_belt_stopped).

Run from the tests folder:  uv run pytest -v

File map (each block below starts with a "--- N." comment):
  0. Imports and tolerances
  1. F1 + F4 SPACING; Reset refused while the beam is blocked, accepted when free; push repeats
  2. F2a BOX_TOO_LONG, green box, belt running
  3. F2b BOX_TOO_LONG also counts while the belt is held
  4. F2c no BOX_TOO_LONG while not RUNNING
  5. F3 FIFO_OVERFLOW on the 9th box; Reset empties the FIFO
  6. F5 first-out: the first fault is kept
  7. F6 E-stop during FAULT: each stop needs its own Reset
  8. J1 jam while extending -> EXTEND_TIMEOUT; Reset refused until the rod is home; push repeats
  9. J2 jam while retracting -> RETRACT_TIMEOUT; Reset refused until the rod is home; push completes
 10. J3 a jam does not erase the tracking: the green box behind the jammed push still passes (R1, decision 64)
"""

# --- 0. Imports and tolerances ---
import time

from plant import (
    BOX_GAP,
    STROKE_TIME,
    Cylinder,
    beam_pass,
    box_reaches_eye,
    colour_pass,
    colour_pass_belt_stopped,
    pass_box_expect_passed,
    pass_box_expect_pushed,
    start_machine,
)
from plc import (
    BOX_TOO_LONG,
    ESTOP,
    EXTEND_TIMEOUT,
    FAULT,
    FIFO_OVERFLOW,
    GREEN,
    MAX_BLOCKED_TIME,
    MAX_STROKE_TIME,
    NO_FAULT,
    POSITION_DELAY,
    RED,
    RESPONSE_TIMEOUT,
    RETRACT_TIMEOUT,
    SPACING,
    STOPPED,
    Plc,
)

NO_CHANGE_TIME = 1.0  # s, how long "nothing happens" is watched after a refused command
PUSH_DONE_TIMEOUT = 2 * STROKE_TIME + RESPONSE_TIMEOUT  # s, extend + retract once the valve is on
LAMPS_OFF = {"redLamp": False, "yellowLamp": False, "greenLamp": False}


def block_beam_until_box_too_long(plc: Plc) -> None:
    """The next box travels to the eye and stays there (a stuck box): BOX_TOO_LONG after maxBlockedTime, not earlier."""
    box_reaches_eye(plc)  # a tracked box first travels 2.3 s of belt (arrival window, decision 49)
    t_edge = time.monotonic()
    plc.write("photoEye", True)  # and leave it: a box stuck in the beam, or two touching boxes
    t_fault = plc.wait_for("state", FAULT, timeout=MAX_BLOCKED_TIME + RESPONSE_TIMEOUT)
    blocked = t_fault - t_edge
    assert MAX_BLOCKED_TIME - 0.1 <= blocked <= MAX_BLOCKED_TIME + 0.3, f"FAULT after {blocked:.2f} s of blocked beam"
    plc.check({"faultCode": BOX_TOO_LONG})


# --- 1. F1 + F4 SPACING, then Reset only with a free beam (decision 27d code 1 + the Reset condition) ---
def test_f1_f4_spacing_then_reset_only_when_beam_free(plc: Plc) -> None:
    """A second box at the eye while the first is pushed -> FAULT SPACING; Reset refused until the beam is free."""
    start_machine(plc)
    colour_pass(plc, RED)
    pushed_before = plc.read("countPushed")
    beam_pass(plc)  # box 1 goes to the pusher
    plc.wait_for("pusherExtend", True, timeout=POSITION_DELAY + RESPONSE_TIMEOUT)  # box 1 is being pushed

    # F1: box 2 reaches the eye too early and stays there
    time.sleep(BOX_GAP)  # beam free long enough for the PLC input filter (100 ms), so box 2 makes a new edge
    plc.write("photoEye", True)
    plc.wait_for("state", FAULT)
    plc.wait_for("pusherExtend", False)  # valve off, spring retracts
    plc.check({"faultCode": SPACING, "motorOn": False, "greenLamp": False, "redLamp": False})
    plc.stays({"state": FAULT, "yellowLamp": True}, NO_CHANGE_TIME)  # yellow STEADY (blinking would fail here)

    # F4: Reset refused while the cause (blocked beam) is still there
    plc.pulse("resetButton")
    plc.stays({"state": FAULT, "faultCode": SPACING}, NO_CHANGE_TIME)

    plc.write("photoEye", False)  # operator cleared the belt
    plc.pulse("resetButton")
    plc.wait_for("state", STOPPED)
    plc.check({"faultCode": NO_FAULT, **LAMPS_OFF})
    plc.stays({"state": STOPPED, "motorOn": False}, NO_CHANGE_TIME)  # Reset never starts the machine
    plc.check({"countPushed": pushed_before})  # the aborted push was not counted

    # Decision 34: the interrupted push of box 1 is repeated after Start (an empty push if it was removed: fail-safe)
    start_machine(plc)
    plc.wait_for("pusherExtend", True)
    plc.wait_for("countPushed", pushed_before + 1, timeout=PUSH_DONE_TIMEOUT)
    plc.wait_for("motorOn", True)


# --- 2. F2a BOX_TOO_LONG with a green box, belt running (decision 27d code 2) ---
def test_f2a_box_too_long_green_box(plc: Plc) -> None:
    """Beam blocked longer than any single box (0.6 s) -> FAULT BOX_TOO_LONG after 1 s; belt off, yellow steady."""
    start_machine(plc)
    colour_pass(plc, GREEN)  # green: no push sequence, so SPACING cannot interfere
    block_beam_until_box_too_long(plc)
    plc.check({"motorOn": False, "yellowLamp": True, "greenLamp": False})

    plc.write("photoEye", False)
    plc.pulse("resetButton")
    plc.wait_for("state", STOPPED)
    plc.check({"faultCode": NO_FAULT})


# --- 3. F2b BOX_TOO_LONG also counts while the belt is held (plan-review finding 2026-11-10) ---
def test_f2b_box_too_long_while_belt_held(plc: Plc) -> None:
    """A red box stays in the beam: EXTEND holds the belt at 0.65 s, the watchdog still fires at 1 s."""
    start_machine(plc)
    colour_pass(plc, RED)
    pushed_before = plc.read("countPushed")
    block_beam_until_box_too_long(plc)  # EXTEND (belt held) starts at 0.65 s, inside the 1 s
    plc.wait_for("pusherExtend", False)  # valve off

    plc.write("photoEye", False)
    plc.wait_for("pusherRetracted", True, timeout=STROKE_TIME + RESPONSE_TIMEOUT)  # rod was half out: FAULT Reset needs it home (decision 46c)
    plc.pulse("resetButton")
    plc.wait_for("state", STOPPED)
    plc.check({"faultCode": NO_FAULT, "countPushed": pushed_before})

    # Clean-up + decision 34: the interrupted push is repeated after Start
    start_machine(plc)
    plc.wait_for("pusherExtend", True)
    plc.wait_for("countPushed", pushed_before + 1, timeout=PUSH_DONE_TIMEOUT)
    plc.wait_for("motorOn", True)


# --- 4. F2c no BOX_TOO_LONG while the machine is not RUNNING ---
def test_f2c_no_box_too_long_while_stopped(plc: Plc) -> None:
    """In STOPPED a blocked beam is normal (a box waits on the stopped belt): no fault, however long."""
    plc.write("photoEye", True)
    plc.stays({"state": STOPPED, "faultCode": NO_FAULT}, 3 * MAX_BLOCKED_TIME)
    plc.write("photoEye", False)


# --- 5. F3 FIFO_OVERFLOW on the 9th box (decision 27d code 3) ---
def test_f3_fifo_overflow_and_reset_empties_fifo(plc: Plc) -> None:
    """8 colours fit (also while STOPPED); the 9th would be lost -> FAULT FIFO_OVERFLOW; Reset empties the FIFO."""
    colours = [GREEN] + [RED, GREEN] * 3 + [RED]  # 8 boxes; the first is green (used at the end)
    for colour in colours:
        colour_pass_belt_stopped(plc, colour)  # test shortcut: the window counters do not grow while STOPPED
    plc.check({"state": STOPPED, "faultCode": NO_FAULT})  # full, but nothing lost yet

    colour_pass_belt_stopped(plc, RED)  # 9th box: no place for its colour
    plc.wait_for("state", FAULT)
    plc.check({"faultCode": FIFO_OVERFLOW})

    plc.pulse("resetButton")  # beam free -> accepted
    plc.wait_for("state", STOPPED)
    plc.check({"faultCode": NO_FAULT})

    start_machine(plc)
    pass_box_expect_pushed(plc)  # the oldest entry was GREEN: a push proves the FIFO is empty (unknown box)


# --- 6. F5 First-out: the first fault is kept (root cause on the HUD) ---
def test_f5_first_fault_is_kept(plc: Plc) -> None:
    """BOX_TOO_LONG first, then the conditions for FIFO_OVERFLOW: faultCode must stay BOX_TOO_LONG.

    Black-box limit: if the PLC ignores colour edges while in FAULT, this test cannot tell the two
    apart; it still proves the HUD keeps showing the first fault.
    """
    start_machine(plc)
    colour_pass(plc, GREEN)
    block_beam_until_box_too_long(plc)

    for _ in range(9):  # FIFO is empty (the green entry was used at the eye): 9 edges = one too many
        colour_pass_belt_stopped(plc, RED)  # in FAULT the belt stands
    plc.stays({"state": FAULT, "faultCode": BOX_TOO_LONG}, NO_CHANGE_TIME)

    plc.write("photoEye", False)
    plc.pulse("resetButton")
    plc.wait_for("state", STOPPED)
    plc.check({"faultCode": NO_FAULT})


# --- 7. F6 E-stop during FAULT: each stop needs its own Reset (finding #3, decision 35) ---
def test_f6_estop_during_fault(plc: Plc) -> None:
    """E-stop wins over FAULT; the E-stop Reset returns to FAULT (not STOPPED); the FAULT Reset needs a free beam."""
    start_machine(plc)
    colour_pass(plc, GREEN)
    block_beam_until_box_too_long(plc)

    plc.write("eStop", True)
    plc.wait_for("state", ESTOP)
    plc.check({"redLamp": True, "yellowLamp": False})

    plc.write("eStop", False)
    plc.wait_for("yellowLamp", True)  # red + steady yellow: waiting for Reset
    plc.check({"redLamp": True})

    plc.pulse("resetButton")  # beam still blocked
    plc.wait_for("state", FAULT)  # back to FAULT, not STOPPED: the fault still needs its own Reset
    plc.check({"faultCode": BOX_TOO_LONG, "yellowLamp": True, "redLamp": False})

    plc.pulse("resetButton")
    plc.stays({"state": FAULT, "faultCode": BOX_TOO_LONG}, NO_CHANGE_TIME)  # refused: beam still blocked

    plc.write("photoEye", False)
    plc.pulse("resetButton")
    plc.wait_for("state", STOPPED)
    plc.check({"faultCode": NO_FAULT})


# --- 8. J1 Jam while extending (decision 46): EXTEND_TIMEOUT, Reset only with the rod home, push repeats ---
JAM_AFTER = 0.3  # s the rod moves before it jams: it stops half out, so pusherRetracted is FALSE too


def jam_and_expect_timeout(plc: Plc, cylinder: Cylinder, stroke_start: float, code: int) -> None:
    """Jam the rod mid-stroke; FAULT `code` must come maxStrokeTime after the stroke started, not earlier."""
    time.sleep(JAM_AFTER)
    cylinder.jammed = True  # something blocks the rod: the reed switch it heads for never comes
    t_fault = plc.wait_for("state", FAULT, timeout=MAX_STROKE_TIME + RESPONSE_TIMEOUT)
    stroke = t_fault - stroke_start
    assert MAX_STROKE_TIME - 0.2 <= stroke <= MAX_STROKE_TIME + 0.3, f"FAULT {stroke:.2f} s after the stroke started"
    plc.check({"faultCode": code, "motorOn": False, "yellowLamp": True, "greenLamp": False, "redLamp": False})
    plc.wait_for("pusherExtend", False)  # valve off (abort); the jammed rod stays where it is
    plc.check({"pusherRetracted": False, "pusherExtended": False})  # stuck half out


def reset_refused_until_rod_home(plc: Plc, cylinder: Cylinder, code: int) -> None:
    """Reset is refused while the rod is out (decision 46c); after the jam is cleared the spring brings it home."""
    plc.pulse("resetButton")
    plc.stays({"state": FAULT, "faultCode": code}, NO_CHANGE_TIME)  # refused: rod not home

    cylinder.jammed = False  # maintenance cleared the jam; valve is off, so the spring retracts the rod
    plc.wait_for("pusherRetracted", True, timeout=STROKE_TIME + RESPONSE_TIMEOUT)
    plc.pulse("resetButton")
    plc.wait_for("state", STOPPED)
    plc.check({"faultCode": NO_FAULT, **LAMPS_OFF})


def test_j1_jam_while_extending(plc: Plc, cylinder: Cylinder) -> None:
    """Rod jams on its way out -> EXTEND_TIMEOUT after 2 s; Reset needs the rod home; Start repeats the push."""
    start_machine(plc)
    colour_pass(plc, RED)
    pushed_before = plc.read("countPushed")
    beam_pass(plc)
    t_extend = plc.wait_for("pusherExtend", True, timeout=POSITION_DELAY + RESPONSE_TIMEOUT)  # EXTEND starts

    jam_and_expect_timeout(plc, cylinder, t_extend, EXTEND_TIMEOUT)
    reset_refused_until_rod_home(plc, cylinder, EXTEND_TIMEOUT)
    plc.check({"countPushed": pushed_before})  # the aborted push was not counted

    # Decision 34: the interrupted push is repeated after Start, with a fresh 2 s for the stroke
    start_machine(plc)
    plc.wait_for("pusherExtend", True)
    plc.wait_for("countPushed", pushed_before + 1, timeout=PUSH_DONE_TIMEOUT)
    plc.wait_for("motorOn", True)
    plc.check({"faultCode": NO_FAULT})


# --- 9. J2 Jam while retracting (decision 46): RETRACT_TIMEOUT, Reset only with the rod home, push completes ---
def test_j2_jam_while_retracting(plc: Plc, cylinder: Cylinder) -> None:
    """Rod jams on its way back -> RETRACT_TIMEOUT after 2 s; Reset needs the rod home; Start completes the push."""
    start_machine(plc)
    colour_pass(plc, RED)
    pushed_before = plc.read("countPushed")
    beam_pass(plc)
    plc.wait_for("pusherExtend", True, timeout=POSITION_DELAY + RESPONSE_TIMEOUT)  # EXTEND
    t_retract = plc.wait_for("pusherExtend", False, timeout=STROKE_TIME + RESPONSE_TIMEOUT)  # front switch -> RETRACT

    jam_and_expect_timeout(plc, cylinder, t_retract, RETRACT_TIMEOUT)
    reset_refused_until_rod_home(plc, cylinder, RETRACT_TIMEOUT)
    plc.check({"countPushed": pushed_before})  # counted only when the rod is home in RETRACT, not yet

    # Decision 34: RETRACT continues after Start; the rod is already home, so the push completes at once
    start_machine(plc)
    plc.wait_for("countPushed", pushed_before + 1)
    plc.wait_for("motorOn", True)
    plc.check({"pusherExtend": False, "faultCode": NO_FAULT})


# --- 10. J3 A jam does not erase the tracking (finding R1 of the first replay recording, decision 64) ---
def test_j3_jam_keeps_tracking(plc: Plc, cylinder: Cylinder) -> None:
    """Red box pushed, green box behind it already seen by the colour sensor; the rod jams -> EXTEND_TIMEOUT.

    The belt was held during the push and stood still in FAULT, so no box moved: the green box's colour
    is still right and it must pass after Reset + Start. Same timeline as the recording run_20261126_222318.
    Old PLC (decision 27b): the FAULT Reset cleared the FIFO -> the green box was unknown -> pushed.
    """
    start_machine(plc)
    colour_pass(plc, RED)  # box R: will be pushed
    colour_pass(plc, GREEN)  # box G, 1.5 s of belt behind R: its colour is stored BEFORE the jam
    pushed_before = plc.read("countPushed")
    beam_pass(plc)  # R reaches the eye (takes R's entry); G is still between the sensors
    t_extend = plc.wait_for("pusherExtend", True, timeout=POSITION_DELAY + RESPONSE_TIMEOUT)  # EXTEND starts, belt held

    jam_and_expect_timeout(plc, cylinder, t_extend, EXTEND_TIMEOUT)
    reset_refused_until_rod_home(plc, cylinder, EXTEND_TIMEOUT)  # cylinder fault: this Reset must keep the FIFO

    start_machine(plc)
    plc.wait_for("pusherExtend", True)  # R's push is repeated (decision 34)
    plc.wait_for("countPushed", pushed_before + 1, timeout=PUSH_DONE_TIMEOUT)
    plc.wait_for("motorOn", True)

    pass_box_expect_passed(plc)  # G kept its entry -> passes (old PLC: pushed as unknown)
    plc.check({"faultCode": NO_FAULT})
