# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Project the frozen OCI example into the selected Core model, without editing the corpus."""

from __future__ import annotations

import hashlib
import json
from pathlib import Path


# Independently pinned by XRegistry.Oci.Tests/AuthoredCapture.cs.
ROOTS = {
    "offline": "sha256:e614a981e2c52d9e4cb40b7765ee5c59333b3efa34094911dd08ec0bf76aa118",
    "linked": "sha256:dde0a57e2af30a9cb7d068e0053b7f7ac4f713b1cc98772a5dbcc5e704a13eb4",
}


def current_model_overlay(source: Path) -> dict[str, tuple[str, bytes]]:
    """Return input-relative path -> (output-relative path, bytes) for the changed files only."""
    changes = {}

    def encode(value: dict) -> bytes:
        return json.dumps(value, ensure_ascii=False, separators=(",", ":")).encode()

    def read(descriptor: dict) -> tuple[str, dict]:
        digest = descriptor["digest"]
        if not digest.startswith("sha256:") or len(digest) != 71 or not all(c in "0123456789abcdef" for c in digest[7:]):
            raise ValueError("Invalid OCI fixture digest.")
        path = "layout/blobs/sha256/" + digest[7:]
        data = (source / path).read_bytes()
        if len(data) != descriptor["size"] or hashlib.sha256(data).hexdigest() != digest[7:]:
            raise ValueError(f"Changed OCI fixture blob: {path}")
        return path, json.loads(data)

    def replace(path: str, descriptor: dict, value: dict) -> None:
        data = encode(value)
        digest = hashlib.sha256(data).hexdigest()
        changes[path] = ("layout/blobs/sha256/" + digest, data)
        descriptor.update(digest="sha256:" + digest, size=len(data))

    index = json.loads((source / "layout/index.json").read_bytes())
    expected = json.loads((source / "expected.json").read_bytes())
    remaining = set(ROOTS)
    for entry in index["manifests"]:
        reference = entry["annotations"]["org.opencontainers.image.ref.name"]
        remaining.remove(reference)
        inventory = expected["roots"][reference]
        if any(entry[key] != inventory[key] for key in ("digest", "size")):
            raise ValueError("The frozen OCI entrypoint differs from its inventory.")
        root_path, root = read(entry)
        metadata = root["manifests"][0]
        manifest_path, manifest = read(metadata)
        config_path, record = read(manifest["config"])
        for group in record["entity"]["model"]["groups"].values():
            for resource in group["resources"].values():
                resource["metaattributes"]["xref"]["type"] = "url"
                if resource["hasdocument"]:
                    attributes = resource["attributes"]
                    attributes[resource["singular"] + "url"]["type"] = "uri"
                    attributes["documenturl"] = {"name": "documenturl", "readonly": True, "type": "uri"}
        replace(config_path, manifest["config"], record)
        replace(manifest_path, metadata, manifest)
        replace(root_path, entry, root)
        if entry["digest"] != ROOTS[reference]:
            raise ValueError(f"Unexpected current-model OCI root for {reference}.")
        inventory.update(digest=entry["digest"], size=entry["size"])
    if remaining:
        raise ValueError("Missing OCI fixture reference.")
    changes["layout/index.json"] = ("layout/index.json", encode(index))
    changes["expected.json"] = ("expected.json", encode(expected))
    return changes
