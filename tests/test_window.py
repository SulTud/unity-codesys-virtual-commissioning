"""Arrival window (decision 49, M2): the PLC checks that each box reaches the photo-eye when it should.

A box needs 2.3 s of belt running from the colour sensor to the photo-eye (1.15 m at 0.5 m/s).
Without a check, the PLC gives the oldest FIFO entry to whatever box reaches the eye next, so a box
taken off the belt (or put on it) between the sensors shifts the FIFO and a red box can PASS, silently.
With the window, each FIFO entry is stamped with the belt odometer:
  - W1: the box never comes (later than 2.3 + 0.2 s)        -> FAULT BOX_MISSING (decision 49a);
  - W2: a box comes too early (before 2.3 - 0.2 s)          -> it has no entry of its own: unknown,
        pushed (fail-safe), and the waiting entry stays for its real box (decision 49b).

These tests were written BEFORE the PLC change, to prove the gap on the old code (expected FAIL),
then to prove the fix (expected PASS). Black-box (decision 40): state, faultCode and counters only.

Run from the tests folder:  uv run pytest -v test_window.py

File map (each block below starts with a "--- N." comment):
  0. Imports and timing
  1. W1 box removed between the sensors -> BOX_MISSING; after Reset the next box is unknown -> pushed
  2. W2 box put on the belt between the sensors -> pushed as unknown; the real box keeps its colour
"""

# --- 0. Imports and timing ---
import time

from plant import BEAM_TIME, BELT, PUSH_TIMEOUT, colour_pass, pass_box_expect_passed, pass_box_expect_pushed, start_machine
from plc import (
    ARRIVAL_TIME,
    ARRIVAL_TOLERANCE,
    BOX_MISSING,
    FAULT,
    GREEN,
    NO_FAULT,
    RED,
    RESPONSE_TIMEOUT,
    STOPPED,
    Plc,
)

MISSING_AFTER = ARRIVAL_TIME + ARRIVAL_TOLERANCE  # s of belt running after the colour edge: the latest a box may arrive
EARLY_AGE = 0.8  # s of belt running after box 1's colour edge when the extra box reaches the eye: well before 2.3 - 0.2


# --- 1. W1 Box removed between the sensors (decision 49a) ---
def test_w1_removed_box_gives_box_missing(plc: Plc) -> None:
    """Green box 1 is taken off the belt between the sensors; red box 2 follows.

    New PLC: box 1's entry expires 2.5 s (belt) after its colour edge -> FAULT BOX_MISSING, belt stops
    before box 2 arrives; after Reset (FIFO cleared) box 2 is unknown -> pushed.
    Old PLC: no fault; box 2 would take box 1's GREEN entry and pass to the good bin.
    """
    start_machine(plc)
    stamp_1 = colour_pass(plc, GREEN)  # box 1
    colour_pass(plc, RED)  # box 2, 1.5 s of belt behind box 1
    BELT.remove_oldest()  # the operator takes box 1 off the belt: it will never reach the eye

    plc.wait_for("state", FAULT, timeout=MISSING_AFTER + RESPONSE_TIMEOUT)
    plc.wait_for("motorOn", False)  # belt stopped, so the belt clock stops too
    plc.check({"faultCode": BOX_MISSING, "yellowLamp": True, "greenLamp": False, "redLamp": False})
    expired_at = BELT.now() - stamp_1  # belt time from box 1's colour edge to the fault
    assert MISSING_AFTER - 0.1 <= expired_at <= MISSING_AFTER + 0.3, (
        f"BOX_MISSING after {expired_at:.2f} s of belt, expected ~{MISSING_AFTER:.1f} s"
    )

    plc.pulse("resetButton")  # beam free, rod home -> accepted; the FIFO is cleared
    plc.wait_for("state", STOPPED)
    plc.check({"faultCode": NO_FAULT})

    start_machine(plc)
    pass_box_expect_pushed(plc)  # box 2 (red) has no entry after the Reset -> unknown -> pushed (fail-safe)
    plc.check({"faultCode": NO_FAULT})


# --- 2. W2 Box put on the belt between the sensors (decision 49b) ---
def test_w2_early_box_pushed_real_box_keeps_its_colour(plc: Plc) -> None:
    """A box the colour sensor never saw reaches the eye while green box 1 is still on its way.

    New PLC: box 1's entry is too young (0.8 s < 2.1 s), so the early box gets no entry: unknown ->
    pushed; box 1 then arrives on time, reads its own GREEN entry and passes. No fault.
    Old PLC: the early box takes box 1's GREEN entry and passes; box 1 is then unknown and pushed.
    """
    start_machine(plc)
    stamp_1 = colour_pass(plc, GREEN)  # box 1: its entry waits in the FIFO
    BELT.wait_until(stamp_1 + EARLY_AGE, "early box")  # an extra box was put on the belt between the sensors

    before = plc.snapshot("countPassed", "countPushed")
    plc.write("photoEye", True)  # the extra box (not tracked by the belt clock) passes the eye
    time.sleep(BEAM_TIME)
    plc.write("photoEye", False)
    plc.wait_for("countPushed", before["countPushed"] + 1, timeout=PUSH_TIMEOUT)  # unknown -> rejected
    plc.wait_for("motorOn", True)  # belt released after the push
    plc.check({"countPassed": before["countPassed"], "faultCode": NO_FAULT})

    pass_box_expect_passed(plc)  # box 1 arrives on time and still has its GREEN entry
    plc.check({"faultCode": NO_FAULT})
