"""Shared pytest setup (fixtures) for all PLC tests: one connection + a known state before every test.

pytest finds this file by its name and runs it around the tests; test files never import it.
A test only writes a parameter called `plc` and pytest hands it a connected, known-state Plc.
C# analogy: NUnit [OneTimeSetUp] (one connection for the run) + [SetUp] (known state before each test).

File map (each block below starts with a "--- N." comment):
  0. Imports
  1. plc_session: ONE connection for the whole run; at the end the machine is left stopped
  2. bring_to_known_state(): inputs idle, E-stop press + release, Reset, check STOPPED (decision 42)
  3. plc: the fixture the tests ask for = plc_session + known state before every test

Limit until plant.py exists: a push left unfinished by an earlier run (decision 34: it survives
Reset) is invisible while STOPPED (black-box). The conveyor tests would then see the belt held
(motorOn FALSE in RUNNING, pusherExtend TRUE). Fix for now: CODESYS Online > Reset Warm once.
"""

# --- 0. Imports ---
import pytest

from plc import ESTOP, FAULT, STOPPED, Plc, describe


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
def bring_to_known_state(plc: Plc) -> None:
    """Inputs idle -> E-stop press + release -> Reset -> STOPPED; Reset a second time if a sorter fault was latched.

    If STOPPED is not reached, raise: pytest then reports the test as ERROR (it did not start), not as FAIL.
    """
    plc.write_idle_inputs()  # buttons released, beam free, cylinder home
    plc.write("eStop", True)  # E-stop wins from every state (STOPPED, RUNNING, FAULT, ...)
    plc.wait_for("state", ESTOP)
    plc.write("eStop", False)  # released: ESTOP now waits for Reset
    plc.pulse("resetButton")  # accepted Reset also clears the FIFO (decision 27b)

    if plc.read("state") == FAULT:  # a latched sorter fault comes back after the E-stop Reset (decision 35)
        plc.pulse("resetButton")  # its own Reset; accepted because the beam is free (photoEye FALSE)

    try:
        plc.wait_for("state", STOPPED)
    except AssertionError:
        state = plc.read("state")
        raise RuntimeError(
            f"known state not reached: state = {describe('state', state)} after E-stop + Reset; test not started"
        ) from None


# --- 3. The fixture tests ask for: the shared connection, brought to the known state before EVERY test ---
@pytest.fixture
def plc(plc_session: Plc) -> Plc:
    """Give each test the shared connection, starting from STOPPED with idle inputs."""
    bring_to_known_state(plc_session)
    return plc_session
