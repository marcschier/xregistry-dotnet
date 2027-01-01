#!/usr/bin/env python3
# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Import, verify and trace the pinned specification without a sibling checkout."""

from __future__ import annotations

import argparse
from collections import Counter
from collections.abc import Iterator
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import subprocess
import sys
import tempfile
from typing import Any


ROOT = Path(__file__).resolve().parents[2]
CORPUS = Path("tests") / "Conformance" / "Sources"
LOCK = Path("eng") / "specification-lock.json"
SCOPE = Path("eng") / "specification" / "scope.json"
LEDGER = Path("tests") / "Conformance" / "requirements.json"
REPORT = Path("docs") / "conformance.md"
CORRECTIONS = Path("eng") / "specification" / "corrections.json"
SEMANTIC_OBLIGATIONS = Path("eng") / "specification" / "semantic-obligations.json"
CORRECTED_SOURCES = Path("tests") / "Conformance" / "Corrections"
SUCCESSORS = Path("eng") / "specification" / "successors.json"
SUCCESSOR_CORPUS = Path("tests") / "Conformance" / "Successors"
SCOPE_LOCK_KEYS = (
    "sourceRepository", "upstreamRepository", "commit", "branch",
    "includesUncommittedChanges", "baselineManifestSha256", "normative",
    "successorsSha256",
)
STRENGTH = re.compile(
    r"\b(MUST NOT|SHALL NOT|SHOULD NOT|NOT RECOMMENDED|MUST|SHALL|SHOULD|"
    r"RECOMMENDED|MAY|OPTIONAL|REQUIRED)\b"
)
HASH = re.compile(r"[a-f0-9]{64}")
NATIVE_SIGNATURE_ID = re.compile(r"signature:[a-f0-9]{64}")
MAX_JSON_BYTES = 32 * 1024 * 1024
REVIEW_KEYS = {"status", "note", "roles"}
IMPLEMENTATION_KEYS = {"status", "testIds", "nativeEvidence"}
FRAMEWORKS = ("net8.0", "net10.0", "net11.0")
RIDS = ("win-x64", "win-arm64", "linux-x64", "linux-arm64")
VERSION_FILE = Path("version.json")
ALPHA_PRERELEASE = re.compile(
    r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)-alpha(?:\.[0-9a-z-]+)*"
)


class SpecificationError(ValueError):
    """Pinned evidence, generated output or review metadata is inconsistent."""


def unique_object(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise SpecificationError(f"Duplicate JSON key: {key}")
        result[key] = value
    return result


def invalid_constant(value: str) -> None:
    raise SpecificationError(f"Invalid JSON constant: {value}")


def read_json_bytes(path: Path) -> bytes:
    with path.open("rb") as stream:
        data = stream.read(MAX_JSON_BYTES + 1)
    if len(data) > MAX_JSON_BYTES:
        raise SpecificationError(f"JSON byte limit exceeded: {path}")
    return data


def parse_json_bytes(data: bytes) -> Any:
    try:
        return json.loads(
            data.decode("utf-8"),
            object_pairs_hook=unique_object,
            parse_constant=invalid_constant,
        )
    except (SpecificationError, UnicodeError, json.JSONDecodeError):
        raise
    except RecursionError as error:
        raise SpecificationError("JSON nesting exceeds the parser limit.") from error
    except ValueError as error:
        raise SpecificationError(f"JSON number exceeds the parser limit: {error}") from error


def read_json(path: Path) -> Any:
    return parse_json_bytes(read_json_bytes(path))


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def read_verified_json(path: Path, expected_sha256: str, message: str) -> Any:
    if not path.is_file():
        raise SpecificationError(message)
    data = read_json_bytes(path)
    if sha256(data) != expected_sha256:
        raise SpecificationError(message)
    document = parse_json_bytes(data)
    if not path.is_file() or sha256(read_json_bytes(path)) != expected_sha256:
        raise SpecificationError(message)
    return document


def encoded(value: Any) -> bytes:
    return (json.dumps(value, ensure_ascii=True, indent=2) + "\n").encode("utf-8")


def contained(root: Path, relative: str) -> Path:
    if not isinstance(relative, str):
        raise SpecificationError("Source paths must be strings.")
    normalized = relative.replace("\\", "/")
    parts = normalized.split("/")
    if (
        not parts
        or any(
            part in ("", ".", "..")
            or part.endswith((".", " "))
            or re.search(r'[<>:"|?*\x00-\x1f]', part)
            for part in parts
        )
        or PurePosixPath(normalized).is_absolute()
    ):
        raise SpecificationError(f"Unsafe relative source path: {relative!r}")
    path = root
    for part in parts:
        path /= part
        junction = getattr(path, "is_junction", None)
        if path.is_symlink() or (junction is not None and junction()):
            raise SpecificationError(f"Source path traverses a link: {relative}")
    if not path.resolve().is_relative_to(root.resolve()):
        raise SpecificationError(f"Source path escapes its root: {relative}")
    return path


def write_output(path: Path, data: bytes, check: bool = False) -> None:
    if path.exists():
        with path.open("rb") as stream:
            if stream.read(len(data) + 1) == data:
                return
    if check:
        raise SpecificationError(f"Generated output is missing or stale: {path}")
    path.parent.mkdir(parents=True, exist_ok=True)
    descriptor, temporary = tempfile.mkstemp(prefix=path.name + ".", suffix=".tmp", dir=path.parent)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def source_records(document: Any) -> dict[str, dict[str, Any]]:
    if not isinstance(document, dict) or not isinstance(document.get("files"), list):
        raise SpecificationError("Source manifest must contain a file inventory.")
    records: dict[str, dict[str, Any]] = {}
    seen: set[str] = set()
    for entry in document["files"]:
        if not isinstance(entry, dict) or set(entry) != {"path", "bytes", "sha256"}:
            raise SpecificationError("Invalid source inventory entry.")
        path = entry["path"]
        if not isinstance(path, str):
            raise SpecificationError("Source inventory path is not a string.")
        path = path.replace("\\", "/")
        if path.casefold() in seen or "opcua" in path.casefold():
            raise SpecificationError(f"Duplicate or excluded source path: {path}")
        if (
            type(entry["bytes"]) is not int
            or not 0 <= entry["bytes"] <= MAX_JSON_BYTES
            or not isinstance(entry["sha256"], str)
            or not HASH.fullmatch(entry["sha256"])
        ):
            raise SpecificationError(f"Invalid size/hash for {path}")
        seen.add(path.casefold())
        records[path] = {**entry, "path": path}
    if (
        type(document.get("fileCount")) is not int
        or document["fileCount"] != len(records)
        or not records
    ):
        raise SpecificationError("Source fileCount does not match the inventory.")
    return records


def verify_source(root: Path, path: str, entry: dict[str, Any]) -> bytes:
    candidate = contained(root, path)
    if not candidate.is_file():
        raise SpecificationError(f"Missing source or size mismatch: {path}")
    with candidate.open("rb") as stream:
        data = stream.read(entry["bytes"] + 1)
    if len(data) != entry["bytes"]:
        raise SpecificationError(f"Missing source or size mismatch: {path}")
    if sha256(data) != entry["sha256"]:
        raise SpecificationError(f"Source hash mismatch: {path}")
    return data


def load_scope(root: Path, *, expected_sha256: str | None = None) -> dict[str, Any]:
    path = root / SCOPE
    scope = (read_json(path) if expected_sha256 is None else
             read_verified_json(path, expected_sha256, "Specification scope changed."))
    if (
        not isinstance(scope, dict)
        or type(scope.get("schemaVersion")) is not int
        or scope["schemaVersion"] != 1
    ):
        raise SpecificationError("Unsupported specification scope.")
    if not isinstance(scope.get("normative"), dict) or not scope["normative"]:
        raise SpecificationError("The normative source inventory must not be empty.")
    return scope


def import_snapshot(root: Path, snapshot: Path) -> None:
    scope = load_scope(root)
    manifest_path = snapshot / "baseline-manifest.json"
    manifest = read_verified_json(
        manifest_path, scope["baselineManifestSha256"],
        "Frozen baseline manifest hash does not match the approved scope.",
    )
    if manifest.get("commit") != scope["commit"] or manifest.get("branch") != scope["branch"]:
        raise SpecificationError("Frozen baseline revision differs from the approved scope.")
    records = source_records(manifest)
    selected: dict[str, bytes] = {}
    excluded: list[dict[str, str]] = []
    for path, entry in sorted(records.items()):
        data = verify_source(snapshot, path, entry)
        if PurePosixPath(path).suffix in scope["excludeSuffixes"]:
            excluded.append({"path": path, "reason": "Presentation artwork, not conformance input."})
            continue
        destination = contained(root / CORPUS, path)
        if destination.exists() and destination.read_bytes() != data:
            raise SpecificationError(f"Refusing to overwrite changed pinned source: {path}")
        selected[path] = data
    if "LICENSE" not in selected or set(scope["normative"]) - selected.keys():
        raise SpecificationError("The source license or a normative document is absent.")
    lock = {
        "schemaVersion": 1,
        "sourceRepository": scope["sourceRepository"],
        "upstreamRepository": scope["upstreamRepository"],
        "commit": scope["commit"],
        "branch": scope["branch"],
        "includesUncommittedChanges": scope["includesUncommittedChanges"],
        "baselineManifestSha256": scope["baselineManifestSha256"],
        "corpusPath": CORPUS.as_posix(),
        "fileCount": len(selected),
        "files": [records[path] for path in selected],
        "excluded": excluded,
        "normative": scope["normative"],
    }
    lock_path = root / LOCK
    if lock_path.exists() and lock_path.read_bytes() != encoded(lock):
        raise SpecificationError("Refusing to replace a different specification lock.")
    for path, data in selected.items():
        write_output(contained(root / CORPUS, path), data)
    write_output(lock_path, encoded(lock))


def verify_corpus(root: Path) -> dict[str, Any]:
    scope = load_scope(root)
    lock = read_json(root / LOCK)
    if (
        not isinstance(lock, dict)
        or type(lock.get("schemaVersion")) is not int
        or lock["schemaVersion"] != 1
    ):
        raise SpecificationError("Unsupported specification lock.")
    for key in SCOPE_LOCK_KEYS:
        if lock.get(key) != scope.get(key):
            raise SpecificationError(f"Specification lock/scope mismatch: {key}")
    if lock.get("corpusPath") != CORPUS.as_posix():
        raise SpecificationError("Unexpected corpus path.")
    records = source_records(lock)
    if "LICENSE" not in records or set(scope["normative"]) - records.keys():
        raise SpecificationError("The locked corpus is missing normative sources or license.")
    for path, entry in records.items():
        verify_source(root / CORPUS, path, entry)
    actual = {
        path.relative_to(root / CORPUS).as_posix()
        for path in (root / CORPUS).rglob("*")
        if path.is_file()
    }
    if actual != set(records):
        raise SpecificationError("The corpus contains missing or unlisted files.")
    correction_records(root, records)
    successors = successor_sources(root, scope)
    if successors:
        lock["successorInventory"] = {
            "pinnedFiles": sum(1 for path in (root / SUCCESSOR_CORPUS).rglob("*") if path.is_file()),
            "normativeDocuments": sum(source["role"] == "normative" for source in successors),
            "selectedDesignDocuments": sum(source["role"] == "selected-design" for source in successors),
            "reviewOnlyDocuments": sum(source["role"] == "review-only" for source in successors),
        }
        selected_blocks = sum(len(source.get("selectedBlocks", ())) for source in successors)
        if selected_blocks:
            lock["successorInventory"]["selectedBlocks"] = selected_blocks
    return lock


def successor_sources(root: Path, scope: dict[str, Any]) -> list[dict[str, Any]]:
    """Verify separate immutable sources without replacing the historical corpus."""
    manifest_path = root / SUCCESSORS
    expected_hash = scope.get("successorsSha256")
    if expected_hash is None:
        if manifest_path.exists() or (root / SUCCESSOR_CORPUS).exists():
            raise SpecificationError("Successor sources require a scope-pinned manifest.")
        return []
    if not isinstance(expected_hash, str) or not HASH.fullmatch(expected_hash):
        raise SpecificationError("Invalid successor manifest hash.")
    manifest = read_verified_json(manifest_path, expected_hash, "Successor manifest is missing or changed.")
    if (
        not isinstance(manifest, dict)
        or set(manifest) != {"schemaVersion", "sources", "composition"}
        or type(manifest["schemaVersion"]) is not int
        or manifest["schemaVersion"] != 1
        or not isinstance(manifest["sources"], list)
        or not manifest["sources"]
        or not isinstance(manifest["composition"], list)
        or not manifest["composition"]
    ):
        raise SpecificationError("Invalid successor source manifest.")
    records: dict[tuple[str, str], dict[str, Any]] = {}
    source_ids: set[str] = set()
    expected_files: set[str] = set()
    for source in manifest["sources"]:
        if (
            not isinstance(source, dict)
            or set(source) != {"id", "repository", "commit", "status", "files"}
            or not isinstance(source["id"], str)
            or not re.fullmatch(r"[a-z0-9][a-z0-9-]*", source["id"])
            or source["id"] in source_ids
            or not isinstance(source["repository"], str)
            or not re.fullmatch(r"https://github\.com/[A-Za-z0-9-]+/[A-Za-z0-9._-]+", source["repository"])
            or not isinstance(source["commit"], str)
            or not re.fullmatch(r"[a-f0-9]{40}", source["commit"])
            or source["status"] not in ("merged", "working-draft")
            or not isinstance(source["files"], list)
            or not source["files"]
        ):
            raise SpecificationError("Invalid successor source provenance.")
        source_id = source["id"]
        source_ids.add(source_id)
        paths: set[str] = set()
        for entry in source["files"]:
            if (
                not isinstance(entry, dict)
                or set(entry) - {"retainedFrom"} != {"path", "bytes", "sha256", "kind", "owner"}
                or not isinstance(entry["path"], str)
                or "\\" in entry["path"]
                or entry["path"].casefold() in paths
                or type(entry["bytes"]) is not int
                or not 0 <= entry["bytes"] <= MAX_JSON_BYTES
                or not isinstance(entry["sha256"], str)
                or not HASH.fullmatch(entry["sha256"])
                or entry["kind"] not in ("normative", "informative", "artifact", "license")
                or not isinstance(entry["owner"], str)
                or not re.fullmatch(r"[a-z][a-z0-9-]*", entry["owner"])
            ):
                raise SpecificationError(f"Invalid successor file entry: {source_id}")
            origin = entry.get("retainedFrom", source_id)
            if "retainedFrom" in entry:
                prior = records.get((origin, entry["path"])) if isinstance(origin, str) else None
                if (not prior or "retainedFrom" in prior or prior["repository"] != source["repository"]
                        or any(prior[key] != entry[key] for key in ("sha256", "bytes", "kind", "owner"))):
                    raise SpecificationError("A retained successor file must match the earlier source exactly.")
            relative = f"{origin}/{entry['path']}"
            contained(root / SUCCESSOR_CORPUS, relative)
            try:
                verify_source(root / SUCCESSOR_CORPUS, relative, entry)
            except SpecificationError as error:
                raise SpecificationError(f"Successor source is missing or changed: {relative}") from error
            paths.add(entry["path"].casefold())
            expected_files.add(relative)
            records[(source_id, entry["path"])] = {
                **entry, "file": (SUCCESSOR_CORPUS / relative).as_posix(),
                "repository": source["repository"], "commit": source["commit"],
                "status": source["status"], "sourceId": source_id,
            }
        license_record = records.get((source_id, "LICENSE"))
        if license_record is None or license_record["kind"] != "license":
            raise SpecificationError(f"Successor source license is missing: {source_id}")
    actual_files = {
        path.relative_to(root / SUCCESSOR_CORPUS).as_posix()
        for path in (root / SUCCESSOR_CORPUS).rglob("*") if path.is_file()
    }
    if actual_files != expected_files:
        raise SpecificationError("Successor corpus contains unlisted or missing files.")
    selected: list[dict[str, Any]] = []
    selected_keys: set[tuple[str, str]] = set()
    normative_paths: set[str] = set()
    replacements: dict[tuple[str, str], set[tuple[int, int]]] = {}
    for selection in manifest["composition"]:
        if (
            not isinstance(selection, dict)
            or not {"source", "path", "role"} <= set(selection) <= {"source", "path", "role", "selectedBlocks", "replaces"}
            or not isinstance(selection["source"], str)
            or not isinstance(selection["path"], str)
            or selection["role"] not in ("normative", "selected-design", "review-only")
        ):
            raise SpecificationError("Invalid successor composition entry.")
        key = (selection["source"], selection["path"])
        if key in selected_keys or key not in records:
            raise SpecificationError("Duplicate or unknown successor composition source.")
        selected_keys.add(key)
        record = records[key]
        role = selection["role"]
        if "retainedFrom" in record and (role != "review-only" or "selectedBlocks" in selection):
            raise SpecificationError("A shared successor file cannot introduce a second clause identity.")
        if role == "normative":
            if record["kind"] != "normative" or record["path"] in normative_paths:
                raise SpecificationError("Competing or non-normative successor selection.")
            normative_paths.add(record["path"])
        elif role == "selected-design" and record["kind"] != "informative":
            raise SpecificationError("Selected designs must retain informative source status.")
        if "selectedBlocks" in selection:
            blocks = selection["selectedBlocks"]
            if (
                role != "review-only" or record["kind"] != "normative"
                or not isinstance(blocks, list) or not blocks
                or any(not valid_block_range(span) for span in blocks)
                or any(left[1] >= right[0] for left, right in zip(blocks, blocks[1:]))
            ):
                raise SpecificationError("Selected blocks require ordered, disjoint ranges in a review-only normative file.")
            record = {**record, "selectedBlocks": blocks}
        if "replaces" in selection:
            rules = selection["replaces"]
            if "selectedBlocks" not in selection or not isinstance(rules, list) or not rules:
                raise SpecificationError("Clause replacements require selected blocks and explicit source ranges.")
            for rule in rules:
                if (
                    not isinstance(rule, dict) or set(rule) != {"source", "old", "new"}
                    or not isinstance(rule["source"], str) or rule["source"] == key[0]
                    or not valid_block_range(rule["old"]) or not valid_block_range(rule["new"])
                    or rule["new"] not in selection["selectedBlocks"]
                ):
                    raise SpecificationError("A clause replacement must link exact old and selected ranges of the same original path.")
                replaced = replacements.setdefault((rule["source"], key[1]), set())
                old = tuple(rule["old"])
                if old in replaced:
                    raise SpecificationError("Competing replacements for the same successor clause.")
                replaced.add(old)
        selected.append({**record, "role": role})
    if selected_keys != set(records):
        raise SpecificationError("Every successor file requires an explicit composition role.")
    for record in selected:
        key = (record["sourceId"], record["path"])
        if key not in replacements:
            continue
        if record["role"] != "normative":
            raise SpecificationError("A replaced clause must belong to a retained normative successor.")
        record["excludedBlocks"] = sorted(replacements.pop(key))
    if replacements:
        raise SpecificationError("A replaced clause must belong to a known normative successor at the same path.")
    return selected


def valid_block_range(span: Any) -> bool:
    return (isinstance(span, list) and len(span) == 2 and all(type(n) is int for n in span)
            and 1 <= span[0] <= span[1])


def correction_files(root: Path) -> set[str]:
    directory = contained(root, CORRECTED_SOURCES.as_posix())
    if not directory.exists():
        return set()
    if not directory.is_dir():
        raise SpecificationError("Corrected source inventory must be a directory.")

    def scan_error(error: OSError) -> None:
        raise SpecificationError(f"Unable to enumerate corrected source inventory: {error}") from error

    files: set[str] = set()
    for parent, directories, names in os.walk(directory, onerror=scan_error, followlinks=False):
        for name in directories + names:
            relative = (Path(parent) / name).relative_to(root).as_posix()
            candidate = contained(root, relative)
            if candidate.is_file():
                if relative.casefold() in files:
                    raise SpecificationError(f"Corrected source file collision: {relative}")
                files.add(relative.casefold())
            elif not candidate.is_dir():
                raise SpecificationError(f"Corrected source is not a regular file or directory: {relative}")
    return files


def verify_correction_manifest(root: Path, expected_sha256: str | None) -> None:
    manifest = contained(root, CORRECTIONS.as_posix())
    if expected_sha256 is None:
        if manifest.exists():
            raise SpecificationError("The specification correction manifest or inventory changed.")
        if correction_files(root):
            raise SpecificationError("Corrected source inventory contains unlisted files without a manifest.")
        return
    if not manifest.is_file() or sha256(read_json_bytes(manifest)) != expected_sha256:
        raise SpecificationError("The specification correction manifest changed.")


def correction_snapshot(
    root: Path, original: dict[str, dict[str, Any]],
) -> tuple[dict[str, dict[str, Any]], str | None]:
    manifest = contained(root, CORRECTIONS.as_posix())
    if not manifest.exists():
        verify_correction_manifest(root, None)
        return {}, None
    data = read_json_bytes(manifest)
    digest = sha256(data)
    corrections = validate_corrections(root, original, parse_json_bytes(data))
    verify_correction_manifest(root, digest)
    return corrections, digest


def correction_records(root: Path, original: dict[str, dict[str, Any]]) -> dict[str, dict[str, Any]]:
    return correction_snapshot(root, original)[0]


def validate_corrections(
    root: Path, original: dict[str, dict[str, Any]], document: Any,
    *, pending: dict[str, bytes] | None = None,
) -> dict[str, dict[str, Any]]:
    """Validate the complete history, optionally preflighting new files held in memory."""
    scope = load_scope(root)
    if (
        not isinstance(document, dict)
        or set(document) != {"schemaVersion", "baselineManifestSha256", "entries"}
        or type(document.get("schemaVersion")) is not int
        or document["schemaVersion"] not in {1, 2}
        or document.get("baselineManifestSha256") != scope["baselineManifestSha256"]
        or not isinstance(document.get("entries"), list)
    ):
        raise SpecificationError("Invalid explicit specification correction manifest.")
    result: dict[str, dict[str, Any]] = {}
    files: set[str] = set()
    directories: set[str] = set()
    cases: set[tuple[str, str]] = set()
    pending = {} if pending is None else pending
    used_pending: set[str] = set()
    paths = {path.casefold(): path for path in original}
    fields = {
        "case", "path", "originalSha256", "sha256", "bytes", "file",
        "sourceCommitBeforeCorrections", "reason", "testIds",
    }
    if document["schemaVersion"] == 2:
        fields |= {"predecessorSha256", "predecessorCase"}
    for entry in document["entries"]:
        if not isinstance(entry, dict) or set(entry) != fields:
            raise SpecificationError("Malformed specification correction entry fields.")
        path = entry["path"]
        if (
            not isinstance(path, str) or "\\" in path or "opcua" in path.casefold()
            or (path.casefold() in paths and paths[path.casefold()] != path)
            or (document["schemaVersion"] == 1 and path in result)
        ):
            raise SpecificationError("Duplicate, malformed or excluded correction path.")
        contained(root, CORPUS.as_posix() + "/" + path)
        paths[path.casefold()] = path
        before = original.get(path)
        if entry.get("originalSha256") != (before["sha256"] if before else None):
            raise SpecificationError(f"Correction original hash does not match frozen evidence: {path}")
        if (
            not isinstance(entry.get("case"), str) or not entry["case"].strip()
            or not re.fullmatch(r"SPEC-[0-9]{3}", entry["case"])
            or not isinstance(entry.get("sourceCommitBeforeCorrections"), str)
            or not re.fullmatch(r"[a-f0-9]{40}", entry["sourceCommitBeforeCorrections"])
            or not isinstance(entry.get("reason"), str) or not entry["reason"].strip()
            or not isinstance(entry.get("testIds"), list) or not entry["testIds"]
            or any(not isinstance(test, str) or not test.strip() for test in entry["testIds"])
            or len(set(entry["testIds"])) != len(entry["testIds"])
            or type(entry.get("bytes")) is not int or not 0 <= entry["bytes"] <= MAX_JSON_BYTES
            or not isinstance(entry.get("sha256"), str) or not HASH.fullmatch(entry["sha256"])
            or not isinstance(entry.get("file"), str)
            or entry["file"] != f"{CORRECTED_SOURCES.as_posix()}/{entry['case']}/{path}"
            or entry["file"].casefold() in files
        ):
            raise SpecificationError(f"Correction provenance/evidence fields are invalid: {path}")
        identity = (path, entry["case"])
        if identity in cases:
            raise SpecificationError(f"Duplicate correction path/case: {path}, {entry['case']}")
        cases.add(identity)
        if document["schemaVersion"] == 2:
            predecessor = result.get(path)
            expected_hash = predecessor["sha256"] if predecessor else entry["originalSha256"]
            expected_case = predecessor["case"] if predecessor else None
            if (
                "predecessorSha256" not in entry or "predecessorCase" not in entry
                or entry["predecessorSha256"] != expected_hash
                or entry["predecessorCase"] != expected_case
            ):
                raise SpecificationError(f"Correction predecessor does not match active history: {path}")
            if predecessor and entry["case"] <= predecessor["case"]:
                raise SpecificationError(f"Correction case must advance active history: {path}")
        candidate = contained(root, entry["file"])
        parents = {parent.as_posix().casefold() for parent in PurePosixPath(entry["file"]).parents}
        if entry["file"].casefold() in directories or parents & files:
            raise SpecificationError(f"Corrected source file/directory collision: {entry['file']}")
        directories.update(parents)
        if entry["file"] in pending:
            if candidate.exists():
                raise SpecificationError(f"Refusing to replace an existing correction file or directory: {entry['file']}")
            for parent in candidate.parents:
                if parent == root:
                    break
                if parent.exists() and not parent.is_dir():
                    raise SpecificationError(f"Correction destination parent is not a directory: {parent}")
            data = pending[entry["file"]]
            used_pending.add(entry["file"])
        else:
            try:
                data = verify_source(root, entry["file"], entry)
            except SpecificationError as error:
                raise SpecificationError(f"Corrected source bytes are missing or changed: {path}") from error
        if not isinstance(data, bytes) or len(data) != entry["bytes"] or sha256(data) != entry["sha256"]:
            raise SpecificationError(f"Corrected source bytes are missing or changed: {path}")
        files.add(entry["file"].casefold())
        result[path] = entry
    actual = correction_files(root)
    staged = {path.casefold() for path in used_pending}
    if used_pending != set(pending) or actual & staged or (actual | staged) != files:
        raise SpecificationError("Corrected source inventory contains missing or unlisted files.")
    return result


def active_source(
    root: Path, path: str, original: dict[str, dict[str, Any]],
    *, corrections: dict[str, dict[str, Any]] | None = None,
) -> tuple[bytes, str]:
    if corrections is None:
        corrections = correction_records(root, original)
    if path in corrections:
        entry = corrections[path]
        return verify_source(root, entry["file"], entry), entry["sha256"]
    if path not in original:
        raise SpecificationError(f"The source is not present in the pinned inventory: {path}")
    return verify_source(root / CORPUS, path, original[path]), original[path]["sha256"]


def extract_requirements(
    path: str, text: str, source_hash: str, owner: str
) -> list[dict[str, Any]]:
    rows: list[dict[str, Any]] = []
    headings: list[str] = []
    paragraph: list[tuple[int, str]] = []
    occurrences: Counter[str] = Counter()
    fence: str | None = None
    in_comment = False

    def emit() -> None:
        if not paragraph:
            return
        block = " ".join(line.strip() for _, line in paragraph)
        strengths = sorted(set(STRENGTH.findall(block)))
        if strengths:
            section = " / ".join(headings)
            identity = sha256(f"{path}\n{section}\n{block}".encode("utf-8"))[:24]
            occurrences[identity] += 1
            rows.append(
                {
                    "id": f"{owner}-{identity}-{occurrences[identity]}",
                    "source": {
                        "path": path,
                        "sha256": source_hash,
                        "firstLine": paragraph[0][0],
                        "lastLine": paragraph[-1][0],
                        "section": section,
                    },
                    "owner": owner,
                    "strengths": strengths,
                    "text": block,
                    "review": {"status": "unreviewed", "note": "", "roles": []},
                    "implementation": {"status": "pending", "testIds": [], "nativeEvidence": []},
                }
            )
        paragraph.clear()

    for number, original in enumerate(text.splitlines(), 1):
        line = original
        if in_comment:
            _, end, line = line.partition("-->")
            if not end:
                continue
            in_comment = False
        while "<!--" in line:
            before, _, after = line.partition("<!--")
            _, end, rest = after.partition("-->")
            if not end:
                line = before
                in_comment = True
                break
            line = before + rest
        stripped = line.strip()
        marker = re.match(r"^\s{0,3}(`{3,}|~{3,})", line)
        if fence is not None:
            if marker and marker[1][0] == fence[0] and len(marker[1]) >= len(fence):
                fence = None
            continue
        if marker:
            emit()
            fence = marker[1]
            continue
        heading = re.match(r"^(#{1,6})\s+(.+?)\s*#*\s*$", line)
        if heading:
            emit()
            level = len(heading[1])
            headings = headings[: level - 1]
            headings.append(heading[2])
        elif not stripped:
            emit()
        elif stripped.startswith("|"):
            emit()
            paragraph.append((number, line))
            emit()
        elif re.match(r"^\s{0,3}(?:[-*+]|\d+[.)])\s", line):
            emit()
            paragraph.append((number, line))
        else:
            paragraph.append((number, line))
    emit()
    if fence is not None or in_comment:
        raise SpecificationError(f"Unclosed code fence or HTML comment: {path}")
    return rows


def validate_review(row: dict[str, Any]) -> None:
    review = row.get("review")
    implementation = row.get("implementation")
    if not isinstance(review, dict) or set(review) != REVIEW_KEYS:
        raise SpecificationError(f"Invalid review fields: {row.get('id')}")
    if (
        not isinstance(review["status"], str)
        or review["status"] not in {"unreviewed", "reviewed", "informative"}
    ):
        raise SpecificationError(f"Invalid review status: {row.get('id')}")
    if (
        not isinstance(review["note"], str)
        or not isinstance(review["roles"], list)
        or any(
            not isinstance(role, str) or role not in {"client", "server", "producer"}
            for role in review["roles"]
        )
        or len(set(review["roles"])) != len(review["roles"])
    ):
        raise SpecificationError(f"Invalid review note/roles: {row.get('id')}")
    if review["status"] != "unreviewed" and not review["note"].strip():
        raise SpecificationError(f"Reviewed requirements need a rationale: {row.get('id')}")
    if review["status"] == "reviewed" and not review["roles"]:
        raise SpecificationError(f"Reviewed requirements need applicable roles: {row.get('id')}")
    if not isinstance(implementation, dict) or set(implementation) != IMPLEMENTATION_KEYS:
        raise SpecificationError(f"Invalid implementation fields: {row.get('id')}")
    if (
        not isinstance(implementation["status"], str)
        or implementation["status"] not in {"pending", "implemented", "qualified"}
    ):
        raise SpecificationError(f"Invalid implementation status: {row.get('id')}")
    tests = implementation["testIds"]
    evidence = implementation["nativeEvidence"]
    if (
        not isinstance(tests, list)
        or any(not isinstance(item, str) or not item.strip() for item in tests)
        or any(item.startswith("signature:") and not NATIVE_SIGNATURE_ID.fullmatch(item) for item in tests)
        or len(set(tests)) != len(tests)
        or not isinstance(evidence, list)
    ):
        raise SpecificationError(f"Invalid test/evidence fields: {row.get('id')}")
    if implementation["status"] != "pending" and (review["status"] != "reviewed" or not tests):
        raise SpecificationError(f"Implementation claims need reviewed tests: {row.get('id')}")
    for item in evidence:
        if (
            not isinstance(item, dict)
            or set(item) != {"framework", "rid", "report", "sha256"}
            or item["framework"] not in FRAMEWORKS
            or item["rid"] not in RIDS
            or not isinstance(item["report"], str)
            or not isinstance(item["sha256"], str)
            or not HASH.fullmatch(item["sha256"])
        ):
            raise SpecificationError(f"Invalid native evidence: {row.get('id')}")


def semantic_requirement_rows(
    entries: list[Any], sources: dict[str, tuple[bytes, dict[str, Any], str, set[tuple[int, int]]]]
) -> Iterator[dict[str, Any]]:
    seen: set[str] = set()
    line_counts: dict[str, int] = {}
    for entry in entries:
        if (
            not isinstance(entry, dict)
            or set(entry) != {"path", "sha256", "lines", "section", "text"}
            or any(not isinstance(entry[key], str) or not entry[key].strip()
                   for key in ("path", "sha256", "section", "text"))
            or not valid_block_range(entry["lines"])
        ):
            raise SpecificationError("Invalid supplemental semantic obligation.")
        path = entry["path"]
        if path not in sources:
            raise SpecificationError(f"Supplemental obligation must cite an active normative source: {path}")
        source_bytes, source, owner, excluded = sources[path]
        first, last = entry["lines"]
        if path not in line_counts:
            line_counts[path] = len(source_bytes.decode("utf-8").splitlines())
        if (entry["sha256"] != source["sha256"] or last > line_counts[path]
                or any(first <= end and start <= last for start, end in excluded)):
            raise SpecificationError(f"Supplemental obligation cites a stale, missing, or replaced source range: {path}")
        text = entry["text"]
        strengths = sorted(set(STRENGTH.findall(text)))
        if not strengths:
            raise SpecificationError(f"Supplemental obligation needs an explicit requirement strength: {path}")
        identity = sha256(encoded([path, first, last, text]))[:24]
        row_id = f"{owner}-semantic-{identity}"
        if row_id in seen:
            raise SpecificationError(f"Duplicate supplemental semantic obligation: {row_id}")
        seen.add(row_id)
        yield {
            "id": row_id,
            "source": {**source, "firstLine": first, "lastLine": last, "section": entry["section"]},
            "owner": owner,
            "strengths": strengths,
            "text": text,
            "review": {"status": "unreviewed", "note": "", "roles": []},
            "implementation": {"status": "pending", "testIds": [], "nativeEvidence": []},
        }


def generate_ledger(root: Path, lock: dict[str, Any], *, retire_superseded: bool = False) -> dict[str, Any]:
    previous: dict[str, dict[str, Any]] = {}
    archives: list[dict[str, str]] = []
    previous_successor_hash = None
    previous_semantic_hash = None
    semantic_reviewed = False
    records = source_records(lock)
    corrections, correction_hash = correction_snapshot(root, records)
    successors = successor_sources(root, lock)
    successor_hash = lock.get("successorsSha256")
    semantic_path = contained(root, SEMANTIC_OBLIGATIONS.as_posix())
    semantic_bytes = read_json_bytes(semantic_path) if semantic_path.exists() else None
    semantic_hash = sha256(semantic_bytes) if semantic_bytes is not None else None
    semantic_entries = parse_json_bytes(semantic_bytes) if semantic_bytes is not None else []
    if not isinstance(semantic_entries, list) or semantic_bytes is not None and not semantic_entries:
        raise SpecificationError("The supplemental semantic obligations must be a nonempty JSON array.")
    semantic_sources: dict[str, tuple[bytes, dict[str, Any], str, set[tuple[int, int]]]] = {}
    superseded_paths = {source["path"] for source in successors if source["role"] == "normative"}
    if (root / LEDGER).exists():
        old = read_json(root / LEDGER)
        if (
            not isinstance(old, dict)
            or type(old.get("schemaVersion")) is not int
            or old["schemaVersion"] != 1
            or not isinstance(old.get("requirements"), list)
            or type(old.get("semanticCoverageReviewed")) is not bool
            or old.get("baselineManifestSha256") != lock["baselineManifestSha256"]
        ):
            raise SpecificationError("Invalid existing requirement ledger.")
        semantic_reviewed = old["semanticCoverageReviewed"]
        previous_successor_hash = old.get("successorsSha256")
        previous_semantic_hash = old.get("semanticObligationsSha256")
        archives = old.get("supersededReviews", [])
        if not isinstance(archives, list):
            raise SpecificationError("Invalid superseded review inventory.")
        for archive in archives:
            if (
                not isinstance(archive, dict)
                or set(archive) != {"file", "sha256"}
                or not isinstance(archive["sha256"], str)
                or not HASH.fullmatch(archive["sha256"])
                or archive["file"] != f"tests/Conformance/Reviews/{archive['sha256']}.json"
            ):
                raise SpecificationError("Invalid superseded review descriptor.")
            path = contained(root, archive["file"])
            if not path.is_file() or sha256(path.read_bytes()) != archive["sha256"]:
                raise SpecificationError("Superseded review archive is missing or changed.")
            prior_inventory = read_json(path).get("semanticObligationsSha256")
            if prior_inventory is not None:
                archived_semantic_obligations(root, prior_inventory)
        corrections_changed = old.get("correctionsSha256") != correction_hash
        if semantic_reviewed and corrections_changed:
            raise SpecificationError("The corrected specification baseline changed; reset and repeat semantic coverage review explicitly.")
        if semantic_reviewed and old.get("successorsSha256") != successor_hash:
            raise SpecificationError("The successor source set changed; reset and repeat semantic coverage review explicitly.")
        if semantic_reviewed and old.get("semanticObligationsSha256") != semantic_hash:
            raise SpecificationError("Supplemental obligations changed; reset and repeat semantic coverage review explicitly.")
        for row in old["requirements"]:
            if not isinstance(row, dict) or not isinstance(row.get("id"), str):
                raise SpecificationError("Malformed requirement entry.")
            if row["id"] in previous:
                raise SpecificationError(f"Duplicate requirement ID: {row['id']}")
            validate_review(row)
            if corrections_changed and row["review"]["status"] != "unreviewed":
                raise SpecificationError("The corrected specification baseline changed; reset and repeat requirement review explicitly.")
            previous[row["id"]] = row
    rows: list[dict[str, Any]] = []
    for path, owner in lock["normative"].items():
        source_bytes, source_hash = active_source(root, path, records, corrections=corrections)
        if semantic_entries and path not in superseded_paths:
            semantic_sources[path] = (source_bytes, {"path": path, "sha256": source_hash}, owner, set())
        source = source_bytes.decode("utf-8")
        for row in extract_requirements(path, source, source_hash, owner):
            old = previous.pop(row["id"], None)
            if old is not None:
                if (
                    old.get("source", {}).get("sha256") != row["source"]["sha256"]
                    and old["review"]["status"] != "unreviewed"
                ):
                    raise SpecificationError(f"Reviewed source changed: {row['id']}")
                row["review"] = old["review"]
                row["implementation"] = old["implementation"]
            rows.append(row)
    for source in successors:
        blocks = source.get("selectedBlocks")
        excluded = set(source.get("excludedBlocks", ()))
        if source["role"] == "review-only" and blocks is None:
            continue
        data = verify_source(root, source["file"], source)
        if semantic_entries and source["role"] == "normative":
            provenance = {key: source[key] for key in ("sha256", "repository", "commit", "status", "sourceId", "role")}
            semantic_sources[source["file"]] = (
                data, {**provenance, "path": source["file"], "originalPath": source["path"]}, source["owner"], excluded
            )
        extracted = extract_requirements(source["file"], data.decode("utf-8"), source["sha256"], source["owner"])
        if blocks is not None:
            spans = {(row["source"]["firstLine"], row["source"]["lastLine"]): row for row in extracted}
            requested = [tuple(span) for span in blocks]
            if any(span not in spans for span in requested):
                raise SpecificationError(f"A selected block does not match an exact extracted obligation: {source['file']}")
            extracted = [spans[span] for span in requested]
        if excluded:
            spans = {(row["source"]["firstLine"], row["source"]["lastLine"]) for row in extracted}
            if not excluded <= spans:
                raise SpecificationError(f"A replaced block does not match an exact extracted obligation: {source['file']}")
            extracted = [row for row in extracted if (row["source"]["firstLine"], row["source"]["lastLine"]) not in excluded]
        for row in extracted:
            row["source"].update({
                key: source[key] for key in ("repository", "commit", "status", "sourceId", "role")
            })
            row["source"]["originalPath"] = source["path"]
            if blocks is not None:
                row["source"]["role"] = "selected-clause"
            old = previous.pop(row["id"], None)
            if old is not None:
                promoted = (retire_superseded and row["source"]["role"] == "normative" and
                            old["source"] == {**row["source"], "role": "selected-clause"} and
                            all(old[key] == row[key] for key in ("text", "owner", "strengths")))
                if not promoted and old["source"] != row["source"] and old["review"]["status"] != "unreviewed":
                    raise SpecificationError(f"Reviewed successor source changed: {row['id']}")
                row["review"] = old["review"]
                row["implementation"] = old["implementation"]
            rows.append(row)
    for row in semantic_requirement_rows(semantic_entries, semantic_sources):
        old = previous.pop(row["id"], None)
        if old is not None:
            if old["source"] != row["source"] and old["review"]["status"] != "unreviewed":
                raise SpecificationError(f"Reviewed supplemental source changed: {row['id']}")
            row["review"] = old["review"]
            row["implementation"] = old["implementation"]
        rows.append(row)
    if previous and retire_superseded:
        candidates = {source["file"]: source for source in successors if "retainedFrom" not in source
                      and (source["role"] == "review-only" or "excludedBlocks" in source)}
        extracted_sources: dict[str, dict[str, Any]] = {}
        retired_semantics = {}
        if any("-semantic-" in row_id for row_id in previous):
            inventory = archived_semantic_obligations(root, previous_semantic_hash)
            retained = dict(semantic_sources)
            for source in candidates.values():
                if source["kind"] != "normative" or not any(item["path"] == source["file"] for item in inventory):
                    continue
                provenance = {key: source[key] for key in ("sha256", "repository", "commit", "status", "sourceId")}
                retained[source["file"]] = (
                    verify_source(root, source["file"], source),
                    {**provenance, "role": "normative", "path": source["file"], "originalPath": source["path"]},
                    source["owner"], set())
            retired_semantics = {row["id"]: row for row in semantic_requirement_rows(inventory, retained)}
        for old in previous.values():
            source = candidates.get(old["source"]["path"])
            span = (old["source"].get("firstLine"), old["source"].get("lastLine"))
            if (source is None or old["source"].get("role") not in ("normative", "selected-design", "selected-clause")
                    or source["role"] != "review-only" and span not in source.get("excludedBlocks", ())):
                raise SpecificationError(f"Cannot retire a requirement without a retained superseded source: {old['id']}")
            if source["file"] not in extracted_sources:
                extracted = extract_requirements(
                    source["file"], verify_source(root, source["file"], source).decode("utf-8"),
                    source["sha256"], source["owner"])
                extracted_sources[source["file"]] = {row["id"]: row for row in extracted}
            original = extracted_sources[source["file"]].get(old["id"]) or retired_semantics.get(old["id"])
            expected_source = {
                **(original["source"] if original is not None else {}),
                **{key: source[key] for key in ("repository", "commit", "status", "sourceId")},
                "role": old["source"]["role"], "originalPath": source["path"],
            }
            if original is None or old["source"] != expected_source or any(
                old[key] != original[key] for key in ("text", "owner", "strengths")
            ):
                raise SpecificationError(f"Superseded requirement does not match its retained source: {old['id']}")
        verify_correction_manifest(root, correction_hash)
        archive_bytes = encoded({
            "schemaVersion": 1, "successorsSha256": previous_successor_hash,
            **({"semanticObligationsSha256": previous_semantic_hash} if retired_semantics else {}),
            "requirements": list(previous.values()),
        })
        digest = sha256(archive_bytes)
        archive_file = f"tests/Conformance/Reviews/{digest}.json"
        archive_path = contained(root, archive_file)
        if archive_path.exists() and archive_path.read_bytes() != archive_bytes:
            raise SpecificationError("Refusing to overwrite a superseded review archive.")
        write_output(archive_path, archive_bytes)
        archives = [*archives, {"file": archive_file, "sha256": digest}]
        previous.clear()
    if previous:
        raise SpecificationError(
            "Existing requirements disappeared; review the baseline change explicitly: "
            + ", ".join(list(previous)[:5])
        )
    verify_correction_manifest(root, correction_hash)
    result = {
        "schemaVersion": 1,
        "baselineManifestSha256": lock["baselineManifestSha256"],
        "correctionsSha256": correction_hash,
        "extraction": "Normative prose blocks/table rows; manual semantic review remains required.",
        "semanticCoverageReviewed": semantic_reviewed,
        "requirements": rows,
    }
    if successor_hash is not None:
        result["successorsSha256"] = successor_hash
    if (read_json_bytes(semantic_path) if semantic_path.exists() else None) != semantic_bytes:
        raise SpecificationError("Supplemental obligations changed during generation.")
    if semantic_hash is not None:
        result["semanticObligationsSha256"] = semantic_hash
    if archives:
        result["supersededReviews"] = archives
    return result


def archived_semantic_obligations(root: Path, digest: str | None) -> list[dict[str, Any]]:
    if not isinstance(digest, str) or not HASH.fullmatch(digest):
        raise SpecificationError("Missing previous supplemental obligation digest.")
    inventory = read_verified_json(
        contained(root, f"tests/Conformance/Reviews/{digest}.semantic.json"),
        digest, "The superseded supplemental inventory is missing or changed.")
    if not isinstance(inventory, list) or not all(isinstance(row, dict) and "path" in row for row in inventory):
        raise SpecificationError("Invalid superseded supplemental inventory.")
    return inventory


def render_report(ledger: dict[str, Any], lock: dict[str, Any]) -> bytes:
    rows = ledger["requirements"]
    counts = Counter(row["owner"] for row in rows)
    reviewed = Counter(row["owner"] for row in rows if row["review"]["status"] != "unreviewed")
    qualified = Counter(
        row["owner"] for row in rows if row["implementation"]["status"] == "qualified"
    )
    lines = [
        "# Conformance evidence", "",
        "Generated by `python eng\\specification\\manage.py generate`.", "",
        "Use `python eng\\specification\\manage.py status` for machine-readable",
        "dispositioned/reviewed/implemented/test-mapped/native-evidence counts",
        "without rewriting generated files.", "",
        "**Current evidence status.** Extracted source statements are a review inventory,",
        "not evidence that the client/server implements them. Keyword extraction can",
        "combine multiple obligations and miss procedural or artifact-only requirements;",
        "each family requires explicit semantic coverage review.", "",
    ]
    if "successorInventory" in lock:
        successor = lock["successorInventory"]
        row_label = "Combined requirement rows" if "semanticObligationsSha256" in ledger else "Combined extracted blocks"
        lines += [
            f"Historical pinned files: **{lock['fileCount']}**. "
            f"Historical normative documents: **{len(lock['normative'])}**. "
            f"{row_label}: **{len(rows)}**.", "",
            "Historical sources and their reviews are retained separately from the",
            "successor composition; new source-qualified requirements do not inherit",
            "historical implementation claims.",
            f"Successor files: **{successor['pinnedFiles']}**. "
            f"Successor normative documents: **{successor['normativeDocuments']}**. "
            f"Selected informative designs: **{successor['selectedDesignDocuments']}**. "
            f"Individually selected normative blocks: **{successor.get('selectedBlocks', 0)}**.", "",
            "A selected informative design is an implementation target, not an adopted",
            "standard. Its obligations still require explicit semantic review.", "",
            "The successor manifest in `eng/specification/successors.json` identifies",
            "the repository, immutable commit, exact file bytes and composition role.",
            "`eng/specification/scope.json` and `eng/specification-lock.json` pin its",
            "hash. The API and Media Endpoint drafts come from PRs #715 and #716.",
            "The OpenUSD model comes from #571 and the HTTP view indicators from #873.", "",
            "Run `python eng\\specification\\freeze_successors.py` to reacquire the",
            "explicitly pinned sources. It refuses to overwrite changed evidence.",
            "Ordinary `verify`, `generate` and `check` operations use retained bytes",
            "without network access. Changing the source set requires renewed review;",
            "it does not transfer historical qualification to a successor.", "",
        ]
    else:
        lines += [
            f"Pinned source files: **{lock['fileCount']}**. "
            f"Normative documents: **{len(lock['normative'])}**. "
            f"Extracted blocks: **{len(rows)}**.", "",
        ]
    lines += [
        "| Family | Blocks | Reviewed | Qualified |",
        "| --- | ---: | ---: | ---: |",
    ]
    for owner, count in sorted(counts.items()):
        lines.append(f"| {owner} | {count} | {reviewed[owner]} | {qualified[owner]} |")
    lines += [
        "", "## Artifacts and procedural coverage", "",
        "The source lock inventories model documents, derived JSON Schema/JSON",
        "Structure/Avro/OpenAPI artifacts, mapping/OCI schemas, and deterministic",
        "examples as well as prose. Their required behavior must be mapped to",
        "concrete public tests; file presence or a successful build is not coverage.", "",
        "The ledger retains explicit review and implementation fields. Do not replace",
        "unreviewed/pending values with claims generated from a test count. Native",
        "evidence must identify actual report bytes and the tested framework/RID.", "",
        "The release command deliberately fails until semantic coverage and every",
        "applicable requirement's execution evidence have been qualified.", "",
    ]
    return "\n".join(lines).encode("utf-8")


def accounting(ledger: dict[str, Any], lock: dict[str, Any]) -> dict[str, Any]:
    rows = ledger.get("requirements")
    if (
        not isinstance(ledger, dict)
        or type(ledger.get("schemaVersion")) is not int
        or ledger["schemaVersion"] != 1
        or type(ledger.get("semanticCoverageReviewed")) is not bool
        or not isinstance(rows, list)
    ):
        raise SpecificationError("Invalid requirement ledger for accounting.")

    owners = sorted(set(lock["normative"].values()) | {row.get("owner", "") for row in rows})
    by_owner: dict[str, dict[str, int]] = {
        owner: {
            "requirements": 0,
            "dispositioned": 0,
            "reviewed": 0,
            "informative": 0,
            "implemented": 0,
            "qualified": 0,
            "testMapped": 0,
            "nativeEvidenceMapped": 0,
            "qualificationGaps": 0,
        }
        for owner in owners if owner
    }
    totals = {
        "requirements": 0,
        "dispositioned": 0,
        "reviewed": 0,
        "informative": 0,
        "implemented": 0,
        "qualified": 0,
        "testMapped": 0,
        "nativeEvidenceMapped": 0,
        "qualificationGaps": 0,
    }
    for row in rows:
        validate_review(row)
        owner = row["owner"]
        bucket = by_owner.setdefault(owner, {key: 0 for key in totals})
        implementation = row["implementation"]
        review = row["review"]
        status = implementation["status"]
        for target in (bucket, totals):
            target["requirements"] += 1
            if review["status"] != "unreviewed":
                target["dispositioned"] += 1
            if review["status"] == "reviewed":
                target["reviewed"] += 1
            if review["status"] == "informative":
                target["informative"] += 1
            if status == "implemented":
                target["implemented"] += 1
            if status == "qualified":
                target["qualified"] += 1
            if implementation["testIds"]:
                target["testMapped"] += 1
            if implementation["nativeEvidence"]:
                target["nativeEvidenceMapped"] += 1
            if review["status"] != "informative" and status != "qualified":
                target["qualificationGaps"] += 1

    result = {
        "schemaVersion": 1,
        "baselineManifestSha256": ledger["baselineManifestSha256"],
        "correctionsSha256": ledger.get("correctionsSha256"),
        "semanticCoverageReviewed": ledger["semanticCoverageReviewed"],
        "pinnedFiles": lock["fileCount"],
        "normativeDocuments": len(lock["normative"]),
        "totals": totals,
        "byOwner": by_owner,
    }
    if "successorInventory" in lock:
        result["successorsSha256"] = ledger.get("successorsSha256")
        result["successorInventory"] = lock["successorInventory"]
        result["historicalRequirements"] = sum("sourceId" not in row["source"] for row in rows)
        result["successorRequirements"] = sum("sourceId" in row["source"] for row in rows)
    return result


def source_version_is_alpha(root: Path) -> bool:
    """True only when root/version.json declares an explicit `-alpha`/`-alpha.N` prerelease.

    This is the sole, narrowly-scoped, maintainer-approved exception to the
    specification qualification gate (see docs/releasing.md). It fails closed:
    a missing, oversized or malformed version file is never treated as alpha.
    """
    path = root / VERSION_FILE
    try:
        if not path.is_file():
            return False
        document = read_json(path)
    except (OSError, UnicodeError, json.JSONDecodeError, SpecificationError):
        return False
    value = document.get("version") if isinstance(document, dict) else None
    return isinstance(value, str) and ALPHA_PRERELEASE.fullmatch(value) is not None


def check_native_release_evidence(root: Path, row: dict[str, Any]) -> None:
    cells: set[tuple[str, str]] = set()
    for evidence in row["implementation"]["nativeEvidence"]:
        report = contained(root, evidence["report"])
        receipt = read_verified_json(
            report, evidence["sha256"], f"Native report is missing or changed: {row['id']}"
        )
        if (
            not isinstance(receipt, dict)
            or type(receipt.get("schemaVersion")) is not int
            or receipt["schemaVersion"] != 1
            or receipt.get("framework") != evidence["framework"]
            or receipt.get("rid") != evidence["rid"]
            or receipt.get("nativeExecutable") is not True
            or receipt.get("failedTestIds") != []
            or receipt.get("skippedTestIds") != []
            or not isinstance(receipt.get("passedTestIds"), list)
            or any(not isinstance(test, str) for test in receipt["passedTestIds"])
            or not set(row["implementation"]["testIds"]).issubset(receipt["passedTestIds"])
        ):
            raise SpecificationError(f"Native execution receipt is invalid: {row['id']}")
        cells.add((evidence["framework"], evidence["rid"]))
    if cells != {(framework, rid) for framework in FRAMEWORKS for rid in RIDS}:
        raise SpecificationError(f"Native execution cells are incomplete: {row['id']}")
    raise SpecificationError(
        f"Native execution receipts are not source-bound or release-qualified: {row['id']}"
    )


def selected_release_rows(root: Path, ledger: dict[str, Any], lock: dict[str, Any],
                          *, scope_sha256: str | None = None) -> Iterator[dict[str, Any]]:
    scope = load_scope(root, expected_sha256=scope_sha256)
    if (
        not isinstance(lock, dict)
        or any(lock.get(key) != scope.get(key) for key in SCOPE_LOCK_KEYS)
        or ledger.get("baselineManifestSha256") != scope.get("baselineManifestSha256")
        or ledger.get("successorsSha256") != scope.get("successorsSha256")
    ):
        raise SpecificationError("The release ledger does not match the selected source scope.")
    semantic_path = contained(root, SEMANTIC_OBLIGATIONS.as_posix())
    semantic_hash = sha256(read_json_bytes(semantic_path)) if semantic_path.exists() else None
    if ledger.get("semanticObligationsSha256") != semantic_hash:
        raise SpecificationError("The release ledger does not match the supplemental obligation inventory.")
    superseded_paths = {
        source["path"] for source in successor_sources(root, scope)
        if source["role"] == "normative" and source["path"] in scope["normative"]
    }
    for row in ledger["requirements"]:
        validate_review(row)
        source = row.get("source")
        if not isinstance(source, dict) or not isinstance(source.get("path"), str) or not source["path"]:
            raise SpecificationError(f"Requirement source is invalid: {row.get('id')}")
        if source["path"] in superseded_paths:
            if "sourceId" in source:
                raise SpecificationError(f"Successor requirement uses a historical path: {row['id']}")
            continue
        yield row


def release_status(root: Path, ledger: dict[str, Any], lock: dict[str, Any]) -> dict[str, Any]:
    combined = accounting(ledger, lock)
    rows = list(selected_release_rows(root, ledger, lock))
    selected = accounting({**ledger, "requirements": rows}, lock)
    combined["releaseScope"] = {
        "supersededRequirements": combined["totals"]["requirements"] - len(rows),
        "totals": selected["totals"],
        "byOwner": selected["byOwner"],
    }
    return combined


def report_semantic_review_gaps(root: Path, ledger: dict[str, Any], lock: dict[str, Any]) -> None:
    selected = release_status(root, ledger, lock)["releaseScope"]
    totals = selected["totals"]
    applicable = totals["requirements"] - totals["informative"]
    unreviewed = applicable - totals["reviewed"]
    awaiting_implementation = applicable - totals["implemented"] - totals["qualified"]
    print(
        f"Selected scope: {unreviewed} unreviewed, {awaiting_implementation} awaiting implementation, "
        f"{totals['qualificationGaps']} awaiting qualification ({applicable} applicable).",
        file=sys.stderr,
    )
    pending = [
        (counts["requirements"] - counts["informative"] - counts["implemented"] - counts["qualified"], owner)
        for owner, counts in selected["byOwner"].items()
    ]
    owners = [f"{owner}={count}" for count, owner in sorted(pending, key=lambda gap: (-gap[0], gap[1])) if count]
    if owners:
        print("Awaiting implementation by owner: " + ", ".join(owners), file=sys.stderr)


def check_native_release_matrix(root: Path, cells: list[tuple[str, str, Path]], ledger_sha256: str,
                                supplemental_cells: list[tuple[str, str, Path]] | None = None) -> None:
    expected = {(framework, rid) for framework in FRAMEWORKS for rid in RIDS}
    if len(cells) != len(expected) or {(framework, rid) for framework, rid, _ in cells} != expected:
        raise SpecificationError("Release evidence needs exactly one native run for each framework and RID.")
    if not supplemental_cells or len(supplemental_cells) != len(expected) or {
        (framework, rid) for framework, rid, _ in supplemental_cells
    } != expected:
        raise SpecificationError("Release evidence needs exactly one supplemental run for each framework and RID.")
    command = [sys.executable, str(root / "eng" / "run_native_suites.py"),
               "verify-observed-matrix", "--require-requirement-coverage", "--expected-ledger-sha256", ledger_sha256]
    for framework, rid, run in cells:
        command.extend(("--cell", framework, rid, str(run.resolve())))
    for framework, rid, run in supplemental_cells:
        command.extend(("--supplemental-cell", framework, rid, str(run.resolve())))
    result = subprocess.run(command, cwd=root, capture_output=True, text=True, encoding="utf-8", check=False,
                            env=os.environ | {"PYTHONIOENCODING": "utf-8"})
    if result.returncode:
        detail = result.stderr.strip() or f"Verifier exited with status {result.returncode}."
        raise SpecificationError(f"Native release matrix did not verify: {detail}")


def release_check(root: Path, ledger: dict[str, Any], *, alpha: bool = False,
                  native_cells: list[tuple[str, str, Path]] | None = None,
                  supplemental_cells: list[tuple[str, str, Path]] | None = None) -> None:
    if supplemental_cells is not None and native_cells is None:
        raise SpecificationError("Supplemental native evidence requires the generic matrix.")
    if ledger.get("semanticCoverageReviewed") is not True and not alpha:
        raise SpecificationError("Semantic coverage review is incomplete.")
    rows = ledger.get("requirements")
    if not isinstance(rows, list) or not rows:
        raise SpecificationError("A release requires a nonempty requirement inventory.")
    if alpha:
        if native_cells is not None:
            raise SpecificationError("The alpha exception cannot be combined with native release matrix evidence.")
        # The approved alpha exception still requires a structurally valid ledger.
        for row in rows:
            validate_review(row)
        return
    selected_count = applicable_count = 0
    acceptable = {"qualified"} if native_cells is None else {"implemented", "qualified"}
    for row in selected_release_rows(root, ledger, read_json(root / LOCK)):
        selected_count += 1
        if row["review"]["status"] == "informative":
            continue
        applicable_count += 1
        if row["review"]["status"] != "reviewed" or row["implementation"]["status"] not in acceptable:
            label = "qualified" if native_cells is None else "reviewed and implemented"
            raise SpecificationError(f"Requirement is not {label}: {row['id']}")
        if native_cells is None:
            check_native_release_evidence(root, row)
        elif row["implementation"]["nativeEvidence"]:
            raise SpecificationError(f"Detached matrix evidence cannot be combined with ledger receipts: {row['id']}")
    if selected_count == 0:
        raise SpecificationError("A release requires a nonempty selected requirement inventory.")
    if applicable_count == 0:
        raise SpecificationError("A stable release requires at least one applicable selected requirement.")
    if native_cells is not None:
        check_native_release_matrix(root, native_cells, sha256(encoded(ledger)), supplemental_cells)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=("import", "verify", "generate", "check", "release", "status"))
    parser.add_argument("--snapshot", type=Path)
    parser.add_argument("--retire-superseded", action="store_true",
                        help="Generate only: archive requirements whose retained successor source is now review-only.")
    parser.add_argument("--strict", action="store_true",
                        help="Release only: apply stable qualification checks even to an alpha version.")
    parser.add_argument("--native-cell", action="append", nargs=3, metavar=("FRAMEWORK", "RID", "RUN"),
                        help="Strict release only: verify a detached, retained native suite cell.")
    parser.add_argument("--supplemental-cell", action="append", nargs=3, metavar=("FRAMEWORK", "RID", "RUN"),
                        help="Strict release only: verify the separate OPC UA and sample suites.")
    args = parser.parse_args(argv)
    try:
        if args.retire_superseded and args.operation != "generate":
            raise SpecificationError("--retire-superseded requires generate.")
        if args.strict and args.operation != "release":
            raise SpecificationError("--strict requires release.")
        if args.native_cell is not None and not (args.operation == "release" and args.strict):
            raise SpecificationError("--native-cell requires release --strict.")
        if args.supplemental_cell is not None and args.native_cell is None:
            raise SpecificationError("--supplemental-cell requires --native-cell.")
        if args.operation == "import":
            if args.snapshot is None:
                raise SpecificationError("Import requires --snapshot.")
            import_snapshot(ROOT, args.snapshot)
        lock = verify_corpus(ROOT)
        if args.operation != "verify":
            ledger = generate_ledger(ROOT, lock, retire_superseded=args.retire_superseded)
            if args.operation == "status":
                sys.stdout.buffer.write(encoded(release_status(ROOT, ledger, lock)))
                return 0
            check = args.operation in {"check", "release"}
            write_output(ROOT / LEDGER, encoded(ledger), check)
            write_output(ROOT / REPORT, render_report(ledger, lock), check)
            if args.operation == "release":
                alpha = not args.strict and source_version_is_alpha(ROOT)
                if alpha:
                    print(
                        "ALPHA PRERELEASE EXCEPTION: version.json declares an explicit "
                        "-alpha prerelease; specification qualification and native-evidence "
                        "enforcement are not required for this release. "
                        "See docs/releasing.md#alpha-prerelease-exception.",
                        file=sys.stderr,
                    )
                cells = None if args.native_cell is None else [
                    (framework, rid, Path(run)) for framework, rid, run in args.native_cell
                ]
                if not alpha and ledger["semanticCoverageReviewed"] is not True:
                    report_semantic_review_gaps(ROOT, ledger, lock)
                supplemental = None if args.supplemental_cell is None else [
                    (framework, rid, Path(run)) for framework, rid, run in args.supplemental_cell
                ]
                release_check(ROOT, ledger, alpha=alpha, native_cells=cells, supplemental_cells=supplemental)
        successor_count = lock.get("successorInventory", {}).get("pinnedFiles", 0)
        print(
            f"Specification {args.operation}: {lock['fileCount']} historical and "
            f"{successor_count} successor pinned files verified. "
            "This is provenance consistency, not implemented conformance."
        )
        return 0
    except (SpecificationError, OSError, UnicodeError, json.JSONDecodeError) as error:
        print(f"Specification error: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
