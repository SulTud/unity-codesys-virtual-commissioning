"""Create the OPC UA client certificate for the Python tests, ONCE (decision 41).

Run from the tests folder:  uv run python make_cert.py

It refuses to run if a certificate already exists (decision 43): the client
identity must never change silently, because CODESYS only trusts the exact
certificate that was moved from Quarantined to Trusted.
File map (each block below starts with a "--- N." comment):
  0. Imports: Python standard library + asyncua's certificate generator
  1. Settings: file paths and the identity written into the certificate
  2. fail(): stop the script with a clear message
  3. check_files_are_ignored(): ask git that the secret files will never be committed
  4. check_no_existing_certificate(): refuse to overwrite an existing identity
  5. create_certificate(): make key + certificate, write both files
  6. print_summary(): show the thumbprint to compare in CODESYS
  7. Main: the order in which 3 -> 4 -> 5 -> 3 -> 6 run
"""

# --- 0. Imports: standard library (paths, git call, host name) + crypto libraries ---
import socket
import subprocess
import sys
from pathlib import Path

from asyncua.crypto.cert_gen import (
    dump_private_key_as_pem,
    generate_private_key,
    generate_self_signed_app_certificate,
)
from cryptography import x509
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.serialization import Encoding
from cryptography.x509.oid import ExtendedKeyUsageOID

# --- 1. Settings: where the files go and which identity the certificate carries ---
TESTS_DIR = Path(__file__).resolve().parent
PKI_DIR = TESTS_DIR / "pki"  # git-ignored by the **/pki/ rule
KEY_FILE = PKI_DIR / "client_key.pem"  # private key: secret, never leaves this PC
CERT_FILE = PKI_DIR / "client_cert.der"  # certificate: public part, shown to the server

HOST_NAME = socket.gethostname()  # same naming scheme as tools/CertGen (Unity client)
APP_NAME = "ConveyorTwin Python Tests"  # CN: what CODESYS shows in its certificate list
APP_URI = f"urn:{HOST_NAME}:ConveyorTwin:PythonTests"  # the client must use this exact URI later
VALID_DAYS = 365  # same lifetime as the Unity client certificate


# --- 2. fail(): print the reason and stop; used by every check below ---
def fail(message: str) -> None:
    """Print an error and stop with exit code 1, so nothing is half done."""
    print(f"STOPPED: {message}", file=sys.stderr)
    sys.exit(1)


# --- 3. Security check: both secret files must be ignored by git, otherwise stop (fail closed) ---
def check_files_are_ignored() -> None:
    """Security check: refuse to write secrets to a path that git would commit.

    Asks git itself (`git check-ignore`) instead of trusting our own reading of
    .gitignore. Any answer other than "ignored" stops the script (fail closed).
    """
    for path in (KEY_FILE, CERT_FILE):
        result = subprocess.run(
            ["git", "check-ignore", "--quiet", str(path)],
            cwd=TESTS_DIR,
            capture_output=True,
        )
        if result.returncode != 0:  # 0 = ignored, 1 = NOT ignored, 128 = git error
            fail(f"git does not ignore {path} (exit code {result.returncode}). Nothing was written.")


# --- 4. Overwrite guard: if a key or certificate already exists, stop and change nothing ---
def check_no_existing_certificate() -> None:
    """Decision 43: never overwrite an existing identity.

    A new certificate is only made when the user deletes the old files on purpose.
    """
    existing = [p for p in (KEY_FILE, CERT_FILE) if p.exists()]
    if existing:
        names = ", ".join(p.name for p in existing)
        fail(
            f"already exists: {names} in {PKI_DIR}. Nothing was changed.\n"
            "To make a NEW identity on purpose: delete BOTH files, run this again, "
            "and trust the new certificate in CODESYS (remove the old one there)."
        )


# --- 5. Create: private key -> self-signed certificate -> write client_key.pem + client_cert.der ---
def create_certificate() -> x509.Certificate:
    """Generate the key pair and the self-signed client certificate, write both files.

    The cryptography is done by asyncua's own generator (RSA 2048, SHA-256);
    this function only chooses the identity and writes the files.
    """
    private_key = generate_private_key()  # RSA 2048
    certificate = generate_self_signed_app_certificate(
        private_key,
        APP_NAME,  # CN
        {"organizationName": "ConveyorTwin"},  # O, same as the Unity client
        [x509.UniformResourceIdentifier(APP_URI), x509.DNSName(HOST_NAME)],  # OPC UA requires the URI here
        [ExtendedKeyUsageOID.CLIENT_AUTH],  # this certificate may only act as a client
        days=VALID_DAYS,
    )

    PKI_DIR.mkdir(exist_ok=True)
    # "xb" = create a NEW file only; raises if it appeared in the meantime (second guard against overwriting)
    with open(KEY_FILE, "xb") as f:
        f.write(dump_private_key_as_pem(private_key))  # PEM, unencrypted: protected by being local + ignored
    with open(CERT_FILE, "xb") as f:
        f.write(certificate.public_bytes(Encoding.DER))  # DER: the binary format asyncua loads
    return certificate


# --- 6. Summary: print subject, URI, expiry and thumbprint for the CODESYS comparison ---
def print_summary(certificate: x509.Certificate) -> None:
    """Print what the user must compare in CODESYS before trusting the certificate."""
    thumbprint = certificate.fingerprint(hashes.SHA1()).hex().upper()  # OPC UA "thumbprint" = SHA-1 of the DER bytes
    print("Certificate created.")
    print(f"  Subject:    {certificate.subject.rfc4514_string()}")
    print(f"  URI:        {APP_URI}")
    print(f"  Valid to:   {certificate.not_valid_after_utc:%Y-%m-%d %H:%M} UTC")
    print(f"  Thumbprint: {thumbprint}")
    print("Next: connect once (it will be rejected), then in CODESYS Security Screen > Devices > Quarantined")
    print("compare this thumbprint before moving the certificate to Trusted.")


# --- 7. Main (like C# Main()): checks first, then create, then check again, then show the thumbprint ---
if __name__ == "__main__":
    check_files_are_ignored()  # security check 1 (before creating)
    check_no_existing_certificate()
    cert = create_certificate()
    check_files_are_ignored()  # security check 2 (after creating): the real files must still be ignored
    print_summary(cert)
