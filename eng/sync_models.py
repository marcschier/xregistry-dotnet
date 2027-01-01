#!/usr/bin/env python3
# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Copy and verify the model resources from the already pinned source corpus."""

from __future__ import annotations

import argparse
import importlib.util
from pathlib import Path
import re
import sys


ROOT = Path(__file__).resolve().parent.parent
SPEC = importlib.util.spec_from_file_location(
    "xregistry_specification", ROOT / "eng" / "specification" / "manage.py"
)
assert SPEC is not None and SPEC.loader is not None
source_tool = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(source_tool)

MODELS = {
    "core": "core/model.json",
    "endpoint": "endpoint/model.json",
    "message": "message/model.json",
    "schema": "schema/model.json",
    "cloudevents": "cloudevents/model.json",
    "registry": "workingdrafts/models/registry/model.json",
    "openusd": "workingdrafts/models/openusd/model.json",
}
DRAFT_MODELS = "eng/draft-models.json"
SUCCESSOR_MODELS = {"registry": "pr571-351e3fb1", "openusd": "pr571-351e3fb1"}
HTTP_SELECTOR_MODELS = {
    "http-endpoint-model": "endpoint/model.json",
    "http-message-model": "message/model.json",
    "http-media-endpoint-source": "workingdrafts/models/media-endpoints/sources/endpoint-model.source.json",
    "http-media-message-source": "workingdrafts/models/media-endpoints/sources/message-model.source.json",
}
HTTP_SELECTOR_SOURCE = "pr571-a1da400e"
MESSAGE_SOURCE = "pr867-7d0f7a8b"


def message_protocols(model: dict) -> dict:
    return model["groups"]["messagegroups"]["resources"]["messages"]["attributes"]["protocol"]["ifvalues"]


def compose_message_model(base: bytes, selected: bytes) -> bytes:
    model = source_tool.parse_json_bytes(base)
    upstream = source_tool.parse_json_bytes(selected)
    try:
        protocols = message_protocols(model)
        for name, branch in message_protocols(upstream).items():
            current = branch["siblingattributes"]["protocoloptions"]["attributes"]
            target = protocols[name]["siblingattributes"]["protocoloptions"]
            # Keep native declaration records opaque until the Message validator sees the authored JSON.
            for key, old in target["attributes"].items():
                if key in current and old["type"] == "any":
                    current[key] = old
                elif key in current and old.get("item", {}).get("type") == "any" and "item" in current[key]:
                    current[key]["item"] = old["item"]
            target["attributes"] = current
        query = protocols["HTTP"]["siblingattributes"]["protocoloptions"]["attributes"]["query"]
        if query["type"] != "array" or query["item"]["type"] != "object":
            raise source_tool.SpecificationError("Unexpected Message HTTP query source shape.")
        query["item"] = {"type": "any"}
    except (KeyError, TypeError) as error:
        raise source_tool.SpecificationError("Invalid Message protocol source models.") from error
    return source_tool.encoded(model)


def synchronize(root: Path, check: bool) -> int:
    lock = source_tool.verify_corpus(root)
    records = source_tool.source_records(lock)
    corrections, correction_hash = source_tool.correction_snapshot(root, records)
    directory = root / "src" / "XRegistry.Models" / "Resources"
    expected: dict[str, bytes] = {}
    successors = source_tool.successor_sources(root, lock)
    if "LICENSE" in MODELS:
        raise source_tool.SpecificationError("Pinned model resource name conflicts: LICENSE")
    for name, path in {**MODELS, "LICENSE": "LICENSE"}.items():
        if path not in records:
            raise source_tool.SpecificationError(f"The pinned model is missing: {path}")
        filename = name if name == "LICENSE" else name + ".json"
        expected[filename], _ = source_tool.active_source(root, path, records, corrections=corrections)
        if name in SUCCESSOR_MODELS:
            source_id = SUCCESSOR_MODELS[name]
            selected = next((entry for entry in successors
                if entry["sourceId"] == source_id and entry["path"] == path and entry["kind"] == "artifact"), None)
            if selected is None:
                raise source_tool.SpecificationError(f"The selected successor model is missing: {source_id}/{path}")
            expected[filename] = source_tool.verify_source(root, selected["file"], selected)
        if name == "message":
            message_source = next((entry for entry in successors
                if entry["sourceId"] == MESSAGE_SOURCE and entry["path"] == path
                and entry["kind"] == "artifact"), None)
            if message_source is None:
                raise source_tool.SpecificationError("The selected Message protocol source is missing.")
            expected[filename] = compose_message_model(expected[filename],
                source_tool.verify_source(root, message_source["file"], message_source))
    occupied = {filename.casefold() for filename in expected}
    if len(occupied) != len(expected):
        raise source_tool.SpecificationError("Pinned model resource names conflict case-insensitively.")
    for name, path in HTTP_SELECTOR_MODELS.items():
        filename = name + ".json"
        if filename.casefold() in occupied:
            raise source_tool.SpecificationError(f"Selected model resource name conflicts: {filename}")
        selected = next((entry for entry in successors
            if entry["sourceId"] == HTTP_SELECTOR_SOURCE and entry["path"] == path and entry["kind"] == "artifact"), None)
        if selected is None:
            raise source_tool.SpecificationError(
                f"The selected HTTP selector model is missing: {HTTP_SELECTOR_SOURCE}/{path}")
        expected[filename] = source_tool.verify_source(root, selected["file"], selected)
        occupied.add(filename.casefold())
    draft_manifest_path = source_tool.contained(root, DRAFT_MODELS)
    draft_manifest_bytes = source_tool.read_json_bytes(draft_manifest_path)
    draft_manifest = source_tool.parse_json_bytes(draft_manifest_bytes)
    if (
        not isinstance(draft_manifest, dict)
        or set(draft_manifest) != {"schemaVersion", "models"}
        or type(draft_manifest["schemaVersion"]) is not int
        or draft_manifest["schemaVersion"] != 1
        or not isinstance(draft_manifest["models"], dict)
    ):
        raise source_tool.SpecificationError("Invalid working-draft model source manifest.")
    for name, entry in draft_manifest["models"].items():
        if (
            not isinstance(name, str)
            or not re.fullmatch(r"[a-z][a-z0-9-]*", name)
            or not isinstance(entry, dict)
            or set(entry) != {"sourceRepository", "sourceCommit", "sourcePath", "file", "sha256"}
            or not isinstance(entry["sourceRepository"], str)
            or re.fullmatch(r"https://github\.com/[A-Za-z0-9-]+/[A-Za-z0-9._-]+", entry["sourceRepository"]) is None
            or not isinstance(entry["sourceCommit"], str)
            or not re.fullmatch(r"[a-f0-9]{40}", entry["sourceCommit"])
            or not isinstance(entry["sourcePath"], str)
            or "\\" in entry["sourcePath"]
            or not entry["sourcePath"].startswith("workingdrafts/")
            or not entry["sourcePath"].endswith(".json")
            or not isinstance(entry["file"], str)
            or not entry["file"].startswith("tests/Conformance/DraftSources/")
            or not isinstance(entry["sha256"], str)
            or not re.fullmatch(r"[a-f0-9]{64}", entry["sha256"])
        ):
            raise source_tool.SpecificationError(f"Invalid working-draft model provenance: {name}")
        filename = name + ".json"
        if filename.casefold() in occupied:
            raise source_tool.SpecificationError(f"Working-draft model resource name conflicts: {filename}")
        source_tool.contained(root, entry["sourcePath"])
        source_path = source_tool.contained(root, entry["file"])
        if not source_path.is_file():
            raise source_tool.SpecificationError(f"Working-draft model source is missing: {entry['file']}")
        data = source_tool.read_json_bytes(source_path)
        if source_tool.sha256(data) != entry["sha256"]:
            raise source_tool.SpecificationError(f"Working-draft model source hash mismatch: {entry['file']}")
        expected[filename] = data
        occupied.add(filename.casefold())
    source_tool.verify_correction_manifest(root, correction_hash)
    if directory.exists():
        actual = {path.name for path in directory.iterdir()}
        if actual - expected.keys():
            raise source_tool.SpecificationError("The model resource directory contains unclassified files.")
    try:
        current_manifest = source_tool.read_json_bytes(source_tool.contained(root, DRAFT_MODELS))
    except FileNotFoundError as error:
        raise source_tool.SpecificationError(
            "The working-draft model manifest changed during synchronization."
        ) from error
    if current_manifest != draft_manifest_bytes:
        raise source_tool.SpecificationError(
            "The working-draft model manifest changed during synchronization."
        )
    for filename, data in expected.items():
        path = source_tool.contained(directory, filename)
        source_tool.write_output(path, data, check)
    return len(draft_manifest["models"])


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true")
    args = parser.parse_args(argv)
    try:
        draft_count = synchronize(ROOT, args.check)
    except (source_tool.SpecificationError, OSError, UnicodeError, ValueError) as error:
        print(f"Built-in model resource error: {error}", file=sys.stderr)
        return 1
    print(f"Verified {len(MODELS)} pinned and {draft_count} draft model resources plus their retained license.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
