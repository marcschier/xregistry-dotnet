# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

import hashlib
import re
import sys
from pathlib import Path


def main() -> None:
    directory = Path(sys.argv[1])
    output = Path(sys.argv[2])
    source = Path(__file__).with_name("requirements-webrtc-peer.lock")
    expected = {"aiohttp", "av", "cryptography", "google-crc32c"}
    lock = source.read_text(encoding="utf-8").replace("\\\n", "")
    prefixes = {
        match[1]: match[0]
        for match in re.finditer(r"(?m)^([a-z0-9-]+)==[^\s]+", lock)
        if match[1] in expected
    }
    if prefixes.keys() != expected:
        raise SystemExit("The approved WebRTC lock does not contain all four source-built packages.")
    pins: dict[str, str] = {}
    for wheel in sorted(directory.glob("*.whl")):
        match = re.fullmatch(
            r"(aiohttp|av|cryptography|google_crc32c)-([0-9.]+)-"
            r"(py3-none-any|cp313-cp313-win_arm64|cp3(?:9|10|11|12|13)-abi3-win_arm64)\.whl",
            wheel.name,
        )
        if match is None:
            raise SystemExit(f"Unexpected WebRTC fixture wheel: {wheel.name}")
        package, version, tag = match.groups()
        package = package.replace("_", "-")
        requirement = f"{package}=={version}"
        if (requirement != prefixes[package] or package in pins
                or (package in {"av", "cryptography"}) != tag.endswith("win_arm64")):
            raise SystemExit(f"Wrong version, architecture or duplicate WebRTC fixture wheel: {wheel.name}")
        with wheel.open("rb") as stream:
            pins[package] = requirement + " --hash=sha256:" + hashlib.file_digest(stream, "sha256").hexdigest()

    if pins.keys() != expected:
        raise SystemExit("Expected one wheel for each of the four source-built WebRTC packages.")
    lines = (pins.get(line.partition("==")[0], line) for line in lock.splitlines())
    with output.open("x", encoding="utf-8", newline="\n") as stream:
        stream.write("\n".join(lines) + "\n")


if __name__ == "__main__":
    main()
