"""Sensor chatter (findings log #2, M2): a flickering sensor must not shift the FIFO.

A real sensor signal is not always clean: a dirty lens, a reflection on a box edge or a loose
wire can drop the signal for a few milliseconds while ONE box passes. The PLC counts rising
edges, so one box then looks like two (a phantom box) and every later box is sorted with the
colour of the box before it. The dangerous result is silent: a red box reaches the good bin.

These tests were written BEFORE the fix, to prove the bug on the old PLC code (expected FAIL),
then to prove the fix (expected PASS). Black-box (decision 40): only the counters tell.

Run from the tests folder:  uv run pytest -v test_chatter.py

File map (each block below starts with a "--- N." comment):
  0. Imports and chatter timing
  1. Chattering box steps: colour_pass_chattering(), beam_pass_chattering()
  2. CH1 colour sensor chatter on a red box
  3. CH2 photo-eye chatter on a green box
"""

# --- 0. Imports and chatter timing ---
import time

from plant import (
    BEAM_TIME,
    BOX_GAP,
    COLOUR_TIME,
    colour_pass,
    pass_box_expect_passed,
    pass_box_expect_pushed,
    start_machine,
)
from plc import GREEN, NO_FAULT, RED, Plc

CHATTER_GAP = 0.04  # s the signal drops inside one box: 2 PLC cycles (20 ms), so the old code surely sees it


# --- 1. Chattering box steps: one box, but the signal drops once in the middle ---
def colour_pass_chattering(plc: Plc, colour: int) -> None:
    """ONE box passes the colour sensor, but the signal drops to 0 for CHATTER_GAP in the middle."""
    plc.write("colourCode", colour)
    time.sleep(COLOUR_TIME / 2)
    plc.write("colourCode", 0)  # chatter: the sensor loses the box for a moment
    time.sleep(CHATTER_GAP)
    plc.write("colourCode", colour)  # same box again (old code: a second rising edge = phantom box)
    time.sleep(COLOUR_TIME / 2)
    plc.write("colourCode", 0)
    time.sleep(BOX_GAP)


def beam_pass_chattering(plc: Plc) -> None:
    """ONE box passes the photo-eye, but the beam is free for CHATTER_GAP in the middle."""
    plc.write("photoEye", True)
    time.sleep(BEAM_TIME / 2)
    plc.write("photoEye", False)  # chatter: a reflection makes the beam look free for a moment
    time.sleep(CHATTER_GAP)
    plc.write("photoEye", True)  # same box again (old code: a second rising edge = reads the NEXT box's colour)
    time.sleep(BEAM_TIME / 2)
    plc.write("photoEye", False)
    time.sleep(BOX_GAP)


# --- 2. CH1 colour sensor chatter on a red box ---
def test_ch1_colour_chatter_does_not_shift_fifo(plc: Plc) -> None:
    """Red (chattering), green, red: each box must still get its own decision.

    Old code: FIFO = red, red(phantom), green, red -> box 2 (green) is pushed, box 3 (red) PASSES.
    """
    start_machine(plc)
    colour_pass_chattering(plc, RED)
    colour_pass(plc, GREEN)
    colour_pass(plc, RED)

    pass_box_expect_pushed(plc)  # box 1 red
    pass_box_expect_passed(plc)  # box 2 green (old code: pushed, the phantom red entry is read here)
    pass_box_expect_pushed(plc)  # box 3 red (old code: reads green -> the good bin, silently)
    plc.check({"faultCode": NO_FAULT})


# --- 3. CH2 photo-eye chatter on a green box ---
def test_ch2_eye_chatter_does_not_consume_next_entry(plc: Plc) -> None:
    """Green (chattering at the eye), red, green: the chatter must not read the red box's entry.

    Old code: the 2nd edge of box 1 (machine IDLE again after the green decision) reads box 2's red
    entry and starts a push; box 2 then reads green -> the red box PASSES (or a SPACING fault stops it).
    """
    start_machine(plc)
    for colour in (GREEN, RED, GREEN):
        colour_pass(plc, colour)

    before = plc.snapshot("countPassed", "countPushed")
    beam_pass_chattering(plc)  # box 1, green
    time.sleep(1.0)  # give a wrong (phantom) push time to start, so the counters below can show it
    plc.check({"countPassed": before["countPassed"] + 1, "countPushed": before["countPushed"], "pusherExtend": False})

    pass_box_expect_pushed(plc)  # box 2 red
    pass_box_expect_passed(plc)  # box 3 green
    plc.check({"faultCode": NO_FAULT})
