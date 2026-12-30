# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Check retained principal sample reports and build logs against one committed checkout."""

import argparse
from pathlib import Path
import subprocess
import sys

from run_native_suites import ROOT, manage, native_publish, native_receipt, require, require_retained_digest
from run_native_suites import source_inventory, verify_managed_proof, verify_process, write_new_matrix_report


MAX_NATIVE_BINARY_BYTES = 128 * 1024 * 1024
MAX_MANAGED_CONTROL_BYTES = 32 * 1024 * 1024
RUNTIME_CHECKS = {"actual-native-runtime", "jit-negative-control"}
SAMPLES = {
    "client": ("qualification.json", "clientSha256", RUNTIME_CHECKS | {
        "composite-model", "offline-exact-closure", "linked-exact-closure",
        "/dirs/main/files/sample", "/dirs/main/files/sample/versions/v2",
        "/dirs/main/files/binary", "/dirs/main/files/empty", "/imports/shared/files/alias",
        "metadata-only-is-not-empty-document", "missing-reference-has-no-fallback",
        "verified-portable-capture", "capture-document-containment",
    }),
    "file-server": ("evidence.json", "serverSha256", RUNTIME_CHECKS | {
        "trusted-root-and-version", "all-domain-default-model", "catalog-preset-rejects-invalid-publication",
        "catalog-base-description-without-resolution", "both-discovery-locations",
        "custom-model-administration", "exact-binary-creation", "metadata-update-preserves-document",
        "capability-administration-and-shortself", "present-empty-document", "nested-request-rollback",
        "document-view-export", "protected-storage-health", "killed-process-restart", "offline-backup-and-restore",
        "isolated-draft-models-and-wot-profile-restart",
    }),
    "bridge": ("*/evidence.json", "nativeHostSha256", {
        "explicit-capability-inlining", "metadata-only-view", "exact-document-bytes",
        "aggregate-rejects-mutation", "missing-registry", "core-document-view",
    }),
}


def read_pe_header(path: Path, limit: int) -> tuple[int, int, bytes, bool]:
    with path.open("rb") as stream:
        header = stream.read(64)
        require(len(header) == 64 and header.startswith(b"MZ"), "Expected a PE sample artifact.")
        offset = int.from_bytes(header[60:64], "little")
        require(64 <= offset <= limit - 24, "Invalid PE header offset in sample artifact.")
        stream.seek(offset)
        pe = stream.read(24)
        require(len(pe) == 24 and pe[:4] == b"PE\0\0", "Invalid PE signature in sample artifact.")
        optional_length = int.from_bytes(pe[20:22], "little")
        require(offset + 24 + optional_length <= limit, "PE optional header exceeds the artifact limit.")
        optional = stream.read(optional_length)
    magic = optional[:2]
    directory_offset = {b"\x0b\x01": 96, b"\x0b\x02": 112}.get(magic, 0)
    require(len(optional) == optional_length and 0 < directory_offset <= len(optional),
            "The sample artifact has an invalid PE optional header.")
    directories = int.from_bytes(optional[directory_offset - 4:directory_offset], "little")
    require(directories <= (len(optional) - directory_offset) // 8,
            "The sample artifact has truncated PE data directories.")
    clr_offset = directory_offset + 14 * 8
    has_clr = directories > 14 and any(optional[clr_offset:clr_offset + 8])
    return int.from_bytes(pe[4:6], "little"), int.from_bytes(pe[22:24], "little"), magic, has_clr


def check_native_executable_rid(path: Path, rid: str) -> None:
    platform, architecture = rid.split("-")
    if platform == "win":
        machine, characteristics, magic, has_clr = read_pe_header(path, MAX_NATIVE_BINARY_BYTES)
        require(machine == {"x64": 0x8664, "arm64": 0xAA64}[architecture] and magic == b"\x0b\x02",
                f"The sample executable header does not match {rid}.")
        require(not has_clr, "The native sample executable contains a CLR header.")
        require(characteristics & 0x2002 == 0x0002, "The native sample PE is not an executable image.")
    else:
        with path.open("rb") as stream:
            header = stream.read(64)
        expected = {"x64": 62, "arm64": 183}[architecture]
        require(len(header) == 64 and header.startswith(b"\x7fELF\x02\x01\x01")
                and int.from_bytes(header[18:20], "little") == expected,
                f"The sample executable header does not match {rid}.")
        require(int.from_bytes(header[16:18], "little") in (2, 3) and any(header[24:32]),
                "The native sample ELF has no executable entry point.")


def verify_sample(run: Path, sample: str, rid: str, source: dict) -> dict:
    report_pattern, binary_key, expected = SAMPLES[sample]
    reports = list(run.glob(report_pattern))
    require(len(reports) == 1, f"Expected exactly one {sample} report in {run}.")
    report_path = manage.contained(run, reports[0].relative_to(run).as_posix())
    log_path = manage.contained(run, "sample-run.log")
    identity_path = manage.contained(run, "committed-source.json")
    identity_bytes = manage.read_json_bytes(identity_path)
    identity = manage.parse_json_bytes(identity_bytes)
    require(isinstance(identity, dict)
            and set(identity) == {"commit", "sha256", "sampleReportSha256", "sampleRunLogSha256"}
            and identity["commit"] == source["commit"] and identity["sha256"] == source["sha256"],
            f"The {sample} source record does not match the verified checkout.")
    report_bytes = manage.read_json_bytes(report_path)
    require(manage.sha256(report_bytes) == identity["sampleReportSha256"],
            f"The {sample} report differs from the retained report hash.")
    require(native_publish.verify_log(log_path, manage.MAX_JSON_BYTES) == identity["sampleRunLogSha256"],
            f"The {sample} run log differs from the retained log hash.")

    report = manage.parse_json_bytes(report_bytes)
    require(isinstance(report, dict) and type(report.get("schemaVersion")) is int
            and report["schemaVersion"] == 1 and report.get("status") == "passed",
            f"The {sample} report does not record a passing run.")
    count = len(expected)
    checks = report.get("httpChecks" if sample == "bridge" else "checks")
    require(isinstance(checks, list) and len(checks) == count
            and all(isinstance(check, str) for check in checks) and set(checks) == expected,
            f"The {sample} report has incomplete fixture results.")
    if sample == "bridge":
        require(report.get("runtimeIdentifier") == rid and type(report.get("passedHttpCases")) is int
                and report["passedHttpCases"] == count, "The bridge report has an unexpected RID or case count.")
        managed_key = "managedHostSha256"
        native = native_receipt.require_native_proof(report.get("nativeRuntime"))
        managed = report.get("jitNegativeControl")
        verify_managed_proof(managed)
        require(native.get("dynamicCodeSupported") is False and native.get("dynamicCodeCompiled") is False,
                "The bridge native process reported dynamic code support.")
        for value in (native, managed):
            require(value.get("runtimeIdentifier") == rid, "The bridge runtime proof has an unexpected RID.")
            verify_process(value | {"os": rid.partition("-")[0]}, rid, "net10.0")
    else:
        require(report.get("rid") == rid and type(report.get("passed")) is int and report["passed"] == count
                and type(report.get("failed")) is int and report["failed"] == 0,
                f"The {sample} report has an unexpected RID or case count.")
        managed_key = "managedControlSha256"
        native = native_receipt.require_native_proof(report.get("runtime"))
        managed = report.get("managedControlRuntime")
        verify_managed_proof(managed)
        verify_process(native, rid, "net10.0")
        verify_process(managed, rid, "net10.0")

    for key in (binary_key, managed_key):
        require(isinstance(report.get(key), str) and manage.HASH.fullmatch(report[key]) is not None,
                f"The {sample} report has no valid {key}.")
    require(report[binary_key] != report[managed_key], f"The {sample} native executable and managed control are identical.")
    for filename, key, limit in (("native-executable.bin", binary_key, MAX_NATIVE_BINARY_BYTES),
                                 ("managed-control.dll", managed_key, MAX_MANAGED_CONTROL_BYTES)):
        path = manage.contained(run, filename)
        require(path.stat().st_size > 0, f"The {sample} {filename} is empty.")
        require_retained_digest(path, report[key], limit, f"{sample} {filename}")
    check_native_executable_rid(manage.contained(run, "native-executable.bin"), rid)
    _, _, _, has_clr = read_pe_header(manage.contained(run, "managed-control.dll"), MAX_MANAGED_CONTROL_BYTES)
    require(has_clr, "The managed sample control has no CLR header.")
    for path, digest in ((report_path, identity["sampleReportSha256"]),
                         (log_path, identity["sampleRunLogSha256"]),
                         (identity_path, manage.sha256(identity_bytes))):
        require_retained_digest(path, digest, manage.MAX_JSON_BYTES, f"{sample} {path.name}")
    return {"sample": sample, "rid": rid, "checksPassed": count,
            "nativeBinarySha256": report[binary_key], "managedAssemblySha256": report[managed_key], **identity}


def resolve_sample_cells(cells: list[list[str]]) -> list[tuple[str, str, Path]]:
    expected = {(sample, rid) for sample in SAMPLES for rid in native_receipt.RIDS}
    require(len(cells) == len(expected) and {(sample, rid) for sample, rid, _ in cells} == expected,
            "Exactly one artifact for each principal sample and native RID is required.")
    resolved = [(sample, rid, Path(path).resolve()) for sample, rid, path in cells]
    require(len({path for _, _, path in resolved}) == len(resolved),
            "Each sample cell requires a distinct artifact directory.")
    return sorted(resolved)


def verify_sample_matrix(cells: list[tuple[str, str, Path]], source: dict) -> dict:
    return {
        "schemaVersion": 1, "scope": "development-native-sample-reports", "releaseQualified": False,
        "sourceCommit": source["commit"], "trackedSourceSha256": source["sha256"],
        "cells": [verify_sample(run, sample, rid, source) for sample, rid, run in cells],
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cell", action="append", nargs=3, metavar=("SAMPLE", "RID", "ARTIFACT"), required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    try:
        cells = resolve_sample_cells(args.cell)
        source = source_inventory(ROOT)
        report = verify_sample_matrix(cells, source)
        require(source_inventory(ROOT) == source, "Source inputs changed while verifying the native samples.")
        write_new_matrix_report(args.output, report)
        print("Verified 12 native sample reports and run logs from one checkout.")
        return 0
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"Native sample verification error: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
