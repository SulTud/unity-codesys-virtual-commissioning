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
    CLOSE_PITCH,
    COLOUR_TIME,
    box_enters,
    box_reaches_eye,
    colour_pass,
    pass_box_expect_passed,
    pass_box_expect_pushed,
    start_machine,
)
from plc import GREEN, NO_FAULT, RED, Plc

CHATTER_GAP = 0.04  # s the signal drops inside one box: 2 PLC cycles (20 ms), so the old code surely sees it
PHANTOM_WATCH = 0.55  # s waited after box 1 left the beam (~0.64 s after its edge): a phantom push (2nd edge ~0.34 s + positionDelay 0.65 s + I/O) shows by ~1.1 s; box 2 is due at 1.5 s


# --- 1. Chattering box steps: one box, but the signal drops once in the middle ---
def colour_pass_chattering(plc: Plc, colour: int, pitch: float) -> None:
    """ONE box passes the colour sensor (`pitch` behind the previous one), but the signal drops to 0 for CHATTER_GAP."""
    box_enters(pitch)  # one tracked box on the belt clock (it reaches the eye 2.3 s later)
    plc.write("colourCode", colour)
    time.sleep(COLOUR_TIME / 2)
    plc.write("colourCode", 0)  # chatter: the sensor loses the box for a moment
    time.sleep(CHATTER_GAP)
    plc.write("colourCode", colour)  # same box again (old code: a second rising edge = phantom box)
    time.sleep(COLOUR_TIME / 2)
    plc.write("colourCode", 0)


def beam_pass_chattering(plc: Plc) -> None:
    """The next box travels to the photo-eye and passes it, but the beam is free for CHATTER_GAP in the middle."""
    box_reaches_eye(plc)
    plc.write("photoEye", True)
    time.sleep(BEAM_TIME / 2)
    plc.write("photoEye", False)  # chatter: a reflection makes the beam look free for a moment
    time.sleep(CHATTER_GAP)
    plc.write("photoEye", True)  # same box again (old code: a second rising edge = reads the NEXT box's colour)
    time.sleep(BEAM_TIME / 2)
    plc.write("photoEye", False)


# --- 2. CH1 colour sensor chatter on a red box ---
def test_ch1_colour_chatter_does_not_shift_fifo(plc: Plc) -> None:
    """Red (chattering), green, red: each box must still get its own decision.

    Old code: FIFO = red, red(phantom), green, red -> box 2 (green) is pushed, box 3 (red) PASSES.
    """
    start_machine(plc)
    colour_pass_chattering(plc, RED, pitch=CLOSE_PITCH)  # 1 s apart: all three are fed before box 1 reaches the eye
    colour_pass(plc, GREEN, pitch=CLOSE_PITCH)
    colour_pass(plc, RED, pitch=CLOSE_PITCH)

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
    colour_pass(plc, GREEN)  # box 1
    colour_pass(plc, RED)  # box 2, 1.5 s of belt behind box 1: its entry is in the FIFO when box 1 chatters

    before = plc.snapshot("countPassed", "countPushed")
    beam_pass_chattering(plc)  # box 1, green
    time.sleep(PHANTOM_WATCH)  # give a wrong (phantom) push time to start; box 2 arrives 1.5 s after box 1, so this fits
    plc.check({"countPassed": before["countPassed"] + 1, "countPushed": before["countPushed"], "pusherExtend": False})

    pass_box_expect_pushed(plc)  # box 2 red
    colour_pass(plc, GREEN)  # box 3, fed after box 2 (feeding it earlier would make box 2 late at the eye)
    pass_box_expect_passed(plc)  # box 3 green
    plc.check({"faultCode": NO_FAULT})
