#!/usr/bin/env python3
# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Exercise the native client sample against independently frozen, local fixtures."""

from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import tempfile

from oci_fixture import current_model_overlay
from run_native_suites import digest, native_host, verify_managed_proof, verify_process
from specification.native_receipt import RIDS, require_native_proof

ROOT = Path(__file__).resolve().parents[1]
FIXTURES = ROOT / "tests" / "Conformance" / "Sources" / "workingdrafts" / "federation" / "samples" / "oci"


def run(client: Path, *arguments: str, expected_exit: int = 0) -> bytes:
    result = subprocess.run(
        [str(client), *arguments], capture_output=True, timeout=60, check=False,
    )
    if result.returncode != expected_exit:
        raise RuntimeError(
            f"Client command {arguments[0]} exited {result.returncode}, expected {expected_exit}: "
            + result.stderr.decode("utf-8", errors="replace")[:2000]
        )
    if expected_exit != 0 and not result.stderr.strip():
        raise RuntimeError("A failed sample command omitted its diagnostic.")
    return result.stdout


def make_capture(directory: Path, layout: Path, selected: dict) -> Path:
    records: list[dict] = []
    documents: dict = {}
    visited: set[str] = set()

    def blob(descriptor: dict) -> bytes:
        digest = descriptor["digest"]
        algorithm, hexadecimal = digest.split(":", 1)
        if algorithm != "sha256" or len(hexadecimal) != 64 or any(c not in "0123456789abcdef" for c in hexadecimal):
            raise RuntimeError("The frozen fixture contains an invalid SHA-256 descriptor.")
        data = (layout / "blobs" / "sha256" / hexadecimal).read_bytes()
        if len(data) != descriptor["size"] or hashlib.sha256(data).hexdigest() != hexadecimal:
            raise RuntimeError("The independent OCI fixture no longer matches its descriptor.")
        return data

    def walk(descriptor: dict) -> None:
        if descriptor["digest"] in visited:
            return
        if len(visited) >= 1024:
            raise RuntimeError("The fixture exceeded the test driver's finite graph bound.")
        visited.add(descriptor["digest"])
        value = json.loads(blob(descriptor))
        if descriptor["mediaType"] == "application/vnd.oci.image.index.v1+json":
            for child in value["manifests"]:
                walk(child)
            return
        if descriptor["mediaType"] != "application/vnd.oci.image.manifest.v1+json":
            raise RuntimeError("Unexpected fixture graph role.")
        record = json.loads(blob(value["config"]))
        records.append(record)
        if record["kind"] == "version" and record["document"]["mode"] == "embedded":
            if len(value["layers"]) != 1:
                raise RuntimeError("An embedded fixture Version does not have exactly one Document layer.")
            content = blob(value["layers"][0])
            filename = f"document-{len(documents)}.bin"
            (directory / filename).write_bytes(content)
            entity = record["entity"]
            item = {"file": filename}
            if "contenttype" in entity:
                item["contenttype"] = entity["contenttype"]
            for name in ("base", "origin"):
                if name in record["document"]:
                    item[name] = record["document"][name]
            documents[entity["xid"]] = item

    walk({
        "digest": selected["digest"],
        "size": selected["size"],
        "mediaType": "application/vnd.oci.image.index.v1+json",
    })
    capture = directory / "capture.json"
    capture.write_text(json.dumps({"records": records, "documents": documents}), encoding="utf-8")
    return capture


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    parser.add_argument("--managed-control", type=Path)
    parser.add_argument("--rid", choices=sorted(RIDS), help="Expected native host RID; defaults to this host.")
    args = parser.parse_args()
    host = native_host()
    rid = args.rid or host
    if rid != host:
        parser.error("The requested RID does not match the native host.")
    client = args.client.resolve(strict=True)
    args.report.parent.mkdir(parents=True, exist_ok=True)
    args.report.write_text('{"status":"running","passed":0}\n', encoding="utf-8")
    client_sha256 = digest(client)
    control_path = args.managed_control.resolve(strict=True) if args.managed_control is not None else None
    control_sha256 = digest(control_path) if control_path is not None else None
    checks = []
    runtime = require_native_proof(json.loads(run(client, "runtime-info")))
    verify_process(runtime, rid, "net10.0")
    checks.append("actual-native-runtime")
    control_runtime = None
    if control_path is not None:
        control = subprocess.run(
            ["dotnet", str(control_path), "runtime-info"],
            capture_output=True, timeout=60, check=True,
        )
        control_runtime = json.loads(control.stdout)
        verify_managed_proof(control_runtime)
        verify_process(control_runtime, rid, "net10.0")
        checks.append("jit-negative-control")
    model = json.loads(run(client, "model", "cloudevents"))
    if set(model["groups"]) != {"endpoints", "messagegroups", "schemagroups"}:
        raise RuntimeError("The client did not compile the actual composite CloudEvents model.")
    checks.append("composite-model")

    with tempfile.TemporaryDirectory(prefix="xregistry-client-capture-") as temporary:
        verify_oci(client, Path(temporary), checks)

    if digest(client) != client_sha256 or (control_path is not None and digest(control_path) != control_sha256):
        raise RuntimeError("The native client or its managed control changed during verification.")
    args.report.write_text(json.dumps({
        "schemaVersion": 1, "status": "passed", "clientSha256": client_sha256,
        "managedControlSha256": control_sha256,
        "rid": rid, "runtime": runtime, "managedControlRuntime": control_runtime,
        "passed": len(checks), "failed": 0, "checks": checks,
        "scope": "Native sample local fixtures and producer preparation, not live remote publication.",
    }, indent=2) + "\n", encoding="utf-8")
    print(f"Verified {len(checks)} native client-sample checks.")
    return 0


def verify_oci(client: Path, directory: Path, checks: list[str]) -> None:
    overlay = current_model_overlay(FIXTURES)
    for source in (FIXTURES / "layout").rglob("*"):
        if not source.is_file():
            continue
        relative = source.relative_to(FIXTURES).as_posix()
        path, data = overlay[relative] if relative in overlay else (relative, source.read_bytes())
        target = directory / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
    expected = json.loads(overlay["expected.json"][1])
    layout = str(directory / "layout")
    for reference in ("offline", "linked"):
        actual = json.loads(run(client, "verify-oci-layout", layout, reference))
        selected = expected["roots"][reference]
        required = {
            "rootDigest": selected["digest"], "snapshotClass": selected["snapshot"],
            "objects": selected["objects"], "indexes": selected["indexes"],
            "manifests": selected["manifests"], "configs": selected["records"],
            "documents": selected["documents"],
        }
        if actual != required:
            raise RuntimeError("Full layout validation differs from the independent closure inventory.")
        checks.append(f"{reference}-exact-closure")

    for target, content in (
        ("/dirs/main/files/sample", b'{"type":"string"}\n'),
        ("/dirs/main/files/sample/versions/v2", b'{"type":"number"}\n'),
        ("/dirs/main/files/binary", bytes.fromhex("00017F80FF0D0A")),
        ("/dirs/main/files/empty", b""),
        ("/imports/shared/files/alias", b'{"type":"string"}\n'),
    ):
        actual = run(client, "read-oci-layout", layout, "offline", target, "--operation", "document")
        if actual != content:
            raise RuntimeError(f"The native client changed Document bytes at {target}.")
        checks.append(target)
    run(client, "read-oci-layout", layout, "offline", "/dirs/main/notes/info",
        "--operation", "document", expected_exit=1)
    checks.append("metadata-only-is-not-empty-document")
    run(client, "read-oci-layout", layout, "nonexistent", "/", expected_exit=1)
    checks.append("missing-reference-has-no-fallback")

    capture = make_capture(directory, Path(layout), expected["roots"]["offline"])
    result = json.loads(run(client, "verify-oci-capture", str(capture)))
    if result["configs"] != 25 or result["documents"] != 4 or result["snapshotClass"] != "offline-complete":
        raise RuntimeError("Producer input capture did not retain the independent records and Documents.")
    checks.append("verified-portable-capture")
    invalid = json.loads(capture.read_text(encoding="utf-8"))
    first = next(iter(invalid["documents"]))
    invalid["documents"][first]["file"] = "../outside.bin"
    capture.write_text(json.dumps(invalid), encoding="utf-8")
    run(client, "verify-oci-capture", str(capture), expected_exit=1)
    checks.append("capture-document-containment")


if __name__ == "__main__":
    raise SystemExit(main())
