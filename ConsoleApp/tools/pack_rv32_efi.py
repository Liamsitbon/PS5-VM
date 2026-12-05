#!/usr/bin/env python3
"""Wrap an RV32 program linked at 0x80201000 as a fixed-base EFI application."""

import argparse
from pathlib import Path
import struct


def package(payload):
    base, entry, file_alignment, section_alignment = 0x80200000, 0x1000, 0x200, 0x1000
    raw_size = (len(payload) + file_alignment - 1) & -file_alignment
    image_size = entry + ((len(payload) + section_alignment - 1) & -section_alignment)
    result = bytearray(file_alignment + raw_size)
    result[:2] = b"MZ"
    pe = 0x80
    struct.pack_into("<I", result, 0x3C, pe)
    result[pe:pe + 4] = b"PE\0\0"
    optional_size = 0xE0
    struct.pack_into("<HHIIIHH", result, pe + 4, 0x5032, 1, 0, 0, 0, optional_size, 0x103)
    optional = pe + 24
    struct.pack_into("<HBBIIIIIIIII", result, optional, 0x10B, 0, 0, raw_size, 0, 0,
                     entry, entry, 0, base, section_alignment, file_alignment)
    struct.pack_into("<I", result, optional + 56, image_size)
    struct.pack_into("<I", result, optional + 60, file_alignment)
    struct.pack_into("<H", result, optional + 68, 10)
    struct.pack_into("<I", result, optional + 92, 16)
    struct.pack_into("<8sIIIIIIHHI", result, optional + optional_size, b".text\0\0\0",
                     len(payload), entry, raw_size, file_alignment, 0, 0, 0, 0, 0x60000020)
    result[file_alignment:file_alignment + len(payload)] = payload
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("input", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    try:
        with args.input.open("rb") as source:
            payload = source.read(1024 * 1024 + 1)
        if len(payload) < 4 or len(payload) > 1024 * 1024:
            raise ValueError("Expected 4 bytes through 1 MiB of RV32 machine code.")
        with args.output.open("xb") as destination:
            destination.write(package(payload))
    except (OSError, ValueError) as error:
        parser.exit(2, f"pack_rv32_efi: {error}\n")
    print(args.output)


if __name__ == "__main__":
    main()
