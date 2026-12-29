# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Replay the pinned W3C JSON-LD expansion suite from a local archive."""

import argparse
import hashlib
import io
import json
import os
from pathlib import Path, PurePosixPath
import subprocess
import sys
import tarfile
import tempfile


REVISION = "fd4f7eb41f679fb73a54923143c473c3a1d06093"
ARCHIVE_SHA256 = "899cef0444cc994b633c85422ebeba8eab4829024198a4cadeaef28adcf717e4"
ARCHIVE_URL = f"https://codeload.github.com/w3c/json-ld-api/tar.gz/{REVISION}"
ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "tests" / "XRegistry.JsonLd.VectorProbe" / "XRegistry.JsonLd.VectorProbe.csproj"
FRAMEWORKS = ("net8.0", "net10.0", "net11.0")


def extract_vectors(archive: bytes, root: Path) -> dict[str, str]:
    prefix = f"json-ld-api-{REVISION}/"
    hashes = {}
    with tarfile.open(fileobj=io.BytesIO(archive), mode="r:gz") as source:
        for member in source:
            if not member.isfile() or not member.name.startswith(prefix):
                continue
            name = member.name[len(prefix):]
            if not (name in {"LICENSE.md", "tests/expand-manifest.jsonld"} or name.startswith("tests/expand/")):
                continue
            parts = PurePosixPath(name).parts
            if any(part in {"..", "/"} or "\\" in part or ":" in part for part in parts) or name in hashes:
                raise ValueError(f"Invalid or duplicate fixture path: {name}")
            with source.extractfile(member) as fixture:
                content = fixture.read()
            destination = root.joinpath(*parts)
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_bytes(content)
            hashes[name] = hashlib.sha256(content).hexdigest()
    return hashes


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, epilog=f"Pinned archive: {ARCHIVE_URL}")
    parser.add_argument("--archive", required=True, type=Path)
    parser.add_argument("--work-root", required=True, type=Path)
    parser.add_argument("--native-probes", type=Path, nargs=len(FRAMEWORKS),
                        metavar=("NET8_EXE", "NET10_EXE", "NET11_EXE"),
                        help="Also run the locally published Native AOT probe for each framework and compare reports.")
    args = parser.parse_args()
    native_probes = dict(zip(FRAMEWORKS, (path.resolve() for path in args.native_probes), strict=True)) \
        if args.native_probes else {}
    if any(not path.is_file() for path in native_probes.values()):
        parser.error("Every native probe path must identify a file.")
    if native_probes:
        from run_native_suites import native_host, verify_managed_proof, verify_process
        from specification.native_receipt import ReceiptError, read_proof, verify_native_proof

        try:
            rid = native_host()
        except ValueError as error:
            parser.error(str(error))
    with args.archive.open("rb") as source:
        archive = source.read(16 * 1024 * 1024 + 1)
    if hashlib.sha256(archive).hexdigest() != ARCHIVE_SHA256:
        parser.error(f"Archive SHA-256 does not match the pinned revision {REVISION}.")
    root = Path(tempfile.mkdtemp(prefix="xregistry-jsonld-", dir=args.work_root.resolve()))
    hashes = extract_vectors(archive, root)
    (root / "fixture-sha256.json").write_text(json.dumps({
        "commit": REVISION, "archiveSha256": ARCHIVE_SHA256, "files": hashes
    }, indent=2), encoding="utf-8")
    print(f"Pinned expansion evidence: {root}", flush=True)
    environment = os.environ | dict.fromkeys(("TMP", "TEMP", "TMPDIR"), str(root))
    for framework in FRAMEWORKS:
        report = root / f"{framework}.jsonl"
        proof = root / f"{framework}-runtime.json"
        result = subprocess.run(
            ["dotnet", "run", "--project", str(PROJECT), "-c", "Release", "-f", framework, "--",
             str(root / "tests"), str(report), str(proof)],
            cwd=ROOT, env=environment, check=False,
        )
        if result.returncode:
            return result.returncode
        if framework in native_probes:
            native_report = root / f"{framework}-native.jsonl"
            native_proof = root / f"{framework}-native-runtime.json"
            try:
                managed, _, _ = read_proof(proof)
                verify_managed_proof(managed)
                verify_process(managed, rid, framework)
                subprocess.run([str(native_probes[framework]), str(root / "tests"), str(native_report),
                                str(native_proof)], cwd=ROOT, env=environment, check=True)
                runtime, _ = verify_native_proof(native_proof)
                verify_process(runtime, rid, framework)
                with native_report.open("rb") as native, report.open("rb") as control:
                    while True:
                        chunk = control.read(65536)
                        if chunk != native.read(65536):
                            raise ValueError("Native and managed vector reports differ.")
                        if not chunk:
                            break
            except (OSError, ValueError, ReceiptError, subprocess.CalledProcessError) as error:
                print(f"{framework}: {error}", file=sys.stderr)
                return 1
            print(f"{framework}: matching native and managed reports ({rid}); development evidence only.", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
