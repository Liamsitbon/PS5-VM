#!/usr/bin/env python3
"""Create a private TLS identity for one PS5 VM installation."""

import argparse
from pathlib import Path
import secrets
import shutil
import subprocess
import tempfile


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path, help="New output directory.")
    args = parser.parse_args()
    password = secrets.token_hex(24)
    directory = args.directory.resolve()
    directory.mkdir(mode=0o700)
    try:
        with tempfile.TemporaryDirectory() as temp:
            key = Path(temp) / "key.pem"
            cert = directory / "client-trust.pem"
            subprocess.run([
                "openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes",
                "-subj", "/CN=PS5 VM Remote", "-days", "365",
                "-keyout", key, "-out", cert,
            ], check=True, capture_output=True)
            # Legacy PBE/MAC formats keep the container importable by Unity's Mono runtime.
            subprocess.run([
                "openssl", "pkcs12", "-export", "-in", cert, "-inkey", key,
                "-keypbe", "PBE-SHA1-3DES", "-certpbe", "PBE-SHA1-3DES", "-macalg", "sha1",
                "-out", directory / "remote.pfx", "-passout", "stdin",
            ], input=(password + "\n").encode("ascii"), check=True, capture_output=True)
        secret_path = directory / "remote-password.txt"
        secret_path.write_text(password + "\n", encoding="ascii")
        for name in (secret_path, directory / "remote.pfx"):
            name.chmod(0o600)
    except (OSError, subprocess.CalledProcessError) as error:
        shutil.rmtree(directory)
        reason = error.stderr.decode(errors="replace").strip() if getattr(error, "stderr", None) else str(error)
        parser.exit(2, f"prepare_remote: {reason}\n")
    print(directory)


if __name__ == "__main__":
    main()
