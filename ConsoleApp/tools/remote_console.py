#!/usr/bin/env python3
"""View or send text to the in-app PS5 VM serial console over authenticated TLS."""

import argparse
import base64
from contextlib import contextmanager
import getpass
from pathlib import Path
import socket
import ssl
import sys
import time


KEYS = ("up", "down", "left", "right", "enter", "escape", "tab", "backspace")


def read_line(stream):
    response = stream.readline(128)
    if not response.endswith(b"\n"):
        raise OSError("Console disconnected or returned an invalid response.")
    return response[:-1]


@contextmanager
def connect(host, port, trust, code):
    tls_settings = ssl.create_default_context(cafile=str(trust))
    tls_settings.minimum_version = ssl.TLSVersion.TLSv1_2
    # The per-console trust file and exact leaf pin identify the console across DHCP changes.
    tls_settings.check_hostname = False
    expected = ssl.PEM_cert_to_DER_cert(trust.read_text(encoding="ascii"))
    with socket.create_connection((host, port), timeout=6) as raw:
        with tls_settings.wrap_socket(raw, server_hostname=host) as tls:
            if tls.getpeercert(binary_form=True) != expected:
                raise OSError("The server certificate differs from the paired console.")
            with tls.makefile("rb") as stream:
                tls.sendall(code.strip().upper().encode("ascii") + b"\n")
                if read_line(stream) != b"OK":
                    raise OSError("The console rejected the pairing code.")
                yield tls, stream


def view(tls, stream):
    tls.sendall(b"VIEW\n")
    mode, size = read_line(stream).split(b" ", 1)
    length = int(size)
    if mode not in (b"VIEW", b"CONTROL") or not 0 <= length <= 65536:
        raise OSError("Invalid preview response.")
    data = stream.read(length)
    if len(data) != length:
        raise OSError("Console disconnected while sending a preview.")
    return mode, data.decode("utf-8")


def send(tls, stream, command):
    payload = b"\x03" if command == ":interrupt" else command.encode("ascii") + b"\r"
    if len(payload) > 512:
        raise ValueError("A command can contain up to 511 ASCII characters.")
    tls.sendall(b"INPUT " + base64.b64encode(payload) + b"\n")
    return read_line(stream) == b"OK"


def send_key(tls, stream, key):
    if key not in KEYS:
        raise ValueError("Unknown guest key.")
    tls.sendall(b"KEY " + key.upper().encode("ascii") + b"\n")
    return read_line(stream) == b"OK"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host")
    parser.add_argument("--port", type=int, default=48290)
    parser.add_argument("--trust", type=Path, required=True, help="Console's client-trust.pem file.")
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--watch", action="store_true", help="Follow the guest screen until Ctrl+C.")
    modes.add_argument("--interactive", action="store_true", help="Send an input line at a time.")
    modes.add_argument("--send", help="Send a line and print the latest preview.")
    modes.add_argument("--key", choices=KEYS, help="Send one guest key. Arrow keys apply to EFI.")
    args = parser.parse_args()

    try:
        code = getpass.getpass("PS5 VM pairing code: ")
        if args.interactive:
            while True:
                with connect(args.host, args.port, args.trust, code) as (tls, stream):
                    print(view(tls, stream)[1], flush=True)
                line = input("Guest input (:left, :enter, :interrupt, :quit)> ")
                if line == ":quit":
                    break
                with connect(args.host, args.port, args.trust, code) as (tls, stream):
                    accepted = (send_key(tls, stream, line[1:]) if line.startswith(":") and line[1:] in KEYS
                                else send(tls, stream, line))
                    if not accepted:
                        print("Input denied. Check the remote input setting and guest type.", file=sys.stderr)
                time.sleep(0.3)
            return 0

        with connect(args.host, args.port, args.trust, code) as (tls, stream):
            if args.key is not None or args.send is not None:
                accepted = send_key(tls, stream, args.key) if args.key else send(tls, stream, args.send)
                if not accepted:
                    raise OSError("Input was denied. Check the remote input setting and guest type.")
                time.sleep(0.5)
            if args.watch:
                previous = None
                while True:
                    mode, snapshot = view(tls, stream)
                    if (mode, snapshot) != previous:
                        if sys.stdout.isatty():
                            print("\x1b[2J\x1b[H", end="")
                        print(snapshot, flush=True)
                        previous = mode, snapshot
                    time.sleep(0.45)
            else:
                print(view(tls, stream)[1])
    except (EOFError, KeyboardInterrupt):
        return 0
    except (OSError, ValueError) as error:
        parser.exit(2, f"remote_console: {error}\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
