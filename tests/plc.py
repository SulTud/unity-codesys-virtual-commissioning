"""Test-side access to the PLC over OPC UA: connect, read, write, wait (decision 40).

Plays the role OpcUaMachineIO plays in Unity: tests talk to the PLC only through
this one class, and only through the 17 external PLC_PRG signals (black-box).

Uses asyncua's synchronous wrapper (asyncua.sync), so tests read top to bottom
like normal code, without async/await.

File map (each block below starts with a "--- N." comment):
  0. Imports
  1. Connection settings: server address, node name prefix, credentials file
  2. Server certificate pinning: the one server certificate we accept
  3. Signals: the black-box contract with the PLC (names, idle values, state/colour/fault values)
  4. Timing: PLC parameters the tests rely on + test-side timing
  5. Loaders: pinned server certificate + credentials (also used by smoke_connect.py)
  6. class Plc: connect and close
  7. Plc: read, snapshot, write, pulse (one action, no waiting)
  8. Plc: wait_for, stays, record (checks over time, always "within N s")
"""

# --- 0. Imports: standard library + asyncua (sync wrapper); identity paths come from make_cert.py ---
import hashlib
import json
import time
from pathlib import Path
from typing import Any

from asyncua import ua
from asyncua.crypto.security_policies import SecurityPolicyAes256Sha256RsaPss
from asyncua.sync import Client

from make_cert import APP_URI, CERT_FILE, KEY_FILE  # one source for the client identity

# --- 1. Connection settings: same server address and node names as the Unity client (OpcUaMachineIO) ---
REPO_ROOT = Path(__file__).resolve().parent.parent
ENDPOINT = "opc.tcp://127.0.0.1:4840"  # 127.0.0.1, not localhost (decision 16)
NODE_PREFIX = "ns=4;s=|var|CODESYS Control Win V3 x64.Application.PLC_PRG."
CREDENTIALS_FILE = REPO_ROOT / "opcua-credentials.json"  # git-ignored, shared with Unity (decision 41)

# --- 2. Server certificate pinning (decision 41): the exact certificate we expect, never trust-on-first-use ---
SERVER_THUMBPRINT = "6DBB01726F320135B8BCC14B3E2F797D290AAC1C"  # checked 2026-10 in UaExpert/CODESYS
SERVER_CERT_DIR = REPO_ROOT / "pki/trusted/certs"  # Unity's trust store (git-ignored); found by thumbprint, so no PC name in code

# --- 3. Signals: exactly the external PLC_PRG signals Unity uses (decision 40); nothing internal ---
WRITABLE = {  # inputs the plant (Unity, or these tests) writes
    "startButton", "stopButton", "eStop", "resetButton",
    "photoEye", "colourCode", "pusherExtended", "pusherRetracted",
}
READ_ONLY = {  # outputs the PLC writes; the tests only read them (Symbol Configuration: Read)
    "motorOn", "redLamp", "yellowLamp", "greenLamp", "state",
    "pusherExtend", "countPassed", "countPushed", "faultCode",
}
IDLE_INPUTS = {  # "nothing happening" on the plant side: buttons released, no box
    "startButton": False,
    "stopButton": False,
    "eStop": False,  # released
    "resetButton": False,
    "photoEye": False,  # beam free
    "colourCode": 0,  # no box under the colour sensor
    # pusherExtended / pusherRetracted are NOT here: plant.Cylinder owns them (one writer per signal)
}

STOPPED, STARTING, RUNNING, ESTOP, FAULT = 0, 1, 2, 3, 4  # E_ConveyorState values in the PLC
STATE_NAMES = {STOPPED: "STOPPED", STARTING: "STARTING", RUNNING: "RUNNING", ESTOP: "ESTOP", FAULT: "FAULT"}

RED, GREEN = 1, 2  # E_Colour values written to colourCode (0 = no box)

NO_FAULT, SPACING, BOX_TOO_LONG, FIFO_OVERFLOW = 0, 1, 2, 3  # E_FaultCode values read from faultCode
EXTEND_TIMEOUT, RETRACT_TIMEOUT = 4, 5  # E_FaultCode jam codes (decision 46): a stroke took longer than maxStrokeTime
BOX_MISSING = 6  # E_FaultCode (decision 49a): a box seen by the colour sensor never reached the photo-eye in time
FAULT_NAMES = {
    NO_FAULT: "NONE",
    SPACING: "SPACING",
    BOX_TOO_LONG: "BOX_TOO_LONG",
    FIFO_OVERFLOW: "FIFO_OVERFLOW",
    EXTEND_TIMEOUT: "EXTEND_TIMEOUT",
    RETRACT_TIMEOUT: "RETRACT_TIMEOUT",
    BOX_MISSING: "BOX_MISSING",
}

# --- 4. Timing: PLC parameters the tests rely on (defaults after a download) + test-side timing ---
START_WARNING = 3.0  # s, FB_Conveyor: yellow blinking before the motor starts
POSITION_DELAY = 0.65  # s, FB_Sorter positionDelay: beam edge -> box at the pusher plate (belt running time)
MAX_BLOCKED_TIME = 1.0  # s, FB_Sorter maxBlockedTime: beam blocked longer -> FAULT BOX_TOO_LONG
MAX_STROKE_TIME = 2.0  # s, FB_Sorter maxStrokeTime: one stroke (extend or retract) longer -> FAULT EXTEND/RETRACT_TIMEOUT
ARRIVAL_TIME = 2.3  # s, FB_Sorter arrivalTime: belt running time colour sensor -> photo-eye (1.15 m at 0.5 m/s, measured 2026-11-24)
ARRIVAL_TOLERANCE = 0.2  # s, FB_Sorter arrivalTolerance (decision 49c): a box may arrive this much early or late

PULSE_TIME = 0.2  # how long a button is "held": many PLC cycles (MainTask 20 ms), so the PLC surely sees the edge
POLL_PERIOD = 0.05  # how often wait_for / stays / record read the PLC
RESPONSE_TIMEOUT = 1.0  # max time for a reaction that should be immediate (OPC UA + PLC cycle measured ~0.1-0.2 s)


class PlcSetupError(RuntimeError):
    """A precondition for talking to the PLC is missing (file, certificate). Not a PLC bug."""


# --- 5. Loaders: pinned server certificate + credentials (shared with smoke_connect.py) ---
def load_pinned_server_cert() -> bytes:
    """Find the server certificate by its thumbprint and refuse it unless the file content really has it.

    The file name only helps to find the candidate; the trusted fact is the SHA-1 of the bytes.
    """
    candidates = list(SERVER_CERT_DIR.glob(f"*[[]{SERVER_THUMBPRINT}[]].der"))  # name pattern "... [THUMBPRINT].der"
    if len(candidates) != 1:
        raise PlcSetupError(
            f"expected exactly one server certificate with thumbprint {SERVER_THUMBPRINT} "
            f"in {SERVER_CERT_DIR}, found {len(candidates)}"
        )
    der = candidates[0].read_bytes()
    thumbprint = hashlib.sha1(der).hexdigest().upper()  # OPC UA thumbprint = SHA-1 of the DER bytes
    if thumbprint != SERVER_THUMBPRINT:  # a renamed or swapped file is caught here
        raise PlcSetupError(f"server certificate thumbprint {thumbprint} is not the pinned {SERVER_THUMBPRINT}")
    return der


def load_credentials() -> tuple[str, str]:
    """Read user name and password from the ignored credentials file. The password is never printed."""
    if not CREDENTIALS_FILE.is_file():
        raise PlcSetupError(f"credentials file not found: {CREDENTIALS_FILE}")
    data = json.loads(CREDENTIALS_FILE.read_text(encoding="utf-8"))
    return data["username"], data["password"]


def describe(name: str, value: Any) -> str:
    """Readable value for failure messages: `state` and `faultCode` show their names (2 -> 'RUNNING (2)')."""
    if name == "state" and value in STATE_NAMES:
        return f"{STATE_NAMES[value]} ({value})"
    if name == "faultCode" and value in FAULT_NAMES:
        return f"{FAULT_NAMES[value]} ({value})"
    return repr(value)


# --- 6. class Plc: one secure OPC UA session to the PLC ---
class Plc:
    """The tests' only door to the PLC: 17 signals, read/write/wait. Like IMachineIO in Unity."""

    def __init__(self) -> None:
        """Connect with the same security as smoke_connect.py; fail loudly if anything is missing."""
        server_cert = load_pinned_server_cert()
        username, password = load_credentials()

        self._client = Client(ENDPOINT)  # starts a background thread that runs asyncua's async code
        self._client.application_uri = APP_URI  # must match the URI inside our certificate
        self._client.set_user(username)
        self._client.set_password(password)
        self._client.set_security(
            SecurityPolicyAes256Sha256RsaPss,
            certificate=str(CERT_FILE),
            private_key=str(KEY_FILE),
            server_certificate=server_cert,  # given explicitly = pinned (None would trust whatever the server sends)
            mode=ua.MessageSecurityMode.SignAndEncrypt,
        )
        try:
            self._client.connect()
        except Exception:
            self._client.disconnect()  # also stops the background thread, so pytest does not hang
            raise

        self._nodes = {name: self._client.get_node(NODE_PREFIX + name) for name in WRITABLE | READ_ONLY}
        # The PLC rejects a write with the wrong OPC UA type (e.g. colourCode is INT = Int16, not Int64),
        # so the type of every input is asked once from the server instead of being guessed.
        self._write_types = {name: self._nodes[name].read_data_type_as_variant_type() for name in WRITABLE}

    def close(self) -> None:
        """Close the session and stop the background thread."""
        self._client.disconnect()

    # --- 7. One action, no waiting: read, snapshot, write, pulse ---
    def read(self, name: str) -> Any:
        """Read one signal now."""
        return self._node(name).read_value()

    def snapshot(self, *names: str) -> dict[str, Any]:
        """Read several signals in ONE request, so all values come from the same moment."""
        values = self._client.read_values([self._node(n) for n in names])
        return dict(zip(names, values))

    def write(self, name: str, value: Any) -> None:
        """Write one plant input. Outputs are refused here, before anything is sent (decision 40)."""
        if name not in WRITABLE:
            raise ValueError(f"'{name}' is not a plant input; the tests may not write it (decision 40)")
        self._nodes[name].write_value(value, self._write_types[name])

    def write_idle_inputs(self) -> None:
        """Put the buttons and sensors to their idle value (released, no box); the reed switches belong to plant.Cylinder."""
        for name, value in IDLE_INPUTS.items():
            self.write(name, value)

    def pulse(self, name: str) -> None:
        """Press and release a button: TRUE, hold PULSE_TIME, FALSE. The PLC reacts to the rising edge."""
        self.write(name, True)
        time.sleep(PULSE_TIME)
        self.write(name, False)

    # --- 8. Checks over time: wait_for, stays, check, record ---
    def wait_for(self, name: str, expected: Any, timeout: float = RESPONSE_TIMEOUT) -> float:
        """Wait until `name` == expected; return the moment it was seen (time.monotonic()).

        Fails with the last seen value if it does not happen within `timeout` seconds.
        """
        deadline = time.monotonic() + timeout
        while True:
            value = self.read(name)
            now = time.monotonic()
            if value == expected:
                return now
            if now >= deadline:
                raise AssertionError(
                    f"{name}: expected {describe(name, expected)} within {timeout:.1f} s, "
                    f"last seen {describe(name, value)}"
                )
            time.sleep(POLL_PERIOD)

    def stays(self, expected: dict[str, Any], duration: float) -> None:
        """Check that every signal in `expected` keeps its value for the whole `duration` (e.g. 'motorOn never TRUE').

        Fails at the first wrong reading and says when it happened.
        """
        start = time.monotonic()
        while True:
            values = self.snapshot(*expected)
            wrong = [n for n, v in values.items() if v != expected[n]]
            if wrong:
                details = ", ".join(
                    f"{n} = {describe(n, values[n])} (expected {describe(n, expected[n])})" for n in wrong
                )
                raise AssertionError(f"after {time.monotonic() - start:.2f} s of {duration:.1f} s: {details}")
            if time.monotonic() - start >= duration:
                return
            time.sleep(POLL_PERIOD)

    def check(self, expected: dict[str, Any]) -> None:
        """Check the values right now (one snapshot); same failure message as stays()."""
        self.stays(expected, 0)

    def record(self, names: list[str], duration: float) -> list[dict[str, Any]]:
        """Sample signals every POLL_PERIOD for `duration` seconds; for patterns like a blinking lamp."""
        samples = []
        end = time.monotonic() + duration
        while time.monotonic() < end:
            samples.append(self.snapshot(*names))
            time.sleep(POLL_PERIOD)
        return samples

    def _node(self, name: str):
        """Return the node of a known signal; an unknown name (typo, internal variable) stops at once."""
        if name not in self._nodes:
            raise ValueError(f"'{name}' is not one of the 17 external PLC signals (decision 40)")
        return self._nodes[name]
