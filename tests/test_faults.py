"""FAULT handling, automated: TEST_PLAN.md F1-F6 (decisions 26, 27, 34, 35).

Black-box (decision 40): faults are seen through `state`, `faultCode`, the lamps and the motor;
a cleared FIFO is seen through the next box (unknown -> pushed). F3 fills the FIFO with 9 real
colour edges instead of the manual shortcut `sorter.boxCount := 8`.
The PLC runs with its default parameters (maxBlockedTime 1 s): no hand-written values to restore.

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
"""

# --- 0. Imports and tolerances ---
import time

from plant import STROKE_TIME, beam_pass, colour_pass, pass_box_expect_pushed, start_machine
from plc import (
    BOX_TOO_LONG,
    ESTOP,
    FAULT,
    FIFO_OVERFLOW,
    GREEN,
    MAX_BLOCKED_TIME,
    NO_FAULT,
    POSITION_DELAY,
    RED,
    RESPONSE_TIMEOUT,
    SPACING,
    STOPPED,
    Plc,
)

NO_CHANGE_TIME = 1.0  # s, how long "nothing happens" is watched after a refused command
PUSH_DONE_TIMEOUT = 2 * STROKE_TIME + RESPONSE_TIMEOUT  # s, extend + retract once the valve is on
LAMPS_OFF = {"redLamp": False, "yellowLamp": False, "greenLamp": False}


def block_beam_until_box_too_long(plc: Plc) -> None:
    """Leave the beam blocked (a stuck box) and check that BOX_TOO_LONG comes after maxBlockedTime, not earlier."""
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
        colour_pass(plc, colour)
    plc.check({"state": STOPPED, "faultCode": NO_FAULT})  # full, but nothing lost yet

    colour_pass(plc, RED)  # 9th box: no place for its colour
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
        colour_pass(plc, RED)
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
