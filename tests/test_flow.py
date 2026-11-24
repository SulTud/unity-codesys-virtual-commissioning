"""Long run: 100 boxes in random colours, every single one must end up in the right place.

Each box is checked on its own through the counter differences (red -> countPushed +1,
green -> countPassed +1); one wrong decision fails the test and names the box.
Boxes are 1.5 s of belt apart and travel 2.3 s from the colour sensor to the eye (plant.BeltClock,
decision 49d), so two boxes are between the sensors at a time and the FIFO is used as on the real
line. Each box is fed just before it is due, in belt-time order (feed, feed, eye, feed, eye, ...).
The colours come from a fixed seed: every run sorts the same sequence, so a failure can be repeated.

Takes about 4-5 minutes. Skip it in quick runs:  uv run pytest -v -m "not slow"

File map (each block below starts with a "--- N." comment):
  0. Imports and run settings
  1. The 100-box test
"""

# --- 0. Imports and run settings ---
import random

import pytest

from plant import colour_pass, pass_box_expect_passed, pass_box_expect_pushed, start_machine
from plc import GREEN, NO_FAULT, RED, RUNNING, Plc

FLOW_BOXES = 100
SEED = 20261122  # fixed seed = the same colour sequence on every run


# --- 1. 100 boxes, 0 wrong sorts ---
@pytest.mark.slow
def test_flow_100_boxes_no_wrong_sort(plc: Plc) -> None:
    """Sort 100 random red/green boxes; each must get its own decision, with no fault and no stop."""
    rng = random.Random(SEED)
    colours = [rng.choice((RED, GREEN)) for _ in range(FLOW_BOXES)]

    start_machine(plc)
    fed = 0  # boxes that have passed the colour sensor so far
    for index, colour in enumerate(colours):
        # Feed every box that enters before this one reaches the eye: at 1.5 s pitch and 2.3 s travel
        # that is the box itself and the one behind it (index + 1), so 2 entries are in the FIFO.
        while fed < FLOW_BOXES and fed <= index + 1:
            colour_pass(plc, colours[fed])
            fed += 1
        name = "red" if colour == RED else "green"
        try:
            if colour == RED:
                pass_box_expect_pushed(plc)
            else:
                pass_box_expect_passed(plc)
            plc.check({"state": RUNNING, "faultCode": NO_FAULT})
        except AssertionError as error:
            raise AssertionError(f"box {index + 1} of {FLOW_BOXES} ({name}): {error}") from None
