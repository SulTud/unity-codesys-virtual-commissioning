"""Smoke test: connect to the CODESYS OPC UA server and read `state` once.

Run from the tests folder:  uv run python smoke_connect.py

First run: the server rejects us (our certificate is new) and puts it in
Quarantined. After it is moved to Trusted in CODESYS, the same run prints `state`.
"""

import asyncio
import hashlib
import json
import sys
from pathlib import Path

from asyncua import Client, ua
from asyncua.crypto.security_policies import SecurityPolicyAes256Sha256RsaPss

from make_cert import APP_URI, CERT_FILE, KEY_FILE  # one source for the client identity

# --- 1. Settings: same server address and node names as the Unity client (OpcUaMachineIO) ---
REPO_ROOT = Path(__file__).resolve().parent.parent
ENDPOINT = "opc.tcp://127.0.0.1:4840"  # 127.0.0.1, not localhost (decision 16)
NODE_PREFIX = "ns=4;s=|var|CODESYS Control Win V3 x64.Application.PLC_PRG."
CREDENTIALS_FILE = REPO_ROOT / "opcua-credentials.json"  # git-ignored, shared with Unity (decision 41)

# --- 2. Server certificate pinning (decision 41): the exact certificate we expect, never trust-on-first-use ---
SERVER_THUMBPRINT = "6DBB01726F320135B8BCC14B3E2F797D290AAC1C"  # checked 2026-10 in UaExpert/CODESYS
SERVER_CERT_DIR = REPO_ROOT / "pki/trusted/certs"  # Unity's trust store (git-ignored); found by thumbprint, so no PC name in code


def fail(message: str) -> None:
    """Print an error and stop with exit code 1."""
    print(f"STOPPED: {message}", file=sys.stderr)
    sys.exit(1)


def load_pinned_server_cert() -> bytes:
    """Find the server certificate by its thumbprint and refuse it unless the file content really has it.

    The file name only helps to find the candidate; the trusted fact is the SHA-1 of the bytes.
    """
    candidates = list(SERVER_CERT_DIR.glob(f"*[[]{SERVER_THUMBPRINT}[]].der"))  # name pattern "... [THUMBPRINT].der"
    if len(candidates) != 1:
        fail(f"expected exactly one server certificate with thumbprint {SERVER_THUMBPRINT} in {SERVER_CERT_DIR}, found {len(candidates)}")
    der = candidates[0].read_bytes()
    thumbprint = hashlib.sha1(der).hexdigest().upper()  # OPC UA thumbprint = SHA-1 of the DER bytes
    if thumbprint != SERVER_THUMBPRINT:  # a renamed or swapped file is caught here
        fail(f"server certificate thumbprint {thumbprint} is not the pinned {SERVER_THUMBPRINT}")
    return der


def load_credentials() -> tuple[str, str]:
    """Read user name and password from the ignored credentials file. The password is never printed."""
    if not CREDENTIALS_FILE.is_file():
        fail(f"credentials file not found: {CREDENTIALS_FILE}")
    data = json.loads(CREDENTIALS_FILE.read_text(encoding="utf-8"))
    return data["username"], data["password"]


async def main() -> None:
    """Connect with Sign & Encrypt + user login, read `state`, disconnect."""
    server_cert = load_pinned_server_cert()
    username, password = load_credentials()

    # --- 3. Connection settings: our identity, the pinned server, the user login ---
    client = Client(ENDPOINT)
    client.application_uri = APP_URI  # must match the URI inside our certificate
    client.set_user(username)
    client.set_password(password)
    await client.set_security(
        SecurityPolicyAes256Sha256RsaPss,
        certificate=str(CERT_FILE),
        private_key=str(KEY_FILE),
        server_certificate=server_cert,  # given explicitly = pinned (None would trust whatever the server sends)
        mode=ua.MessageSecurityMode.SignAndEncrypt,
    )

    # --- 4. Connect, read one signal, disconnect ("async with" closes the session even on errors) ---
    try:
        async with client:
            state = await client.get_node(NODE_PREFIX + "state").read_value()
            print(f"Connected (Aes256_Sha256_RsaPss, Sign & Encrypt). state = {state}  (0=STOPPED 1=STARTING 2=RUNNING 3=ESTOP 4=FAULT)")
    except Exception as error:  # first run: expected, the server does not trust our certificate yet
        print(f"Connection failed: {type(error).__name__}: {error}")
        print("If this is the first run: check CODESYS Security Screen > Devices > Quarantined for")
        print("'ConveyorTwin Python Tests' and compare its thumbprint before moving it to Trusted.")
        sys.exit(1)


if __name__ == "__main__":
    asyncio.run(main())
