"""Conveyor basics, automated: TEST_PLAN.md Part A0 (A0.1-A0.7), Start / Stop / E-stop / Reset (IEC 60204-1).

Each test starts from the known state (STOPPED, inputs idle) that conftest.py prepares, so the
tests do not depend on each other (unlike the manual plan, where A0.6 continued from A0.5).
No box and no pusher are involved, so no plant simulation is needed here.

Run from the tests folder:  uv run pytest -v

File map (each block below starts with a "--- N." comment):
  0. Imports and timing of the start warning
  1. Helpers: start the machine, measure the start warning
  2. A0.1 start warning, then run
  3. A0.2 Stop while running
  4. A0.3 Stop dominates Start
  5. A0.4 Stop during the start warning
  6. A0.5 E-stop while running; Reset and Start refused while pushed in
  7. A0.6 release + Reset; Reset does not start; full warning again
  8. A0.7 E-stop during the start warning
"""

# --- 0. Imports and the timing the PLC promises ---
from plc import ESTOP, RESPONSE_TIMEOUT, RUNNING, STARTING, STOPPED, Plc

START_WARNING = 3.0  # s, yellow blinking before the motor starts (FB_Conveyor stateTimer)
WARNING_TOLERANCE = 0.3  # s, polling (50 ms) + OPC UA read time on both ends of the measurement
NO_CHANGE_TIME = 1.0  # s, how long "nothing happens" is watched after a refused command

ALL_OFF = {"motorOn": False, "redLamp": False, "yellowLamp": False, "greenLamp": False}


# --- 1. Helpers used by several tests ---
def start_and_measure_warning(plc: Plc) -> float:
    """Press Start, wait for STARTING then RUNNING; return how long the start warning lasted (s)."""
    plc.pulse("startButton")
    t_starting = plc.wait_for("state", STARTING)
    t_running = plc.wait_for("state", RUNNING, timeout=START_WARNING + RESPONSE_TIMEOUT)
    return t_running - t_starting


def start_machine(plc: Plc) -> None:
    """Bring the machine to RUNNING (precondition of several tests)."""
    start_and_measure_warning(plc)


# --- 2. A0.1 Start warning, then run ---
def test_a0_1_start_warning_then_run(plc: Plc) -> None:
    """Start -> STARTING (yellow blinks, motor off) for 3 s -> RUNNING (green, motor on)."""
    plc.pulse("startButton")
    t_starting = plc.wait_for("state", STARTING)

    # During the warning: motor and green stay off, yellow blinks (watched for 2 of the 3 s)
    samples = plc.record(["state", "motorOn", "greenLamp", "yellowLamp"], duration=2.0)
    assert all(s["state"] == STARTING for s in samples), "left STARTING before 2 s"
    assert not any(s["motorOn"] for s in samples), "motorOn TRUE during the start warning"
    assert not any(s["greenLamp"] for s in samples), "greenLamp TRUE during the start warning"
    yellow = [s["yellowLamp"] for s in samples]
    toggles = sum(1 for a, b in zip(yellow, yellow[1:]) if a != b)  # count changes TRUE<->FALSE
    assert toggles >= 2, f"yellowLamp should blink (~0.5 s), it changed only {toggles} times in 2 s"

    # After 3 s: RUNNING with green on, motor on, yellow off
    t_running = plc.wait_for("state", RUNNING, timeout=START_WARNING)
    warning = t_running - t_starting
    assert abs(warning - START_WARNING) <= WARNING_TOLERANCE, f"start warning lasted {warning:.2f} s"
    plc.check({"motorOn": True, "greenLamp": True, "yellowLamp": False, "redLamp": False})


# --- 3. A0.2 Stop while running ---
def test_a0_2_stop_while_running(plc: Plc) -> None:
    """RUNNING + Stop -> STOPPED, all lamps and the motor off."""
    start_machine(plc)
    plc.pulse("stopButton")
    plc.wait_for("state", STOPPED)
    plc.check(ALL_OFF)


# --- 4. A0.3 Stop dominates Start (decision 6) ---
def test_a0_3_stop_dominates_start(plc: Plc) -> None:
    """Start pressed while Stop is held does nothing, and releasing Stop does not start either (edge is gone)."""
    plc.write("stopButton", True)  # held
    plc.pulse("startButton")
    plc.stays({"state": STOPPED, "motorOn": False}, NO_CHANGE_TIME)

    plc.write("stopButton", False)  # released: Start acts on the edge only, the edge is in the past
    plc.stays({"state": STOPPED, "motorOn": False}, NO_CHANGE_TIME)


# --- 5. A0.4 Stop during the start warning ---
def test_a0_4_stop_during_start_warning(plc: Plc) -> None:
    """Stop within the 3 s warning -> STOPPED, and the motor never starts."""
    plc.pulse("startButton")
    plc.wait_for("state", STARTING)
    plc.check({"motorOn": False})
    plc.pulse("stopButton")
    plc.wait_for("state", STOPPED)
    # Watch past the moment the warning would have ended: it must not continue to RUNNING
    plc.stays({"state": STOPPED, **ALL_OFF}, START_WARNING + 0.5)


# --- 6. A0.5 E-stop while running; Reset and Start refused while the E-stop is pushed in ---
def test_a0_5_estop_while_running_reset_refused(plc: Plc) -> None:
    """E-stop -> ESTOP (red only, motor off); Reset and Start do nothing while the mushroom is pushed in."""
    start_machine(plc)
    plc.write("eStop", True)  # pushed in (latching, stays TRUE)
    plc.wait_for("state", ESTOP)
    plc.check({"redLamp": True, "yellowLamp": False, "greenLamp": False, "motorOn": False})

    plc.pulse("resetButton")
    plc.stays({"state": ESTOP, "motorOn": False}, NO_CHANGE_TIME)  # Reset refused: E-stop still pushed in

    plc.pulse("startButton")
    plc.stays({"state": ESTOP, "motorOn": False}, NO_CHANGE_TIME)  # Start refused in ESTOP


# --- 7. A0.6 Release + Reset; Reset does not start the machine; full warning again ---
def test_a0_6_release_reset_no_auto_start(plc: Plc) -> None:
    """Release -> red + steady yellow (waiting for Reset); Start ignored; Reset -> STOPPED; Start -> full 3 s warning."""
    start_machine(plc)  # same precondition as A0.5, prepared here so this test runs alone
    plc.write("eStop", True)
    plc.wait_for("state", ESTOP)

    plc.write("eStop", False)  # released
    plc.wait_for("yellowLamp", True)  # first let the PLC react (next cycle), only then check (race found 2026-11-22)
    plc.stays({"state": ESTOP, "redLamp": True, "yellowLamp": True}, NO_CHANGE_TIME)  # steady = no blinking

    plc.pulse("startButton")
    plc.stays({"state": ESTOP, "motorOn": False}, NO_CHANGE_TIME)  # Start without Reset is ignored

    plc.pulse("resetButton")
    plc.wait_for("state", STOPPED)
    plc.stays({"state": STOPPED, **ALL_OFF}, NO_CHANGE_TIME)  # Reset alone never starts the machine

    warning = start_and_measure_warning(plc)  # a separate Start: the full warning again, not a shortcut
    assert abs(warning - START_WARNING) <= WARNING_TOLERANCE, f"start warning after Reset lasted {warning:.2f} s"


# --- 8. A0.7 E-stop during the start warning ---
def test_a0_7_estop_during_start_warning(plc: Plc) -> None:
    """E-stop within the warning -> ESTOP, motor never on; release + Reset -> STOPPED."""
    plc.pulse("startButton")
    plc.wait_for("state", STARTING)
    plc.write("eStop", True)
    plc.wait_for("state", ESTOP)
    # Watch past the moment the warning would have ended: the motor must never start
    plc.stays({"state": ESTOP, "motorOn": False}, START_WARNING + 0.5)

    plc.write("eStop", False)
    plc.pulse("resetButton")
    plc.wait_for("state", STOPPED)
    plc.check(ALL_OFF)
