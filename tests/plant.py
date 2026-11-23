"""The simulated world around the PLC for the tests: pusher cylinder, boxes, operator (decision 44, option A).

During the tests Unity is NOT running (decision 40), so this file plays the plant:
  - the pneumatic cylinder reacts to `pusherExtend` by itself, in a background thread,
    exactly like Unity's PusherActuator (1 m stroke at 1 m/s, reed switches 5 mm from the ends);
  - boxes are fed by the test steps (colour sensor edge, photo-eye beam blocked);
  - operator steps (Start, Stop) wait until the PLC confirms them.
Physics and box positions are NOT simulated: that is Unity's job (TEST_PLAN Part B).

File map (each block below starts with a "--- N." comment):
  0. Imports
  1. Timing of the simulated plant
  2. class Cylinder: start/stop of the background thread, jam switch, health check
  3. Cylinder._run(): the loop that moves the rod and writes the reed switches
  4. Box steps: colour_pass(), beam_pass()
  5. Operator steps: start_machine(), stop_machine()
  6. Box outcome checks: pass_box_expect_pushed(), pass_box_expect_passed() (counter differences)
"""

# --- 0. Imports ---
import threading
import time

from plc import POSITION_DELAY, RESPONSE_TIMEOUT, RUNNING, START_WARNING, STARTING, STOPPED, Plc

# --- 1. Timing of the simulated plant (real values of the Unity model) ---
COLOUR_TIME = 0.3  # s the colour sensor sees a box (only the edge matters to the PLC)
BEAM_TIME = 0.6  # s a 0.3 m box blocks the photo-eye at 0.5 m/s; must stay < MAX_BLOCKED_TIME (1 s)
BOX_GAP = 0.25  # s of "no box" after a box: must be > the PLC input filter (sensorFilterTime 100 ms, decision 48), else two boxes merge into one; real line >= ~0.4 s (20 cm)

STROKE = 1.0  # m, Unity PusherActuator.stroke
SPEED = 1.0  # m/s, Unity PusherActuator.speed
SWITCH_TOLERANCE = 0.005  # m, a reed switch triggers this close to its end (Unity switchTolerance)
STROKE_TIME = STROKE / SPEED  # s for one full stroke (1 s)
TICK = 0.02  # s between two cylinder updates (like Unity's FixedUpdate)

PUSH_TIMEOUT = POSITION_DELAY + 2 * STROKE_TIME + RESPONSE_TIMEOUT  # s from the beam edge until a push is complete


# --- 2. class Cylinder: the pusher, alive in its own thread while the tests run ---
class Cylinder:
    """Pneumatic pusher model. Owns `pusherExtended` / `pusherRetracted`: nobody else writes them.

    `jammed = True` freezes the rod where it is (something blocks it): the reed switch it is
    heading for never comes. Used for "the PLC waits for the switch, not for time" (A2) and the
    jam scenarios of the fault milestone (M2).
    """

    def __init__(self, plc: Plc) -> None:
        """Prepare the model with the rod at home (retracted); the thread starts in start()."""
        self._plc = plc
        self.jammed = False  # set by tests; read by the thread (a bool assignment is atomic in Python)
        self.error: BaseException | None = None  # an exception inside the thread is kept here, not lost
        self._travel = 0.0  # m, 0 = retracted, STROKE = extended (same variable as in Unity)
        self._stop_event = threading.Event()
        self._thread = threading.Thread(target=self._run, name="Cylinder", daemon=True)

    def start(self) -> None:
        """Start the background loop; it writes both reed switches at once (like Unity on connect)."""
        self._thread.start()

    def stop(self) -> None:
        """Ask the loop to end and wait for it (at most 2 s)."""
        self._stop_event.set()
        self._thread.join(timeout=2)

    def check_alive(self) -> None:
        """Raise if the thread died (e.g. connection lost): without the cylinder every push test would hang."""
        if self.error is not None:
            raise RuntimeError(f"cylinder model crashed: {type(self.error).__name__}: {self.error}") from self.error
        if not self._thread.is_alive():
            raise RuntimeError("cylinder model is not running")

    # --- 3. The loop: valve command -> rod moves at constant speed -> reed switches written on change ---
    def _run(self) -> None:
        """Every TICK: read `pusherExtend`, move the rod toward that end, write a reed switch when it changes."""
        try:
            last_time = time.monotonic()
            last_extended: bool | None = None  # None = never written, so the first tick writes both
            last_retracted: bool | None = None
            while not self._stop_event.is_set():
                now = time.monotonic()
                dt = now - last_time  # real elapsed time, so a slow tick does not slow the rod down
                last_time = now

                target = STROKE if self._plc.read("pusherExtend") else 0.0  # valve on = extend, off = spring retracts
                if not self.jammed:
                    step = SPEED * dt
                    if self._travel < target:
                        self._travel = min(target, self._travel + step)
                    else:
                        self._travel = max(target, self._travel - step)

                extended = self._travel >= STROKE - SWITCH_TOLERANCE
                retracted = self._travel <= SWITCH_TOLERANCE
                if extended != last_extended:  # write only on change, like Unity (no traffic every tick)
                    self._plc.write("pusherExtended", extended)
                    last_extended = extended
                if retracted != last_retracted:
                    self._plc.write("pusherRetracted", retracted)
                    last_retracted = retracted

                self._stop_event.wait(TICK)  # sleeps TICK, but wakes at once when stop() is called
        except BaseException as error:  # keep it for check_alive(); a thread cannot raise into the test
            self.error = error


# --- 4. Box steps: what one box does to the two sensors ---
def colour_pass(plc: Plc, colour: int) -> None:
    """A box passes the colour sensor: colourCode = colour for COLOUR_TIME, then 0 (the PLC queues it in the FIFO)."""
    plc.write("colourCode", colour)
    time.sleep(COLOUR_TIME)
    plc.write("colourCode", 0)
    time.sleep(BOX_GAP)  # a gap before the next box, otherwise there is no new edge


def beam_pass(plc: Plc) -> None:
    """A box passes the photo-eye: beam blocked for BEAM_TIME, then free. The PLC decides at the rising edge.

    Returns after the box has left the beam (~0.7 s); a red box reaches the plate 0.65 s after the
    edge, so the push has usually started by then. Tests that time the push write photoEye themselves.
    """
    plc.write("photoEye", True)
    time.sleep(BEAM_TIME)
    plc.write("photoEye", False)
    time.sleep(BOX_GAP)


# --- 5. Operator steps: press a button and wait until the PLC confirms it ---
def start_machine(plc: Plc) -> float:
    """Press Start, wait through the 3 s warning until RUNNING; return the moment RUNNING was seen."""
    plc.pulse("startButton")
    plc.wait_for("state", STARTING)
    return plc.wait_for("state", RUNNING, timeout=START_WARNING + RESPONSE_TIMEOUT)


def stop_machine(plc: Plc) -> None:
    """Press Stop and wait until STOPPED."""
    plc.pulse("stopButton")
    plc.wait_for("state", STOPPED)


# --- 6. Box outcome checks: one box passes the photo-eye, the counters say what the PLC decided ---
def pass_box_expect_pushed(plc: Plc) -> None:
    """A box passes the eye and must be rejected: countPushed +1, countPassed unchanged, belt running again."""
    before = plc.snapshot("countPassed", "countPushed")
    beam_pass(plc)
    plc.wait_for("countPushed", before["countPushed"] + 1, timeout=PUSH_TIMEOUT)  # counted when the rod is home
    plc.wait_for("motorOn", True)  # hold released after the push
    plc.check({"countPassed": before["countPassed"]})  # it was not also counted as passed


def pass_box_expect_passed(plc: Plc) -> None:
    """A box passes the eye and must go on to the end bin: countPassed +1, no push, countPushed unchanged."""
    before = plc.snapshot("countPassed", "countPushed")
    beam_pass(plc)  # returns ~0.7 s after the edge; a (wrong) push would have started at 0.65 s
    plc.wait_for("countPassed", before["countPassed"] + 1)  # counted at the eye decision
    plc.check({"pusherExtend": False, "countPushed": before["countPushed"]})
