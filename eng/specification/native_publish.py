# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Check retained Native AOT publish diagnostics."""

import argparse
import hashlib
import re
import sys
from pathlib import Path


def verify_log(path: Path, limit: int) -> str:
    with path.open("rb") as stream:
        contents = stream.read(limit + 1)
    if len(contents) > limit:
        raise ValueError(f"The native publish log exceeds its byte limit: {path}")
    text = contents.decode("utf-8-sig", errors="replace")
    flags = re.IGNORECASE | re.ASCII
    if re.search(r"\b(?:warning|error)\s+IL[0-9]+", text, flags):
        raise ValueError(f"The native publication emitted IL diagnostics: {path}")
    if re.search(r"\b(?:warning|error)\s+LNK[0-9]+|(?:^|[/\\\s])"
                 r"(?:ld(?:\.(?:bfd|gold|lld))?|lld-link)(?:\.exe)?\s*:\s*(?:warning|error):", text, flags):
        raise ValueError(f"The native publication emitted linker diagnostics: {path}")
    if not re.search(r"^[ \t]*Generating native code[ \t]*\r?$", text, re.MULTILINE):
        raise ValueError(f"ILC execution was not established: {path}")
    return hashlib.sha256(contents).hexdigest()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", type=Path)
    args = parser.parse_args()
    try:
        print(verify_log(args.log, 16 * 1024 * 1024))
    except (OSError, ValueError) as error:
        print(f"Native publish verification error: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
