"""Smoke test: connect to the CODESYS OPC UA server and read `state` once.

Run from the tests folder:  uv run python smoke_connect.py

First run: the server rejects us (our certificate is new) and puts it in
Quarantined. After it is moved to Trusted in CODESYS, the same run prints `state`.
It uses the same settings and loaders as the real tests (plc.py), but the plain
async client and no pytest, so a connection problem shows up here in isolation.

File map (each block below starts with a "--- N." comment):
  0. Imports: settings + loaders from plc.py, identity from make_cert.py (one source each)
  1. fail(): stop the script with a clear message
  2. main(): load certificate + credentials (2a), security settings (2b), connect and read `state` (2c)
  3. Entry point: start the async main()
"""

# --- 0. Imports: standard library + asyncua; shared settings and loaders come from plc.py ---
import asyncio
import sys

from asyncua import Client, ua
from asyncua.crypto.security_policies import SecurityPolicyAes256Sha256RsaPss

from make_cert import APP_URI, CERT_FILE, KEY_FILE  # one source for the client identity
from plc import ENDPOINT, NODE_PREFIX, PlcSetupError, load_credentials, load_pinned_server_cert


# --- 1. fail(): print the reason and stop ---
def fail(message: str) -> None:
    """Print an error and stop with exit code 1."""
    print(f"STOPPED: {message}", file=sys.stderr)
    sys.exit(1)


# --- 2. main(): load (2a), build the secure client (2b), connect and read `state` (2c) ---
async def main() -> None:
    """Connect with Sign & Encrypt + user login, read `state`, disconnect."""
    # --- 2a. Pinned server certificate + credentials; a missing file stops here with a clear reason ---
    try:
        server_cert = load_pinned_server_cert()
        username, password = load_credentials()
    except PlcSetupError as error:
        fail(str(error))

    # --- 2b. Connection settings: our identity, the pinned server, the user login ---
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

    # --- 2c. Connect, read one signal, disconnect ("async with" closes the session even on errors) ---
    try:
        async with client:
            state = await client.get_node(NODE_PREFIX + "state").read_value()
            print(f"Connected (Aes256_Sha256_RsaPss, Sign & Encrypt). state = {state}  (0=STOPPED 1=STARTING 2=RUNNING 3=ESTOP 4=FAULT)")
    except Exception as error:  # first run: expected, the server does not trust our certificate yet
        print(f"Connection failed: {type(error).__name__}: {error}")
        print("If this is the first run: check CODESYS Security Screen > Devices > Quarantined for")
        print("'ConveyorTwin Python Tests' and compare its thumbprint before moving it to Trusted.")
        sys.exit(1)


# --- 3. Entry point (like C# Main()): run the async main() until it finishes ---
if __name__ == "__main__":
    asyncio.run(main())
