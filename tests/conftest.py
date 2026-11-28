"""Shared pytest setup (fixtures) for all PLC tests: connection, plant models, known state before every test.

pytest finds this file by its name and runs it around the tests; test files never import it.
A test only writes a parameter called `plc` (and `cylinder` if it needs the jam switch) and
pytest hands it a connected PLC in the known state, with the simulated cylinder and belt clock running.
C# analogy: NUnit [OneTimeSetUp] (connection + plant models for the run) + [SetUp] (known state before each test).

File map (each block below starts with a "--- N." comment):
  0. Imports
  1. plc_session: ONE connection for the whole run; at the end the machine is left stopped
  2. bring_to_known_state(): inputs idle, E-stop press + release, Reset, STOPPED, cylinder home, belt empty (decisions 42, 46c)
  2b. empty_fifo(): forgets old box colours through a tracking fault (decision 64: a plain Reset keeps them)
  3. finish_pending_push(): completes a push left unfinished earlier (decision 34: it survives Reset)
  4. belt: the belt clock (decision 49d), running for the whole run
  5. cylinder: the simulated pusher, running for the whole run; first clean-up at session start
  6. Failure hook: marks a failed test, so 7 can clean up after it
  7. plc: the fixture the tests ask for = known state before every test, clean-up after a failed one
"""

# --- 0. Imports ---
import time

import pytest

from plant import BELT, STROKE_TIME, BeltClock, Cylinder, colour_pass_belt_stopped, start_machine, stop_machine
from plc import ESTOP, FAULT, FIFO_OVERFLOW, POSITION_DELAY, RED, RESPONSE_TIMEOUT, STOPPED, Plc, describe

FIFO_SLOTS = 8  # FB_Sorter fifo: ARRAY[0..7]; one more colour edge than this always gives FIFO_OVERFLOW


# --- 1. One connection for the whole test run (scope="session" = created once, shared by all tests) ---
@pytest.fixture(scope="session")
def plc_session():
    """Open one secure OPC UA session; after the last test, release all inputs, press Stop and close."""
    plc = Plc()
    try:
        yield plc  # every test of the run happens here
    finally:  # runs even if a test crashed: leave the machine stopped, no button held
        plc.write_idle_inputs()
        plc.pulse("stopButton")
        plc.close()


# --- 2. Known state through signals only (decision 42): same steps an operator would do ---
def bring_to_known_state(plc: Plc, cylinder: Cylinder, force_empty_fifo: bool = False) -> None:
    """Inputs idle -> E-stop press + release -> Reset -> STOPPED; Reset a second time if a sorter fault was latched;
    then empty the PLC's FIFO if old box colours may still be in it (2b).

    `force_empty_fifo`: always empty it (session start, after a failed test: the PLC's memory is unknown there).
    If STOPPED is not reached, raise: pytest then reports the test as ERROR (it did not start), not as FAIL.
    """
    cylinder.jammed = False  # a jam left by a failed test must not leak into the next one
    leftover = BELT.has_boxes()  # boxes the last test fed but never brought to the eye: their colours may still be in the FIFO
    BELT.forget_boxes()  # no box between the sensors any more (the PLC side is emptied in 2b if needed)
    plc.write_idle_inputs()  # buttons released, beam free, no colour
    plc.write("eStop", True)  # E-stop wins from every state (STOPPED, RUNNING, FAULT, ...); valve off
    plc.wait_for("state", ESTOP)
    plc.write("eStop", False)  # released: ESTOP now waits for Reset
    plc.pulse("resetButton")  # accepted; since decision 64 it keeps the FIFO (E-stop does not break the tracking)

    if plc.read("state") == FAULT:  # a latched sorter fault comes back after the E-stop Reset (decision 35)
        plc.wait_for("pusherRetracted", True, timeout=STROKE_TIME + RESPONSE_TIMEOUT)  # FAULT Reset needs the rod home (decision 46c)
        plc.pulse("resetButton")  # its own Reset; accepted: beam free (photoEye FALSE) and rod home

    try:
        plc.wait_for("state", STOPPED)
        plc.wait_for("pusherRetracted", True, timeout=STROKE_TIME + RESPONSE_TIMEOUT)  # valve off -> rod home
    except AssertionError as error:
        state = plc.read("state")
        raise RuntimeError(
            f"known state not reached ({error}); state = {describe('state', state)}; test not started"
        ) from None

    if force_empty_fifo or leftover:
        empty_fifo(plc)


# --- 2b. Empty the FIFO through signals only (decision 64: only a tracking fault's Reset clears it) ---
def empty_fifo(plc: Plc) -> None:
    """Colour edges on the stopped belt until FIFO_OVERFLOW (at most 9), then its Reset, which clears the FIFO.

    Black-box (decision 40): the number of old entries cannot be read, so we fill the FIFO until it overflows;
    with k old entries this takes 9 - k edges (~0.4 s each). Must run BEFORE the belt runs again: old entries
    would expire on a running belt and give BOX_MISSING. Same steps an operator could do; no test-only PLC input.
    """
    for _ in range(FIFO_SLOTS + 1):
        colour_pass_belt_stopped(plc, RED)  # one colour edge; waits BOX_GAP afterwards, so the PLC has seen it
        if plc.read("state") == FAULT:
            break  # overflow reached
    try:
        plc.wait_for("state", FAULT)
        plc.check({"faultCode": FIFO_OVERFLOW})
        plc.pulse("resetButton")  # beam free, rod home -> accepted; a tracking fault's Reset clears the FIFO
        plc.wait_for("state", STOPPED)
    except AssertionError as error:
        raise RuntimeError(f"FIFO could not be emptied ({error}); test not started") from None
    finally:
        BELT.forget_boxes()  # the edges above were not real boxes


# --- 3. Finish a push the PLC still remembers (decision 34): run the belt once, let the cylinder complete it ---
def finish_pending_push(plc: Plc) -> None:
    """Start, give a remembered push time to happen, wait until the belt is free again, Stop.

    A remembered push is invisible while STOPPED (black-box), so this runs it out instead of guessing.
    Without a remembered push it only costs ~5 s (warning + waiting).
    """
    start_machine(plc)
    time.sleep(POSITION_DELAY + RESPONSE_TIMEOUT)  # a remembered WAIT_POSITION reaches EXTEND in this time
    plc.wait_for("pusherExtend", False, timeout=2 * STROKE_TIME + RESPONSE_TIMEOUT)  # extend done -> RETRACT
    plc.wait_for("motorOn", True, timeout=STROKE_TIME + RESPONSE_TIMEOUT)  # retract done -> belt released
    stop_machine(plc)


# --- 4. The belt clock, alive for the whole run (it only reads motorOn) ---
@pytest.fixture(scope="session")
def belt(plc_session: Plc):
    """Start the shared belt clock (plant.BELT) and stop it at the end of the run."""
    BELT.start(plc_session)
    try:
        yield BELT
    finally:
        BELT.stop()


# --- 5. The simulated cylinder, alive for the whole run; the first clean-up happens here ---
@pytest.fixture(scope="session")
def cylinder(plc_session: Plc, belt: BeltClock):
    """Start the cylinder thread, clean up whatever an earlier run left in the PLC, stop the thread at the end."""
    model = Cylinder(plc_session)
    model.start()
    try:
        bring_to_known_state(plc_session, model, force_empty_fifo=True)  # an earlier run (or Unity) may have left colours behind
        finish_pending_push(plc_session)  # an earlier (manual or aborted) run may have left a push behind; FIFO is empty, so no BOX_MISSING
        yield model
    finally:
        model.stop()


# --- 6. Failure hook: pytest calls this after each phase of a test; we only note "the test body failed" ---
@pytest.hookimpl(wrapper=True)
def pytest_runtest_makereport(item, call):
    """Mark the test item when its body failed, so the `plc` fixture can clean up after it."""
    report = yield
    if report.when == "call" and report.failed:
        item.test_failed = True
    return report


# --- 7. The fixture tests ask for: known state before EVERY test, extra clean-up after a FAILED one ---
@pytest.fixture
def plc(request, plc_session: Plc, cylinder: Cylinder, belt: BeltClock):
    """Give each test the shared connection, starting from STOPPED with idle inputs, the rod home and an empty belt.

    After a failed test a push may still be remembered; it is run out here, so one failure does not
    make the following tests fail too (read the FIRST failure first).
    """
    cylinder.check_alive()
    belt.check_alive()
    bring_to_known_state(plc_session, cylinder)
    yield plc_session
    if getattr(request.node, "test_failed", False):
        bring_to_known_state(plc_session, cylinder, force_empty_fifo=True)  # PLC memory unknown after a failure
        finish_pending_push(plc_session)
