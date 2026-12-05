#!/usr/bin/env python3
"""Copy a legacy PC installer ISO and create a matching blank raw disk image."""

import argparse
from pathlib import Path
import shutil


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("iso", type=Path)
    parser.add_argument("directory", type=Path, help="New folder on a writable drive.")
    parser.add_argument("--gib", type=int, default=8)
    args = parser.parse_args()
    if not 1 <= args.gib <= 128:
        parser.error("--gib must be between 1 and 128.")
    if not args.iso.is_file() or args.iso.suffix.lower() != ".iso":
        parser.error("Supply a readable legacy PC installer ISO.")

    try:
        args.directory.mkdir()
    except OSError as error:
        parser.exit(2, f"prepare_pc_guest: {error}\n")
    try:
        installer = args.directory / args.iso.name
        shutil.copyfile(args.iso, installer)
        with installer.with_suffix(".img").open("xb") as disk:
            disk.truncate(args.gib * 1024 ** 3)
    except (OSError, KeyboardInterrupt) as error:
        shutil.rmtree(args.directory)
        parser.exit(130 if isinstance(error, KeyboardInterrupt) else 2, f"prepare_pc_guest: {error}\n")
    print(installer)


if __name__ == "__main__":
    main()
