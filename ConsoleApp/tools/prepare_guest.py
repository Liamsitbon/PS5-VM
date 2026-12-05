#!/usr/bin/env python3
"""Place the pinned demonstration Linux image in the Unity app's guest folder."""

import argparse
import hashlib
import io
from pathlib import Path
import urllib.request
import zipfile

URL = (
    "https://raw.githubusercontent.com/cnlohr/mini-rv32ima-images/"
    "7da8c6e486b7d510426b5c2283cd338abcf04eb7/images/linux-6.8-rc1-rv32nommu-cnl-1.zip"
)
SHA256 = "f6fa72e17ee810dfa42daec6d3836e427cadac3693069daa9a52d00055e4c056"
ROOT = Path(__file__).resolve().parent.parent
DEFAULT = ROOT / "Assets" / "StreamingAssets" / "PS5VM"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--directory", type=Path, default=DEFAULT)
    parser.add_argument("--archive", type=Path, help="Use an already downloaded copy of the pinned archive.")
    args = parser.parse_args()
    destination = args.directory / "Linux 6.8 RV32.bin"
    try:
        if destination.exists():
            raise ValueError(f"Guest already exists: {destination}")
        if args.archive:
            with args.archive.open("rb") as source:
                data = source.read(4 * 1024 * 1024)
        else:
            with urllib.request.urlopen(URL, timeout=30) as source:
                data = source.read(4 * 1024 * 1024)
        if hashlib.sha256(data).hexdigest() != SHA256:
            raise ValueError("Guest archive SHA-256 differs from the pinned release.")

        args.directory.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            image = archive.read("Image")
        with destination.open("xb") as output:
            output.write(image)
    except (OSError, ValueError, zipfile.BadZipFile) as error:
        parser.exit(2, f"prepare_guest: {error}\n")
    print(destination)


if __name__ == "__main__":
    main()
