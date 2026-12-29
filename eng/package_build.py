#!/usr/bin/env python3
# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Build exact-version CI artifacts without release qualification or publishing authority."""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from typing import Any
import xml.etree.ElementTree as ET
import zipfile


ROOT = Path(__file__).resolve().parents[1]
inventory_spec = importlib.util.spec_from_file_location(
    "_package_build_inventory", ROOT / "eng" / "check_packages.py"
)
assert inventory_spec is not None and inventory_spec.loader is not None
inventory = importlib.util.module_from_spec(inventory_spec)
sys.modules[inventory_spec.name] = inventory
inventory_spec.loader.exec_module(inventory)

xml_spec = importlib.util.spec_from_file_location(
    "_package_build_safe_xml", ROOT / "eng" / "specification" / "safe_xml.py"
)
assert xml_spec is not None and xml_spec.loader is not None
safe_xml = importlib.util.module_from_spec(xml_spec)
xml_spec.loader.exec_module(safe_xml)

REPOSITORY = "marcschier/xregistry-dotnet"
REPOSITORY_URL = f"https://github.com/{REPOSITORY}"
COMMIT = re.compile(r"[0-9a-f]{40}")
VERSION = re.compile(
    r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)"
    r"(?:-([0-9a-z-]+(?:\.[0-9a-z-]+)*))?"
)
MAX_JSON = 32 * 1024 * 1024
MAX_NUSPEC_BYTES = 1024 * 1024
MAX_ASSET_BYTES = 64 * 1024 * 1024
ASSET_READ_CHUNK_BYTES = 1024 * 1024


def require(condition: bool, message: str) -> None:
    if not condition:
        raise ValueError(message)


def version(value: Any) -> str:
    require(isinstance(value, str) and 0 < len(value) <= 64, "Explicit version is required (1-64 characters).")
    match = VERSION.fullmatch(value)
    require(match is not None, "Version must be canonical lowercase SemVer, without v, whitespace or build metadata.")
    require(all(int(part) <= 2147483647 for part in match.groups()[:3]), "Version component exceeds NuGet's integer limit.")
    if match[4] is not None:
        require(
            all(not part.isdigit() or part == "0" or not part.startswith("0") for part in match[4].split(".")),
            "Numeric prerelease identifiers must not have leading zeroes.",
        )
    return value


def json_bytes(raw: bytes) -> Any:
    require(len(raw) <= MAX_JSON, "JSON byte limit exceeded.")
    return json.loads(
        raw.decode("utf-8"),
        object_pairs_hook=inventory.unique_object,
        parse_constant=inventory.invalid_constant,
    )


def no_link(path: Path) -> None:
    for part in (path, *path.parents):
        junction = getattr(part, "is_junction", None)
        require(not part.is_symlink() and not (junction is not None and junction()), f"Links are forbidden: {path.name}")


def file_hash(path: Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def checked(command: list[str], root: Path = ROOT, *, capture: bool = False, timeout: int = 120) -> bytes:
    try:
        result = subprocess.run(
            command, cwd=root, check=False, capture_output=capture, timeout=timeout,
        )
    except subprocess.TimeoutExpired as error:
        raise ValueError(f"{command[0]} timed out.") from error
    require(result.returncode == 0, f"{command[0]} failed (exit {result.returncode}).")
    return result.stdout if capture else b""


def source_version(root: Path, requested: str | None = None) -> str:
    declared = json_bytes((root / "version.json").read_bytes())
    current = version(declared.get("version"))
    selected = version(requested) if requested is not None else current
    require(selected == current, "An explicit package version must match version.json.")
    return selected


def source_commit(root: Path) -> str:
    prefix = checked(["git", "rev-parse", "--show-prefix"], root, capture=True)
    require(not prefix.strip(), "Package source must be the Git worktree root.")
    status = checked([
        "git", "--no-optional-locks", "status", "--porcelain=v1",
        "--untracked-files=normal", "--ignore-submodules=none", "-z",
    ], root, capture=True)
    require(not status, "Package builds require a clean source worktree.")
    commit = checked(["git", "rev-parse", "--verify", "HEAD"], root, capture=True).decode("ascii").strip()
    require(COMMIT.fullmatch(commit) is not None, "A package build needs a real source commit.")
    return commit


class NuspecTreeBuilder(ET.TreeBuilder):
    def __init__(self) -> None:
        super().__init__()
        self.metadata_default_namespaces: dict[ET.Element, str] = {}
        self._default_namespaces = [""]
        self._pending_default_namespace: str | None = None

    def start_ns(self, prefix: str | None, uri: str | None) -> None:
        if not prefix:
            self._pending_default_namespace = uri or ""

    def start(self, tag: str, attrs: dict[str, str]) -> ET.Element:
        namespace = self._pending_default_namespace
        if namespace is None:
            namespace = self._default_namespaces[-1]
        self._pending_default_namespace = None
        self._default_namespaces.append(namespace)
        node = super().start(tag, attrs)
        if tag.rsplit("}", 1)[-1] == "metadata":
            self.metadata_default_namespaces[node] = namespace
        return node

    def end(self, tag: str) -> ET.Element:
        node = super().end(tag)
        self._default_namespaces.pop()
        return node


def nuspec_identity_fields(document: ET.Element, builder: NuspecTreeBuilder) -> dict[str, ET.Element]:
    require(document.tag.rsplit("}", 1)[-1] == "package", "Nuspec root must be a package.")
    namespace = document.tag[:-len("package")]
    metadata = [node for node in document if node.tag.rsplit("}", 1)[-1].casefold() == "metadata"]
    require(
        len(metadata) == 1 and metadata[0].tag == namespace + "metadata",
        "Nuspec must contain exactly one metadata element in the package namespace.",
    )
    expected_default_namespace = namespace[1:-1] if namespace else ""
    require(
        builder.metadata_default_namespaces.get(metadata[0]) == expected_default_namespace,
        "Nuspec metadata default namespace must match the package namespace.",
    )
    fields = {}
    for name in ("id", "version", "repository"):
        matches = [node for node in metadata[0] if node.tag.rsplit("}", 1)[-1].casefold() == name]
        require(
            len(matches) == 1 and matches[0].tag == namespace + name,
            f"Nuspec must contain exactly one {name} element in the package namespace.",
        )
        fields[name] = matches[0]
    require(len(fields["id"]) == 0 and len(fields["version"]) == 0,
            "Nuspec id and version must contain only text.")
    repository = fields["repository"]
    require(len(repository) == 0 and not (repository.text or "").strip(),
            "Nuspec repository must not contain text or child elements.")
    return fields


def read_nuspec_fields(archive: zipfile.ZipFile) -> dict[str, ET.Element]:
    manifests = [entry for entry in archive.infolist() if entry.filename.endswith(".nuspec")]
    require(len(manifests) == 1, "Each NuGet archive needs one nuspec.")
    manifest = manifests[0]
    require(0 < manifest.file_size <= MAX_NUSPEC_BYTES, "Nuspec byte limit exceeded or file is empty.")
    with archive.open(manifest) as stream:
        raw = stream.read(MAX_NUSPEC_BYTES + 1)
    require(0 < len(raw) <= MAX_NUSPEC_BYTES, "Nuspec byte limit exceeded or file is empty.")
    require(b"<!DOCTYPE" not in raw.upper() and b"<!ENTITY" not in raw.upper(), "Unsafe nuspec XML.")
    builder = NuspecTreeBuilder()
    try:
        document = safe_xml.parse(raw, tree_builder=builder)
    except safe_xml.UnsafeXmlError as error:
        raise ValueError("Unsafe nuspec XML.") from error
    except safe_xml.InvalidXmlError as error:
        raise ValueError(f"Nuspec is not well-formed XML: {error}") from error
    return nuspec_identity_fields(document, builder)


def verify_packages(output: Path, ids: tuple[str, ...], build_version: str, commit: str) -> list[dict]:
    expected = {f"{name}.{build_version}.{suffix}" for name in ids for suffix in ("nupkg", "snupkg")}
    actual = {p.name for p in output.iterdir() if p.is_file()}
    require(actual == expected, "The build must produce exactly the package/symbol pairs in the inventory.")
    entries = []
    for name in sorted(expected):
        path = output / name
        with zipfile.ZipFile(path) as archive:
            fields = read_nuspec_fields(archive)
            package_id = fields["id"].text
            require(package_id in ids and fields["version"].text == build_version, "Wrong package ID or version.")
            require(name == f"{package_id}.{build_version}.{path.suffix[1:]}", "Package filename/identity mismatch.")
            repository = fields["repository"]
            require(repository.get("commit") == commit and repository.get("url") == REPOSITORY_URL,
                    "Package source provenance does not match this checkout.")
            extension = "dll" if path.suffix == ".nupkg" else "pdb"
            for framework in inventory.LIBRARY_FRAMEWORKS:
                asset = f"lib/{framework}/{package_id}.{extension}"
                matching = [member for member in archive.infolist() if member.filename == asset]
                require(len(matching) == 1 and 0 < matching[0].file_size <= MAX_ASSET_BYTES,
                        f"Package {name} must contain exactly one nonempty {asset} within the asset byte limit.")
                size = 0
                with archive.open(matching[0]) as stream:
                    while chunk := stream.read(min(ASSET_READ_CHUNK_BYTES, MAX_ASSET_BYTES + 1 - size)):
                        size += len(chunk)
                        require(size <= MAX_ASSET_BYTES, f"Package {name} exceeds the asset byte limit: {asset}.")
                require(size == matching[0].file_size,
                        f"Package {name} has an asset size different from its header: {asset}.")
        entries.append({"name": name, "bytes": path.stat().st_size, "sha256": file_hash(path)})
    return entries


def build(root: Path, output: Path, requested: str | None = None) -> dict:
    commit = source_commit(root)
    build_version = source_version(root, requested)
    branch = os.environ.get("GITHUB_REF") or checked(
        ["git", "symbolic-ref", "--quiet", "HEAD"], root, capture=True).decode().strip()
    projects = [p for p in inventory.load_inventory(root / "eng" / "packages.json", root) if not p.sample]
    ids = tuple(p.name for p in projects)
    require(output.resolve().is_relative_to((root / "artifacts").resolve()), "Package output must stay under artifacts.")
    no_link(output)
    output.mkdir(parents=True, exist_ok=False)
    for project in projects:
        checked([
            "dotnet", "pack", str(project.path), "-c", "Release", "--no-restore", "--nologo", "-v", "minimal",
            "-o", str(output), f"-p:PackageVersion={build_version}", f"-p:Version={build_version}",
            f"-p:RepositoryCommit={commit}", f"-p:RepositoryBranch={branch}",
            "-p:PublicRelease=true", "-p:ContinuousIntegrationBuild=true",
        ], root, timeout=600)
        require(source_commit(root) == commit, "Source revision changed during package build.")
    files = verify_packages(output, ids, build_version, commit)
    require(source_commit(root) == commit, "Source revision changed during package build.")
    report = {
        "schemaVersion": 1, "kind": "ci-package-build", "releaseQualified": False,
        "version": build_version, "repository": REPOSITORY, "commit": commit, "ref": branch,
        "files": files,
    }
    (output / "package-build.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    return report


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version")
    parser.add_argument("--output", type=Path, default=ROOT / "artifacts" / "ci-packages")
    args = parser.parse_args()
    try:
        result = build(ROOT, args.output, args.version)
    except (ValueError, OSError, KeyError, zipfile.BadZipFile, ET.ParseError, subprocess.SubprocessError) as error:
        print(f"Package build failed: {error}", file=sys.stderr)
        return 1
    print(f"Built {len(result['files']) // 2} exact-version package/symbol pairs at {args.output}; no publication or release qualification.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
