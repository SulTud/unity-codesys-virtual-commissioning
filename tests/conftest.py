"""Shared pytest setup (fixtures) for all PLC tests: connection, cylinder model, known state before every test.

pytest finds this file by its name and runs it around the tests; test files never import it.
A test only writes a parameter called `plc` (and `cylinder` if it needs the jam switch) and
pytest hands it a connected PLC in the known state, with the simulated cylinder running.
C# analogy: NUnit [OneTimeSetUp] (connection + cylinder for the run) + [SetUp] (known state before each test).

File map (each block below starts with a "--- N." comment):
  0. Imports
  1. plc_session: ONE connection for the whole run; at the end the machine is left stopped
  2. bring_to_known_state(): inputs idle, E-stop press + release, Reset, STOPPED, cylinder home (decisions 42, 46c)
  3. finish_pending_push(): completes a push left unfinished earlier (decision 34: it survives Reset)
  4. cylinder: the simulated pusher, running for the whole run; first clean-up at session start
  5. Failure hook: marks a failed test, so 6 can clean up after it
  6. plc: the fixture the tests ask for = known state before every test, clean-up after a failed one
"""

# --- 0. Imports ---
import time

import pytest

from plant import STROKE_TIME, Cylinder, start_machine, stop_machine
from plc import ESTOP, FAULT, POSITION_DELAY, RESPONSE_TIMEOUT, STOPPED, Plc, describe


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
def bring_to_known_state(plc: Plc, cylinder: Cylinder) -> None:
    """Inputs idle -> E-stop press + release -> Reset -> STOPPED; Reset a second time if a sorter fault was latched.

    If STOPPED is not reached, raise: pytest then reports the test as ERROR (it did not start), not as FAIL.
    """
    cylinder.jammed = False  # a jam left by a failed test must not leak into the next one
    plc.write_idle_inputs()  # buttons released, beam free, no colour
    plc.write("eStop", True)  # E-stop wins from every state (STOPPED, RUNNING, FAULT, ...); valve off
    plc.wait_for("state", ESTOP)
    plc.write("eStop", False)  # released: ESTOP now waits for Reset
    plc.pulse("resetButton")  # accepted Reset also clears the FIFO (decision 27b)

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


# --- 4. The simulated cylinder, alive for the whole run; the first clean-up happens here ---
@pytest.fixture(scope="session")
def cylinder(plc_session: Plc):
    """Start the cylinder thread, clean up whatever an earlier run left in the PLC, stop the thread at the end."""
    model = Cylinder(plc_session)
    model.start()
    try:
        bring_to_known_state(plc_session, model)
        finish_pending_push(plc_session)  # an earlier (manual or aborted) run may have left a push behind
        yield model
    finally:
        model.stop()


# --- 5. Failure hook: pytest calls this after each phase of a test; we only note "the test body failed" ---
@pytest.hookimpl(wrapper=True)
def pytest_runtest_makereport(item, call):
    """Mark the test item when its body failed, so the `plc` fixture can clean up after it."""
    report = yield
    if report.when == "call" and report.failed:
        item.test_failed = True
    return report


# --- 6. The fixture tests ask for: known state before EVERY test, extra clean-up after a FAILED one ---
@pytest.fixture
def plc(request, plc_session: Plc, cylinder: Cylinder):
    """Give each test the shared connection, starting from STOPPED with idle inputs and the rod home.

    After a failed test a push may still be remembered; it is run out here, so one failure does not
    make the following tests fail too (read the FIRST failure first).
    """
    cylinder.check_alive()
    bring_to_known_state(plc_session, cylinder)
    yield plc_session
    if getattr(request.node, "test_failed", False):
        bring_to_known_state(plc_session, cylinder)
        finish_pending_push(plc_session)
