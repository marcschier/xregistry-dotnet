#!/usr/bin/env python3
# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Generate Avro IDL identifier ranges from Unicode 15.0.0."""

from __future__ import annotations

import argparse
import hashlib
from pathlib import Path
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
OUTPUT = ROOT / "src" / "XRegistry.Validation" / "AvroIdlIdentifierData.g.cs"
SOURCE_URL = "https://www.unicode.org/Public/15.0.0/ucd/DerivedCoreProperties.txt"
SOURCE_SHA256 = "d367290bc0867e6b484c68370530bdd1a08b6b32404601b8c7accaf83e05628d"
EXPECTED = {"XID_Start": (666, 136322), "XID_Continue": (775, 139463)}


def parse_properties(source: bytes) -> dict[str, list[tuple[int, int]]]:
    if hashlib.sha256(source).hexdigest() != SOURCE_SHA256:
        raise ValueError("The Unicode property source does not match the pinned SHA-256.")
    properties: dict[str, list[tuple[int, int]]] = {name: [] for name in EXPECTED}
    for line in source.decode("utf-8").splitlines():
        declaration = line.partition("#")[0].strip()
        if ";" not in declaration:
            continue
        codepoints, name = (part.strip() for part in declaration.split(";", 1))
        if name not in properties:
            continue
        bounds = codepoints.split("..")
        first, last = int(bounds[0], 16), int(bounds[-1], 16)
        ranges = properties[name]
        if ranges and first <= ranges[-1][1] + 1:
            ranges[-1] = ranges[-1][0], max(ranges[-1][1], last)
        else:
            ranges.append((first, last))

    for name, ranges in properties.items():
        counts = len(ranges), sum(last - first + 1 for first, last in ranges)
        if counts != EXPECTED[name]:
            raise ValueError(f"{name} has unexpected range or character counts: {counts}.")
    return properties


def generate(properties: dict[str, list[tuple[int, int]]]) -> str:
    lines = [
        "// Copyright (c) 2026 xregistry-dotnet contributors.",
        "// SPDX-License-Identifier: MIT",
        "",
        "// Generated from Unicode 15.0.0 DerivedCoreProperties.txt.",
        "// Unicode property data: Copyright (c) 1991-2026 Unicode, Inc.",
        "// Licensed under Unicode-3.0; see Resources\\Unicode-LICENSE.txt.",
        "// Regenerate with eng\\generate_avro_idl_xid.py.",
        "",
        "namespace XRegistry.Validation;",
        "",
        "internal static class AvroIdlIdentifierData",
        "{",
    ]
    for name, property_name in (("Start", "XID_Start"), ("Continue", "XID_Continue")):
        lines.extend([f"    internal static ReadOnlySpan<int> {name} =>", "    ["])
        numbers = [number for pair in properties[property_name] for number in pair]
        for offset in range(0, len(numbers), 8):
            chunk = numbers[offset:offset + 8]
            lines.append("        " + ", ".join(f"0x{number:X}" for number in chunk) + ",")
        lines.extend(["    ];", ""])
    lines.extend(["}", ""])
    return "\n".join(lines)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--source", type=Path, help="Path to the pinned Unicode property file.")
    source.add_argument("--download", action="store_true", help="Download the pinned Unicode property file.")
    parser.add_argument("--check", action="store_true", help="Check the generated file without changing it.")
    args = parser.parse_args()
    if args.download:
        with urllib.request.urlopen(SOURCE_URL, timeout=30) as response:
            data = response.read()
    else:
        data = args.source.read_bytes()
    generated = generate(parse_properties(data))
    if args.check:
        if not OUTPUT.exists() or OUTPUT.read_text(encoding="utf-8") != generated:
            raise ValueError(f"{OUTPUT} is not the generated Unicode table.")
        print("Verified the Avro IDL Unicode 15.0.0 identifier table.")
    else:
        OUTPUT.write_text(generated, encoding="utf-8", newline="\n")
        print(f"Generated {OUTPUT}.")


if __name__ == "__main__":
    main()
