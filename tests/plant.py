"""The simulated world around the PLC for the tests: pusher cylinder, belt clock, boxes, operator (decisions 44, 49d).

During the tests Unity is NOT running (decision 40), so this file plays the plant:
  - the pneumatic cylinder reacts to `pusherExtend` by itself, in a background thread,
    exactly like Unity's PusherActuator (1 m stroke at 1 m/s, reed switches 5 mm from the ends);
  - the belt clock counts how long the belt has run (only while `motorOn`), in a second thread;
    a box seen by the colour sensor reaches the photo-eye ARRIVAL_TIME of belt running later,
    as on the real belt (the PLC checks this since decision 49: arrival window);
  - boxes are fed by the test steps (colour sensor edge, photo-eye beam blocked);
  - operator steps (Start, Stop) wait until the PLC confirms them.
Box positions in metres are NOT simulated (decision 49d, option B): that is Unity's job (TEST_PLAN Part B).

File map (each block below starts with a "--- N." comment):
  0. Imports
  1. Timing of the simulated plant
  2. class Cylinder: start/stop of the background thread, jam switch, health check
  3. Cylinder._run(): the loop that moves the rod and writes the reed switches
  4. class BeltClock: belt running time + the boxes between the colour sensor and the photo-eye
  5. BeltClock._run(): the loop that counts belt time while motorOn is TRUE
  6. Box steps: box_enters(), colour_pass(), colour_pass_belt_stopped(), box_reaches_eye(), beam_pass()
  7. Operator steps: start_machine(), stop_machine()
  8. Box outcome checks: pass_box_expect_pushed(), pass_box_expect_passed() (counter differences)
"""

# --- 0. Imports ---
import threading
import time
from collections import deque

from plc import ARRIVAL_TIME, POSITION_DELAY, RESPONSE_TIMEOUT, RUNNING, START_WARNING, STARTING, STOPPED, Plc

# --- 1. Timing of the simulated plant (real values of the Unity model) ---
COLOUR_TIME = 0.15  # s the colour sensor signal is held (only the edge matters to the PLC); short, so feeding 3 boxes at CLOSE_PITCH ends well before box 1 is due at the eye
BEAM_TIME = 0.6  # s a 0.3 m box blocks the photo-eye at 0.5 m/s; must stay < MAX_BLOCKED_TIME (1 s)
BOX_GAP = 0.25  # s of "no signal" between two edges written right after each other: must be > the PLC input filter (sensorFilterTime 100 ms, decision 48)

BOX_PITCH = 1.5  # s of belt running between two boxes (front to front) = 0.75 m: the normal test spacing
CLOSE_PITCH = 1.0  # s = 0.3 m box + 0.2 m gap: the tightest spacing that still sorts (measured 2026-11-12); 3 boxes fit between the sensors
LATE_LIMIT = 0.1  # s a box may reach the eye later than planned before the TEST (not the PLC) is declared too slow; half of arrivalTolerance

STROKE = 1.0  # m, Unity PusherActuator.stroke
SPEED = 1.0  # m/s, Unity PusherActuator.speed
SWITCH_TOLERANCE = 0.005  # m, a reed switch triggers this close to its end (Unity switchTolerance)
STROKE_TIME = STROKE / SPEED  # s for one full stroke (1 s)
TICK = 0.02  # s between two model updates (like Unity's FixedUpdate)

PUSH_TIMEOUT = POSITION_DELAY + 2 * STROKE_TIME + RESPONSE_TIMEOUT  # s from the beam edge until a push is complete
ARRIVAL_WAIT_MARGIN = 10.0  # s of real time a box may need beyond its belt time (pushes hold the belt ~2 s each)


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


# --- 4. class BeltClock: how far the belt has run, and which boxes are on their way to the eye ---
class BeltClock:
    """Belt running time in seconds (= distance / 0.5 m/s), counted only while `motorOn` is TRUE.

    Same idea as the PLC's belt odometer (decision 49): a box stamped at the colour sensor reaches
    the photo-eye when the clock shows stamp + ARRIVAL_TIME. During a Stop, an E-stop, a FAULT or
    a push (belt held) the clock stands still, so the boxes stand still too.
    Unity analogy: a stopwatch driven by Time.deltaTime with timeScale = 0 while the motor is off.
    Writes NO PLC signal; it only reads `motorOn`.
    """

    def __init__(self) -> None:
        """Prepare an empty belt; the thread starts in start(plc) (conftest does this once per run)."""
        self._plc: Plc | None = None
        self._time = 0.0  # s of belt running since the clock started
        self._lock = threading.Lock()  # _time is written by the thread and read by the test thread
        self._boxes: deque[float] = deque()  # stamps of the boxes between the sensors, oldest first
        self._last_stamp: float | None = None  # stamp of the last box fed (for the spacing of the next one)
        self.error: BaseException | None = None
        self._stop_event = threading.Event()
        self._thread = threading.Thread(target=self._run, name="BeltClock", daemon=True)

    def start(self, plc: Plc) -> None:
        """Start counting; motorOn is read through this connection."""
        self._plc = plc
        self._thread.start()

    def stop(self) -> None:
        """Ask the loop to end and wait for it (at most 2 s)."""
        self._stop_event.set()
        self._thread.join(timeout=2)

    def check_alive(self) -> None:
        """Raise if the thread died: without the clock no box would ever reach the eye."""
        if self.error is not None:
            raise RuntimeError(f"belt clock crashed: {type(self.error).__name__}: {self.error}") from self.error
        if not self._thread.is_alive():
            raise RuntimeError("belt clock is not running")

    def now(self) -> float:
        """Belt running time so far (s)."""
        with self._lock:
            return self._time

    def forget_boxes(self) -> None:
        """Empty the belt (known state before each test: no box between the sensors)."""
        self._boxes.clear()
        self._last_stamp = None

    def add_box(self) -> float:
        """A box passes the colour sensor now: remember its stamp (oldest first) and return it."""
        stamp = self.now()
        self._boxes.append(stamp)
        self._last_stamp = stamp
        return stamp

    def remove_oldest(self) -> float:
        """The oldest box leaves the belt between the sensors (operator takes it off); return its stamp."""
        return self._boxes.popleft()

    def has_boxes(self) -> bool:
        """True if a box seen by the colour sensor is still on its way to the eye."""
        return bool(self._boxes)

    def last_stamp(self) -> float | None:
        """Stamp of the last box fed, or None if no box was fed since the known state."""
        return self._last_stamp

    def wait_until(self, belt_time: float, what: str) -> None:
        """Block until the clock shows `belt_time`; fail with the motor state if the belt does not get there."""
        deadline = time.monotonic() + max(0.0, belt_time - self.now()) + ARRIVAL_WAIT_MARGIN
        while self.now() < belt_time:
            self.check_alive()
            if time.monotonic() >= deadline:
                raise AssertionError(
                    f"{what}: belt clock stuck at {self.now():.2f} s, needed {belt_time:.2f} s "
                    f"(motorOn = {self._plc.read('motorOn') if self._plc else '?'})"
                )
            time.sleep(TICK / 2)

    # --- 5. The loop: add the time of every tick in which the motor was on ---
    def _run(self) -> None:
        """Every TICK: read motorOn; if it was TRUE at the previous reading, the belt ran for that interval."""
        try:
            last_time = time.monotonic()
            last_running = False
            while not self._stop_event.is_set():
                running = self._plc.read("motorOn")
                now = time.monotonic()
                if last_running:  # the belt ran from the previous reading until now
                    with self._lock:
                        self._time += now - last_time
                last_time = now
                last_running = running
                self._stop_event.wait(TICK)
        except BaseException as error:  # keep it for check_alive()
            self.error = error


BELT = BeltClock()  # one belt per test run; conftest starts it, the box steps below use it


# --- 6. Box steps: what one box does to the two sensors ---
def box_enters(pitch: float = BOX_PITCH) -> float:
    """Wait until the belt has moved `pitch` since the previous box, then register a new box; return its stamp.

    Keeps the boxes apart as on a real belt. Only waits while the belt runs, so call it with the machine RUNNING.
    """
    last = BELT.last_stamp()
    if last is not None:
        BELT.wait_until(last + pitch, "spacing before the next box")
    return BELT.add_box()


def colour_pass(plc: Plc, colour: int, pitch: float = BOX_PITCH) -> float:
    """A box passes the colour sensor (`pitch` behind the previous one): colourCode = colour for COLOUR_TIME, then 0.

    Returns the box's belt stamp; it reaches the eye at stamp + ARRIVAL_TIME (box_reaches_eye).
    """
    stamp = box_enters(pitch)
    plc.write("colourCode", colour)
    time.sleep(COLOUR_TIME)
    plc.write("colourCode", 0)
    return stamp


def colour_pass_belt_stopped(plc: Plc, colour: int) -> None:
    """TEST SHORTCUT, only for FIFO capacity tests (F3, F5): a colour edge while the belt stands.

    A real box cannot pass a sensor on a stopped belt. Harmless here: the PLC's window counter does not
    grow while the belt stands, so these boxes are neither early nor late until the belt runs.
    """
    if plc.read("motorOn"):
        raise RuntimeError("colour_pass_belt_stopped() used while the belt runs: use colour_pass()")
    BELT.add_box()
    plc.write("colourCode", colour)
    time.sleep(COLOUR_TIME)
    plc.write("colourCode", 0)
    time.sleep(BOX_GAP)  # the next edge follows at once: keep the signals apart for the PLC input filter


def box_reaches_eye(plc: Plc) -> None:
    """Wait until the oldest tracked box reaches the photo-eye (stamp + ARRIVAL_TIME of belt running).

    If no box is tracked, the next box is one the colour sensor never saw (unknown): it can come at any time.
    Fails if the test arrives more than LATE_LIMIT late: that would be a test timing problem, not a PLC result.
    """
    if not BELT.has_boxes():
        return
    due = BELT.remove_oldest() + ARRIVAL_TIME
    BELT.wait_until(due, "box on its way to the photo-eye")
    late = BELT.now() - due
    if late > LATE_LIMIT:
        raise RuntimeError(
            f"TEST TOO SLOW: the box reaches the eye {late:.2f} s late (limit {LATE_LIMIT} s); "
            f"the PLC would see a late box. Fix the test timing, this is not a PLC result."
        )


def beam_pass(plc: Plc) -> None:
    """The next box travels to the photo-eye and passes it: beam blocked for BEAM_TIME, then free.

    The PLC decides at the rising edge. Returns right after the box has left the beam (~0.6 s);
    a red box reaches the plate 0.65 s after the edge, so the push is about to start.
    Tests that time the push write photoEye themselves (after box_reaches_eye).
    """
    box_reaches_eye(plc)
    plc.write("photoEye", True)
    time.sleep(BEAM_TIME)
    plc.write("photoEye", False)


# --- 7. Operator steps: press a button and wait until the PLC confirms it ---
def start_machine(plc: Plc) -> float:
    """Press Start, wait through the 3 s warning until RUNNING; return the moment RUNNING was seen."""
    plc.pulse("startButton")
    plc.wait_for("state", STARTING)
    return plc.wait_for("state", RUNNING, timeout=START_WARNING + RESPONSE_TIMEOUT)


def stop_machine(plc: Plc) -> None:
    """Press Stop and wait until STOPPED."""
    plc.pulse("stopButton")
    plc.wait_for("state", STOPPED)


# --- 8. Box outcome checks: one box passes the photo-eye, the counters say what the PLC decided ---
def pass_box_expect_pushed(plc: Plc) -> None:
    """The next box passes the eye and must be rejected: countPushed +1, countPassed unchanged, belt running again."""
    before = plc.snapshot("countPassed", "countPushed")
    beam_pass(plc)
    plc.wait_for("countPushed", before["countPushed"] + 1, timeout=PUSH_TIMEOUT)  # counted when the rod is home
    plc.wait_for("motorOn", True)  # hold released after the push
    plc.check({"countPassed": before["countPassed"]})  # it was not also counted as passed


def pass_box_expect_passed(plc: Plc) -> None:
    """The next box passes the eye and must go on to the end bin: countPassed +1, no push, countPushed unchanged."""
    before = plc.snapshot("countPassed", "countPushed")
    beam_pass(plc)  # returns ~0.6 s after the edge
    plc.wait_for("countPassed", before["countPassed"] + 1)  # counted at the eye decision; a push decision never counts here
    plc.check({"pusherExtend": False, "countPushed": before["countPushed"]})
