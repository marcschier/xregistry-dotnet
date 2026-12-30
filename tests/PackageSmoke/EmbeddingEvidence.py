# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

from __future__ import annotations

import argparse
from bisect import bisect_left
from collections import Counter
from collections.abc import Iterator
import hashlib
import importlib.util
import json
import os
from pathlib import Path, PurePath
import re
import shutil
import tempfile
from typing import NamedTuple
import zipfile


package_build_spec = importlib.util.spec_from_file_location(
    "_embedding_package_build", Path(__file__).resolve().parents[2] / "eng" / "package_build.py"
)
assert package_build_spec is not None and package_build_spec.loader is not None
package_build = importlib.util.module_from_spec(package_build_spec)
package_build_spec.loader.exec_module(package_build)

publish_spec = importlib.util.spec_from_file_location(
    "_embedding_native_publish", Path(__file__).resolve().parents[2] / "eng" / "specification" / "native_publish.py"
)
assert publish_spec is not None and publish_spec.loader is not None
native_publish = importlib.util.module_from_spec(publish_spec)
publish_spec.loader.exec_module(native_publish)

oci_spec = importlib.util.spec_from_file_location(
    "_embedding_oci_fixture", Path(__file__).resolve().parents[2] / "eng" / "oci_fixture.py"
)
assert oci_spec is not None and oci_spec.loader is not None
oci_fixture = importlib.util.module_from_spec(oci_spec)
oci_spec.loader.exec_module(oci_fixture)

PACKAGE_IDS = ("XRegistry", "XRegistry.Client", "XRegistry.Server",
               "XRegistry.AspNetCore", "XRegistry.Models", "XRegistry.Validation",
               "XRegistry.Storage.File", "XRegistry.Federation", "XRegistry.Bindings.File",
               "XRegistry.Bindings.Git", "XRegistry.Bindings.Oci", "XRegistry.Publication",
               "XRegistry.Publication.Server")
NATIVE_AOT_EXCLUDED_PACKAGE_IDS = ("XRegistry.Bindings.OpcUa", "XRegistry.Bindings.OpcUa.Server")
RESERVED_COMPONENT = re.compile(
    r"(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9\u00b9\u00b2\u00b3]|"
    r"LPT[1-9\u00b9\u00b2\u00b3])(?:\.|$)", re.IGNORECASE
)
LINK_REPARSE_TAGS = (0xA0000003, 0xA000000C)
MAX_RETAINED_JSON_BYTES = 32 * 1024 * 1024
ASCII_SQLITE = re.compile("sqlite", re.IGNORECASE | re.ASCII)
CASE_NAMES = json.loads(Path(__file__).with_name("EmbeddingCases.json").read_bytes())
RUNTIME_MEASUREMENTS = {
    "storageReopenedGeneration": 2, "storageAdapterGeneration": 2,
    "fileMappingDocumentBytes": 18, "fileOciDocumentBytes": 18,
    "gitVerifiedObjects": 11, "gitDocumentBytes": 11,
    "ociOfflineObjects": 99, "ociOfflineIndexes": 44, "ociOfflineManifests": 25,
    "ociOfflineConfigs": 25, "ociOfflineDocuments": 4,
    "ociLinkedObjects": 98, "ociLinkedIndexes": 44, "ociLinkedManifests": 25,
    "ociLinkedConfigs": 25, "ociLinkedDocuments": 3,
    "federationDocumentBytes": 15, "gitNativeModules": 0,
    "federationEscapedMetadataForms": 9, "federationEscapedDocumentForms": 6,
    "federationEscapedDocumentBytes": 90, "federationEscapedInvalidTargets": 6,
    "publicationChannelEpoch": 1, "publicationBundleObjects": 1,
    "wotRetainedContractRevision": 1, "wotRetainedViewBytes": 138,
    "rtspInterleavedPacketBytes": 16,
}


class EvidenceError(ValueError):
    pass


def require(condition: bool, message: str) -> None:
    if not condition:
        raise EvidenceError(message)


def forbidden_dependency(name: str) -> bool:
    lowered = name.lower()
    return (lowered.startswith(("opc.ua", "opcfoundation", "opcuanet", "tunit", "libgit2"))
            or "ua.netstandard" in lowered
            or lowered in ("newtonsoft.json", "dotnetrdf.core", "dotnetrdf"))


def forbidden_native_module(name: str) -> bool:
    lowered = name.lower()
    return forbidden_dependency(lowered) or lowered in ("git", "git.exe", "git.dll", "git2.dll")


def is_nonnegative_int64(value: object) -> bool:
    return type(value) is int and 0 <= value <= 9223372036854775807


def validate_report(report: dict, framework: str, rid: str, mode: str) -> None:
    require(isinstance(report, dict) and type(report.get("schemaVersion")) is int
            and report["schemaVersion"] == 2, "Unexpected report schema.")
    require(framework in ("net8.0", "net10.0", "net11.0")
            and rid in ("win-x64", "win-arm64", "linux-x64", "linux-arm64"),
            "The requested framework or runtime identifier is invalid.")
    require(report.get("scope") == "development-package-embedding"
            and report.get("releaseQualified") is False, "This is development evidence only.")
    require(report.get("framework") == framework and report.get("runtimeIdentifier") == rid,
            "The report does not describe the requested framework/native RID.")
    require(type(report.get("runtimeMajor")) is int
            and report["runtimeMajor"] == {"net8.0": 8, "net10.0": 10, "net11.0": 11}[framework]
            and report.get("os") == rid.partition("-")[0],
            "The measured runtime or OS does not match the requested framework/native RID.")
    architecture = {"x64": "X64", "arm64": "Arm64"}[rid.split("-")[1]]
    require(report.get("processArchitecture") == report.get("osArchitecture") == architecture,
            "Native host and process architectures must agree.")
    for field in ("dynamicCodeSupported", "dynamicCodeCompiled"):
        require(type(report.get(field)) is bool, "Runtime feature evidence is missing.")
    for field in ("jitCompiledMethodsAtStart", "jitCompiledMethodsAtEnd"):
        require(is_nonnegative_int64(report.get(field)), "JIT method-count evidence is missing.")
    for field in ("httpRequests", "committedBatches", "documentBytesVerified"):
        require(is_nonnegative_int64(report.get(field)), f"The {field} count is invalid.")
    requests = report.get("requests")
    require(isinstance(requests, list) and all(isinstance(value, str) for value in requests),
            "The observed wire request list is invalid.")
    measurements = report.get("runtimeEvidence")
    require(isinstance(measurements, dict) and all(
        isinstance(name, str) and is_nonnegative_int64(value) for name, value in measurements.items()),
        "The runtime operation evidence is invalid.")
    facts = report.get("runtimeFacts")
    require(isinstance(facts, dict) and all(
        isinstance(name, str) and isinstance(value, str) for name, value in facts.items()),
        "The runtime fact evidence is invalid.")
    cases = report.get("cases")
    require(isinstance(cases, list) and all(isinstance(case, dict) for case in cases),
            "The named case evidence is invalid.")
    modules = report.get("nativeModules")
    require(isinstance(modules, list) and all(isinstance(name, str) and bool(name) for name in modules),
            "The native module evidence is invalid.")
    sqlite_modules = report.get("sqliteModules")
    require(isinstance(sqlite_modules, list) and all(
        isinstance(item, dict) and set(item) == {"name", "sha256"}
        and isinstance(item["name"], str) and bool(item["name"])
        and isinstance(item["sha256"], str) and re.fullmatch(r"[0-9a-f]{64}", item["sha256"]) is not None
        for item in sqlite_modules), "The SQLite module evidence is invalid.")
    assemblies = report.get("assemblies")
    require(isinstance(assemblies, list) and all(isinstance(assembly, dict) for assembly in assemblies),
            "The package assembly evidence is invalid.")

    if mode == "native":
        require(report.get("outcome") == "passed", "The native consumer did not pass.")
        require(not report["dynamicCodeSupported"] and not report["dynamicCodeCompiled"]
                and report["jitCompiledMethodsAtStart"] == report["jitCompiledMethodsAtEnd"] == 0,
                "Native evidence must exclude dynamic code and JIT compilation.")
        require([case.get("name") for case in cases] == CASE_NAMES, "The exact named case set was not executed.")
        require(all(case.get("outcome") == "passed" for case in cases), "A named case did not pass.")
        require(report.get("httpRequests", 0) >= 12, "There is no sufficient real HTTP dispatch evidence.")
        require(len(requests) == report["httpRequests"],
                "The observed wire request list does not match the dispatch count.")
        require("GET /.well-known/xregistry" in requests and "GET /registry/.xregistry" in requests,
                "Both host and mounted Registry discovery dispatches must be observed.")
        require(report.get("committedBatches", 0) >= 4, "There is no sufficient application-publication evidence.")
        require(report.get("documentBytesVerified", 0) >= 28, "There is no sufficient exact-Document evidence.")
        for name, expected in RUNTIME_MEASUREMENTS.items():
            require(measurements.get(name) == expected, f"Missing or incorrect runtime operation evidence: {name}.")
        require(measurements.get("federationHttpRequests", 0) >= 6, "The federation source did not exercise real HTTP.")
        require(measurements.get("federationEscapedHttpRequests", 0) >= 15,
                "Escaped federation identities were not exercised over real HTTP.")
        require(facts.get("federationEscapedWireVersionXid") ==
                "/workspaces/group%3Aone/artifacts/item%40stable/versions/v%3A1",
                "The escaped wire metadata identity was not preserved.")
        sqlite_count = measurements.get("sqliteNativeModules", 0)
        require(sqlite_count >= 1, "Actual native SQLite loading was not observed.")
        require(modules and not any(forbidden_native_module(name) for name in modules),
                "The consumer loaded a prohibited native Git/OPC backend.")
        ascii_matches = 0
        ambiguous_matches = 0
        for name in modules:
            if ASCII_SQLITE.search(name) is not None:
                ascii_matches += 1
            elif not name.isascii():
                # Non-ASCII ordinal casing can differ between runtimes.
                ambiguous_matches += 1
        require(ascii_matches <= sqlite_count <= ascii_matches + ambiguous_matches,
                "The SQLite module count does not agree with the observed native module names.")
        observed_ascii = Counter(name for name in modules if ASCII_SQLITE.search(name) is not None)
        recorded_ascii = Counter(item["name"] for item in sqlite_modules if ASCII_SQLITE.search(item["name"]) is not None)
        observed_modules = iter(modules)
        require(len(sqlite_modules) == sqlite_count
                and all(any(name == item["name"] for name in observed_modules) for item in sqlite_modules)
                and observed_ascii == recorded_ascii,
                "The SQLite module records do not agree with the observed native module names and count.")
        require(facts.get("sqliteModuleSha256") == sqlite_modules[-1]["sha256"],
                "The retained SQLite hash does not match the recorded module.")
        require(bool(assemblies), "Package assembly-reference evidence is missing.")
        for assembly in assemblies:
            name, digest, references = assembly.get("name"), assembly.get("sha256"), assembly.get("references")
            require(isinstance(name, str) and bool(name), "A package assembly name is missing.")
            require(isinstance(digest, str) and re.fullmatch(r"[0-9a-f]{64}", digest) is not None,
                    "A package assembly hash is invalid.")
            require(isinstance(references, list) and all(isinstance(value, str) and bool(value) for value in references),
                    "Package assembly references are invalid.")
            require(not forbidden_dependency(name), f"A prohibited package assembly was included: {name}.")
            require(not any(forbidden_dependency(value) for value in references),
                    "An OPC UA/test assembly reference was included.")
    else:
        require(mode in ("jit", "masked-jit"), "Unknown control mode.")
        require(report.get("outcome") == "jit-rejected" and report.get("cases") == [],
                "The JIT negative control did not reject before cases.")
        require(report["jitCompiledMethodsAtStart"] > 0 and report["jitCompiledMethodsAtEnd"] > 0,
                "The negative control must actually show JIT-compiled methods.")
        require(report.get("httpRequests") == report.get("committedBatches")
                == report.get("documentBytesVerified") == 0 and report.get("assemblies") == [] and report.get("requests") == [],
                "The JIT control executed work before the native guard.")
        require(measurements == {} and facts == {} and modules == [] and sqlite_modules == [],
                "The JIT control exercised a runtime package before the guard.")
        if mode == "masked-jit":
            require(not report["dynamicCodeSupported"] and not report["dynamicCodeCompiled"],
                    "The feature-masked control did not actually mask both feature flags.")
        else:
            require(report["dynamicCodeSupported"] and report["dynamicCodeCompiled"],
                    "The ordinary JIT control must report both dynamic-code features enabled.")


def validate_assets(assets: dict, versions: dict[str, str]) -> None:
    libraries = assets.get("libraries", {})
    require(set(versions) == set(PACKAGE_IDS), "All thirteen development runtime packages must be explicit.")
    for version in versions.values():
        require(safe_component(version), "A fresh-feed package version has an unsafe component.")
    for identity, library in libraries.items():
        name = identity.split("/")[0]
        require(library.get("type") != "project", "The consumer must not use source ProjectReferences.")
        require(not forbidden_dependency(name), f"The consumer contains a prohibited dependency: {name}.")
        if library.get("type") == "package":
            parts = identity.split("/")
            require(len(parts) == 2 and all(safe_component(part) for part in parts),
                    "A package asset identity has an unsafe component.")
    for name, version in versions.items():
        require(libraries.get(f"{name}/{version}", {}).get("type") == "package",
                f"The exact packaged dependency is absent: {name}.")


def validate_report_inventory(report: dict, manifest: dict) -> None:
    require(type(manifest.get("schemaVersion")) is int and manifest["schemaVersion"] == 2,
            "The package inventory schema is not portable.")
    require(manifest.get("framework") == report.get("framework")
            and manifest.get("runtimeIdentifier") == report.get("runtimeIdentifier"),
            "The package inventory does not describe the reported framework and RID.")
    expected = Counter((item["name"], item["sha256"]) for item in manifest["assemblies"])
    actual = Counter((item["name"], item["sha256"]) for item in report["assemblies"])
    require(actual == expected, "The native report did not inspect the exact packaged runtime assets.")
    sqlite = {item["sha256"] for item in manifest.get("nativeAssets", []) if "sqlite" in item["name"].lower()}
    loaded_sqlite = report.get("runtimeFacts", {}).get("sqliteModuleSha256")
    modules = report.get("sqliteModules")
    require(isinstance(loaded_sqlite, str) and re.fullmatch(r"[0-9a-f]{64}", loaded_sqlite) is not None
            and isinstance(modules, list) and bool(modules)
            and all(isinstance(item, dict) and isinstance(item.get("sha256"), str)
                    and re.fullmatch(r"[0-9a-f]{64}", item["sha256"]) is not None
                    and item["sha256"] in sqlite for item in modules)
            and loaded_sqlite == modules[-1]["sha256"],
            "An actually loaded SQLite binary differs from the selected native package assets.")


def sha256(path: Path) -> str:
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def json_text(value: object) -> str:
    return json.dumps(value, indent=2) + "\n"


def write_json(path: Path, value: object) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json_text(value), encoding="utf-8")


def source_relative_path(root: PurePath, path: PurePath) -> str:
    return path.relative_to(root).as_posix()


def safe_component(value: object) -> bool:
    return (isinstance(value, str) and value not in ("", ".", "..")
            and len(value) <= 255 and not value.endswith((".", " "))
            and re.search(r'[<>:"/\\|?*\x00-\x1f]', value) is None
            and RESERVED_COMPONENT.match(value) is None)


def artifact_relative_path(root: Path, path: Path) -> str:
    try:
        relative = path.resolve().relative_to(root.resolve())
    except ValueError as error:
        raise EvidenceError("A retained artifact escapes its evidence directory.") from error
    require(bool(relative.parts) and all(safe_component(part) for part in relative.parts),
            "A retained artifact has an unsafe path.")
    return relative.as_posix()


def checked_input(root: Path, path: Path) -> Path:
    try:
        relative = path.relative_to(root)
    except ValueError as error:
        raise EvidenceError("An input path escapes its declared root.") from error
    require(bool(relative.parts) and all(safe_component(part) for part in relative.parts),
            "An input path has an unsafe component.")
    current = root
    for part in relative.parts:
        current /= part
        junction = getattr(current, "is_junction", None)
        try:
            reparse_tag = getattr(current.lstat(), "st_reparse_tag", 0)
        except FileNotFoundError:
            reparse_tag = 0
        require(not current.is_symlink() and not (junction is not None and junction())
                and reparse_tag not in LINK_REPARSE_TAGS,
                "Input paths must not traverse symbolic links or junctions.")
    require(path.resolve().is_relative_to(root.resolve()), "An input path escapes its declared root.")
    return path


def retained_input(root: Path, relative: object) -> Path:
    if not isinstance(relative, str):
        raise EvidenceError("A retained artifact path must be a string.")
    parts = relative.split("/")
    require(all(safe_component(part) for part in parts), "A retained artifact has an unsafe path.")
    return checked_input(root, root.joinpath(*parts))


def retained_evidence_root(document: Path) -> Path:
    directory = document.absolute().parent
    checked_input(directory.parent, directory)
    return directory.resolve()


def validate_retained_inventory(manifest: dict, artifact_root: Path, *, source_commit: str | None = None) -> None:
    require(isinstance(manifest, dict) and type(manifest.get("schemaVersion")) is int
            and manifest["schemaVersion"] == 2,
            "The package inventory schema is not portable.")
    framework = manifest.get("framework")
    require(framework in ("net8.0", "net10.0", "net11.0"), "The retained package inventory framework is invalid.")
    packages = manifest.get("packages")
    require(isinstance(packages, list) and len(packages) == len(PACKAGE_IDS)
            and all(isinstance(item, dict) for item in packages),
            "The retained package inventory is incomplete.")
    names = [item.get("id") for item in packages]
    require(all(isinstance(name, str) for name in names)
            and len(set(names)) == len(PACKAGE_IDS) and set(names) == set(PACKAGE_IDS)
            and all(safe_component(item.get("version")) for item in packages),
            "The retained package inventory has invalid identities.")
    assemblies = manifest.get("assemblies")
    require(isinstance(assemblies, list) and all(isinstance(item, dict)
            and isinstance(item.get("name"), str) for item in assemblies)
            and set(PACKAGE_IDS).issubset({item["name"] for item in assemblies}),
            "The retained runtime assembly inventory is incomplete.")
    root = artifact_root.resolve()
    archives = {f'{item["id"]}/{item["version"]}': retained_input(root, item.get("path"))
                for item in packages}
    verified_runtime_packages = set()
    for section in ("packages", "assemblies", "nativeAssets"):
        entries = manifest.get(section)
        require(isinstance(entries, list), f"The retained {section} inventory is missing.")
        for item in entries:
            require(isinstance(item, dict), f"The retained {section} inventory is invalid.")
            if section in ("assemblies", "nativeAssets"):
                require(isinstance(item.get("name"), str), f"The retained {section} name is missing.")
            digest = item.get("sha256")
            require(isinstance(digest, str) and re.fullmatch(r"[0-9a-f]{64}", digest) is not None,
                    "A retained artifact has an invalid SHA-256.")
            path = retained_input(root, item.get("path"))
            require(path.is_file(), "A retained package artifact is missing.")
            if section == "packages":
                verified_package_digest(path, item["id"], item["version"], source_commit=source_commit,
                                        expected_digest=digest)
                continue
            require(sha256(path) == digest, "A retained package artifact has changed.")
            identity, asset = item.get("package"), item.get("asset")
            require(isinstance(identity, str) and len(identity.split("/")) == 2
                    and all(safe_component(part) for part in identity.split("/"))
                    and isinstance(asset, str) and all(safe_component(part) for part in asset.split("/")),
                    "A retained asset has an invalid package identity or entry path.")
            archive_path = archives.get(identity)
            if archive_path is None:
                # Only first-party archives are retained in the portable payload.
                continue
            try:
                with zipfile.ZipFile(archive_path) as archive:
                    entries = [entry for entry in archive.infolist() if entry.filename == asset]
                    require(len(entries) == 1 and not entries[0].is_dir()
                            and entries[0].file_size == path.stat().st_size,
                            "A retained asset does not identify a unique matching nupkg entry.")
                    with archive.open(entries[0]) as stream:
                        require(hashlib.file_digest(stream, "sha256").hexdigest() == digest,
                                "A retained asset differs from the corresponding nupkg entry.")
            except (zipfile.BadZipFile, RuntimeError, NotImplementedError) as error:
                raise EvidenceError("A retained nupkg entry could not be verified.") from error
            if section == "assemblies" and item["name"] == identity.partition("/")[0]:
                require(asset == f"lib/{framework}/{item['name']}.dll",
                        "A selected package runtime assembly does not match the reported target framework.")
                verified_runtime_packages.add(item["name"])
    require(verified_runtime_packages == set(PACKAGE_IDS),
            "The retained runtime assemblies do not establish provenance from every selected package.")


def validate_retained_binaries(summary: dict, artifact_root: Path) -> None:
    require(isinstance(summary, dict) and type(summary.get("schemaVersion")) is int
            and summary["schemaVersion"] == 2, "The embedding summary schema is not portable.")
    require(summary.get("scope") == "development-package-embedding"
            and summary.get("releaseQualified") is False and summary.get("outcome") == "passed",
            "The embedding summary is not completed development evidence.")
    rid = summary.get("runtimeIdentifier")
    require(rid in ("win-x64", "win-arm64", "linux-x64", "linux-arm64"),
            "The embedding summary has an invalid RID.")
    frameworks = summary.get("frameworks")
    require(isinstance(frameworks, list) and 1 <= len(frameworks) <= 3,
            "The embedding summary has an invalid framework inventory.")
    root = artifact_root.resolve()
    seen: set[str] = set()
    for item in frameworks:
        require(isinstance(item, dict), "An embedding framework entry is invalid.")
        framework = item.get("framework")
        require(framework in ("net8.0", "net10.0", "net11.0") and framework not in seen,
                "The embedding summary has an invalid framework inventory.")
        seen.add(framework)
        executable = "EmbeddingConsumer.exe" if rid.startswith("win-") else "EmbeddingConsumer"
        require(item.get("nativeBinary") == f"native/{framework}-{rid}/{executable}",
                "The retained native binary does not match the framework and RID.")
        managed = item.get("managedControlBinary")
        require(isinstance(managed, str), "The retained managed control path is missing.")
        parts = managed.split("/")
        require(len(parts) >= 4 and parts[:3] == ["consumer-build", framework, "bin"]
                and parts[-1] == "EmbeddingConsumer.dll",
                "The retained managed control does not match the framework.")
        for label, path_name, hash_name in (
            ("native binary", "nativeBinary", "nativeSha256"),
            ("managed control", "managedControlBinary", "managedControlSha256"),
        ):
            digest = item.get(hash_name)
            require(isinstance(digest, str) and re.fullmatch(r"[0-9a-f]{64}", digest) is not None,
                    f"The retained {label} has an invalid SHA-256.")
            path = retained_input(root, item.get(path_name))
            require(path.is_file(), f"The retained {label} is missing.")
            require(sha256(path) == digest, f"The retained {label} has changed.")


def validate_retained_fixtures(manifest: dict, artifact_root: Path) -> None:
    require(isinstance(manifest, dict) and type(manifest.get("schemaVersion")) is int
            and manifest["schemaVersion"] == 2,
            "The fixture inventory schema is not portable.")
    root = artifact_root.resolve()
    fixtures = retained_input(root, manifest.get("root"))
    require(fixtures.is_dir(), "The retained fixture directory is missing.")
    entries = manifest.get("files")
    require(isinstance(entries, list), "The retained fixture inventory is missing.")
    expected: set[str] = set()
    for item in entries:
        require(isinstance(item, dict), "A retained fixture entry is invalid.")
        relative = item.get("path")
        if not isinstance(relative, str):
            raise EvidenceError("A retained fixture path must be a string.")
        path = retained_input(fixtures, relative)
        require(relative not in expected, "The retained fixture inventory has duplicate paths.")
        expected.add(relative)
        size = item.get("bytes")
        digest = item.get("sha256")
        require(type(size) is int and size >= 0 and isinstance(digest, str)
                and re.fullmatch(r"[0-9a-f]{64}", digest) is not None,
                "A retained fixture byte count or SHA-256 is invalid.")
        require(path.is_file(), "A retained fixture is missing.")
        require(path.stat().st_size == size and sha256(path) == digest, "A retained fixture has changed.")
    actual = {path.relative_to(fixtures).as_posix() for path in input_files(root, fixtures)}
    require(actual == expected, "The retained fixture files do not match their inventory.")


def read_retained_json(root: Path, relative: object, *, recorded: dict[str, dict] | None = None) -> dict:
    return read_retained_json_with_digest(root, relative, recorded=recorded)[0]


def read_retained_json_with_digest(root: Path, relative: object, *,
                                   recorded: dict[str, dict] | None = None) -> tuple[dict, str]:
    path = retained_input(root, relative)
    require(path.is_file(), "A retained evidence document is missing.")
    with path.open("rb") as stream:
        raw = stream.read(MAX_RETAINED_JSON_BYTES + 1)
    require(len(raw) <= MAX_RETAINED_JSON_BYTES, "A retained evidence document exceeds the JSON byte limit.")
    digest = hashlib.sha256(raw).hexdigest()
    if recorded is not None:
        entry = recorded.get(relative) if isinstance(relative, str) else None
        require(entry is not None and len(raw) == entry["bytes"]
                and digest == entry["sha256"],
                f"The downloaded evidence document differs from its inventory: {relative}.")

    def unique_keys(pairs: list[tuple[str, object]]) -> dict:
        result = {}
        for key, value in pairs:
            require(key not in result, "A retained evidence document contains duplicate keys.")
            result[key] = value
        return result

    def invalid_constant(value: str) -> None:
        raise EvidenceError(f"A retained evidence document contains an invalid JSON constant: {value}.")

    try:
        value = json.loads(raw.decode("utf-8"), object_pairs_hook=unique_keys, parse_constant=invalid_constant)
    except (UnicodeError, json.JSONDecodeError) as error:
        raise EvidenceError("A retained evidence document is not valid JSON.") from error
    except RecursionError as error:
        raise EvidenceError("A retained evidence document exceeds the JSON nesting limit.") from error
    except EvidenceError:
        raise
    except ValueError as error:
        raise EvidenceError(f"A retained evidence JSON number exceeds the parser limit: {error}") from error
    require(isinstance(value, dict), "A retained evidence document must be an object.")
    return value, digest


def validate_retained_source_manifest(manifest: dict) -> str:
    require(type(manifest.get("schemaVersion")) is int and manifest["schemaVersion"] == 2,
            "The retained source fingerprint schema is invalid.")
    entries = manifest.get("files")
    require(isinstance(entries, list) and bool(entries), "The retained source fingerprint has no inputs.")
    previous = ""
    for item in entries:
        require(isinstance(item, dict) and set(item) == {"path", "sha256"},
                "A retained source fingerprint entry is invalid.")
        name, digest = item["path"], item["sha256"]
        require(isinstance(name, str) and all(safe_component(part) for part in name.split("/"))
                and name > previous, "Retained source fingerprint paths are unsafe, duplicated, or unordered.")
        require(isinstance(digest, str) and re.fullmatch(r"[0-9a-f]{64}", digest) is not None,
                "A retained source fingerprint entry has an invalid SHA-256.")
        previous = name
    digest = hashlib.sha256(json.dumps(entries, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
    require(manifest.get("sha256") == digest, "The retained source fingerprint does not match its entries.")
    return digest


def validate_portable_artifact_paths(paths: list[str]) -> None:
    candidates: list[tuple[str, list[str]]] = []
    for path in paths:
        parts = path.split("/")
        require(all(safe_component(part) for part in parts), "An embedding artifact path is unsafe.")
        candidates.append((path.casefold(), parts))
    candidates.sort(key=lambda item: item[0])
    for (_, previous), (_, current) in zip(candidates, candidates[1:]):
        for left, right in zip(previous, current):
            if left.casefold() != right.casefold():
                break
            require(left == right, "Embedding artifact paths collide on a case-insensitive filesystem.")


def embedding_upload_files(root: Path) -> list[Path]:
    root = root.resolve()
    files: dict[str, Path] = {}

    def add(path: Path) -> None:
        checked_input(root, path)
        require(path.is_file(), "An embedding artifact input is not a regular file.")
        files[source_relative_path(root, path)] = path

    for path in root.iterdir():
        if path.suffix.lower() in (".json", ".log"):
            require(path.suffix in (".json", ".log"), "An embedding evidence extension is not portable.")
            if path.name != "artifact-inventory.json":
                add(path)
    for name in ("feed", "fixtures", "package-assemblies", "native"):
        for path in input_files(root, root / name):
            add(path)
    builds = root / "consumer-build"
    checked_input(root, builds)
    require(builds.is_dir(), "The embedding consumer build directory is missing.")
    for build in builds.iterdir():
        checked_input(root, build)
        if build.is_dir() and (build / "bin").is_dir():
            for path in input_files(root, build / "bin"):
                add(path)
    names = sorted(files)
    validate_portable_artifact_paths(names + ["artifact-inventory.json"])
    return [files[name] for name in names]


def embedding_artifact_inventory(root: Path) -> dict:
    root = root.resolve()
    return {"schemaVersion": 1, "files": [
        {"path": source_relative_path(root, path), "bytes": path.stat().st_size, "sha256": sha256(path)}
        for path in embedding_upload_files(root)
    ]}


def downloaded_artifact_tree(root: Path, expected_files: set[str]) -> dict[str, Path]:
    files: dict[str, Path] = {}
    sorted_files = sorted(expected_files)
    pending = [root]
    while pending:
        directory = pending.pop()
        with os.scandir(directory) as children:
            for child in children:
                path = directory / child.name
                checked_input(root, path)
                name = source_relative_path(root, path)
                if path.is_file():
                    require(name in expected_files, "The downloaded artifact files do not match their inventory.")
                    files[name] = path
                elif path.is_dir():
                    prefix = name + "/"
                    index = bisect_left(sorted_files, prefix)
                    require(index < len(sorted_files) and sorted_files[index].startswith(prefix),
                            "The downloaded artifact directories do not match their inventory.")
                    pending.append(path)
                else:
                    raise EvidenceError(f"Input is not a regular file or directory: {path}")
    return files


def validate_embedding_artifact_inventory(manifest: dict, root: Path) -> dict[str, dict]:
    require(type(manifest.get("schemaVersion")) is int and manifest["schemaVersion"] == 1,
            "The embedding artifact inventory schema is invalid.")
    entries = manifest.get("files")
    require(isinstance(entries, list) and bool(entries), "The embedding artifact inventory is empty.")
    recorded: dict[str, dict] = {}
    for item in entries:
        require(isinstance(item, dict) and set(item) == {"path", "bytes", "sha256"},
                "An embedding artifact inventory entry is invalid.")
        name, size, digest = item["path"], item["bytes"], item["sha256"]
        require(isinstance(name, str) and name not in recorded and name != "artifact-inventory.json",
                "An embedding artifact inventory path is invalid or duplicated.")
        require(type(size) is int and size >= 0 and isinstance(digest, str)
                and re.fullmatch(r"[0-9a-f]{64}", digest) is not None,
                "An embedding artifact inventory size or SHA-256 is invalid.")
        recorded[name] = item
    require(list(recorded) == sorted(recorded), "The embedding artifact inventory paths are unordered.")
    validate_portable_artifact_paths(list(recorded) + ["artifact-inventory.json"])
    expected_files = set(recorded) | {"artifact-inventory.json"}
    root = root.resolve()
    actual = downloaded_artifact_tree(root, expected_files)
    require(set(actual) == expected_files, "The downloaded artifact files do not match their inventory.")
    for name, item in recorded.items():
        path = actual[name]
        require(path.stat().st_size == item["bytes"] and sha256(path) == item["sha256"],
                f"The downloaded artifact file has changed: {name}.")
    return recorded


class VerifiedEmbeddingCell(NamedTuple):
    source_sha256: str
    packages: dict[str, tuple[str, str]]
    summary_sha256: str
    inventory_sha256: str


def validate_downloaded_artifact(summary_path: Path, framework: str, rid: str,
                                 *, expected_checkout: dict[str, str] | None = None) -> VerifiedEmbeddingCell:
    root = retained_evidence_root(summary_path)
    artifact_inventory, inventory_digest = read_retained_json_with_digest(root, "artifact-inventory.json")
    recorded = validate_embedding_artifact_inventory(artifact_inventory, root)

    def read_evidence(relative: object) -> dict:
        return read_retained_json(root, relative, recorded=recorded)

    summary = read_evidence(summary_path.name)
    if expected_checkout is not None:
        require(read_evidence("committed-source.json") == expected_checkout,
                f"The consumer checkout proof differs from the verified source: {framework}/{rid}.")
    validate_retained_binaries(summary, root)
    require(summary["runtimeIdentifier"] == rid, "The downloaded evidence has a different RID.")
    frameworks = summary["frameworks"]
    require(len(frameworks) == 1 and frameworks[0]["framework"] == framework,
            "The downloaded evidence must describe exactly the requested framework.")
    cell = frameworks[0]
    log_name = f"publish-{framework}.log"
    require(log_name in recorded, "The retained native publish log is missing.")
    require(native_publish.verify_log(retained_input(root, log_name), MAX_RETAINED_JSON_BYTES)
            == recorded[log_name]["sha256"], "The retained native publish log has changed.")
    require(type(cell.get("nativeCases")) is int and cell["nativeCases"] == len(CASE_NAMES),
            "The downloaded evidence has an incorrect native case count.")

    checkpoints = ("source-before.json", "source-after-pack.json", "source-after-execution.json")
    require(summary.get("sourceManifest") == checkpoints[0]
            and summary.get("sourceAfterExecutionManifest") == checkpoints[2],
            "The downloaded summary must name the source fingerprints for their respective phases.")
    require(all(validate_retained_source_manifest(read_evidence(name)) == summary.get("sourceSha256")
                for name in checkpoints),
            "The downloaded source fingerprints do not agree.")

    fixture_manifest = read_evidence(summary.get("fixtureInventory"))
    validate_retained_fixtures(fixture_manifest, root)
    versions = read_evidence(summary.get("packageVersions"))
    require(set(versions) == set(PACKAGE_IDS) and all(safe_component(version) for version in versions.values()),
            "The downloaded package versions are incomplete or invalid.")

    inventory = read_evidence(cell.get("packageInventory"))
    validate_retained_inventory(inventory, root, source_commit=expected_checkout["commit"] if expected_checkout else None)
    require({item["id"]: item["version"] for item in inventory["packages"]} == versions,
            "The downloaded package versions do not match the inventory.")
    for mode, field in (("native", "nativeReport"), ("jit", "jitReport"), ("masked-jit", "maskedJitReport")):
        report = read_evidence(cell.get(field))
        validate_report(report, framework, rid, mode)
        if mode == "native":
            validate_report_inventory(report, inventory)
    return VerifiedEmbeddingCell(summary["sourceSha256"],
                                 {item["id"]: (item["version"], item["sha256"]) for item in inventory["packages"]},
                                 recorded[summary_path.name]["sha256"], inventory_digest)


def validate_downloaded_matrix(cells: list[tuple[str, str, Path]], producer: Path | None = None,
                               *, source_commit: str | None = None, tracked_source_sha256: str | None = None,
                               expected_source_manifest_sha256: str | None = None) -> dict:
    expected = {(framework, rid) for framework in ("net8.0", "net10.0", "net11.0")
                for rid in ("win-x64", "win-arm64", "linux-x64", "linux-arm64")}
    require(len(cells) == len(expected) and {(framework, rid) for framework, rid, _ in cells} == expected,
            "The embedding matrix must contain exactly one artifact for every framework and RID.")
    require(source_commit is None or producer is not None, "A source commit requires the original producer feed.")
    require(expected_source_manifest_sha256 is None or (producer is not None and
            re.fullmatch(r"[a-f0-9]{64}", expected_source_manifest_sha256) is not None),
            "An expected embedding source fingerprint requires the original producer feed and a valid digest.")
    expected_checkout = None
    if tracked_source_sha256 is not None:
        require(source_commit is not None and producer is not None
                and re.fullmatch(r"[a-f0-9]{64}", tracked_source_sha256) is not None,
                "A tracked-source digest requires a valid digest, source commit and original producer feed.")
        expected_checkout = {"commit": source_commit, "sha256": tracked_source_sha256}
        require(read_retained_json(producer, "committed-source.json") == expected_checkout,
                "The producer checkout proof differs from the verified source.")
    reference = None
    producer_feed = None
    if producer is not None:
        producer_feed = checked_pack_feed(producer, source_commit=source_commit)
        source, versions, hashes = producer_feed
        require(expected_source_manifest_sha256 is None or source["sha256"] == expected_source_manifest_sha256,
                "The producer embedding inputs differ from the verified checkout.")
        reference = (source["sha256"], {name: (version, hashes[f"{name}.{version}.nupkg"])
                                        for name, version in versions.items()})
    verified_cells = []
    for framework, rid, summary_path in cells:
        identity = validate_downloaded_artifact(summary_path, framework, rid, expected_checkout=expected_checkout)
        if reference is None:
            reference = (identity.source_sha256, identity.packages)
        else:
            require(identity.source_sha256 == reference[0], f"Embedding matrix source differs for {framework}/{rid}.")
            for package in PACKAGE_IDS:
                require(identity.packages[package] == reference[1][package],
                        f"Embedding matrix package differs for {framework}/{rid}: {package}.")
        verified_cells.append({"framework": framework, "rid": rid, "summarySha256": identity.summary_sha256,
                               "artifactInventorySha256": identity.inventory_sha256})
    if producer is not None:
        require(checked_pack_feed(producer, source_commit=source_commit) == producer_feed,
                "The producer feed changed while verifying the embedding matrix.")
        if expected_checkout is not None:
            require(read_retained_json(producer, "committed-source.json") == expected_checkout,
                    "The producer checkout proof changed while verifying the embedding matrix.")
    assert reference is not None
    return {
        "schemaVersion": 1,
        "scope": "development-native-embedding-matrix",
        "releaseQualified": False,
        "producerFeedVerified": producer is not None,
        "sourceCommit": source_commit,
        "trackedSourceSha256": tracked_source_sha256,
        "sourceSha256": reference[0],
        "packages": [{"id": package, "version": version, "sha256": digest}
                     for package, (version, digest) in sorted(reference[1].items())],
        "cells": sorted(verified_cells, key=lambda cell: (cell["framework"], cell["rid"])),
    }


def verified_package_digest(path: Path, package: str, version: str, *, source_commit: str | None = None,
                            expected_digest: str | None = None) -> str:
    require(source_commit is None or package_build.COMMIT.fullmatch(source_commit) is not None,
            "The expected package source commit is invalid.")
    try:
        with path.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
            require(expected_digest is None or digest == expected_digest, "A retained package artifact has changed.")
            stream.seek(0)
            with zipfile.ZipFile(stream) as archive:
                fields = package_build.read_nuspec_fields(archive)
    except EvidenceError:
        raise
    except (ValueError, zipfile.BadZipFile) as error:
        raise EvidenceError(f"The package nuspec is invalid: {path.name}: {error}") from error
    require(fields["id"].text == package and fields["version"].text == version,
            f"The package nuspec identity does not match its filename or inventory: {path.name}.")
    if source_commit is not None:
        repository = fields["repository"]
        require(repository.get("commit") == source_commit
                and repository.get("url") == package_build.REPOSITORY_URL,
                f"The package source provenance does not match the expected repository and commit: {path.name}.")
    return digest


def pack_feed_hashes(root: Path, versions: dict | None = None, *, source_commit: str | None = None) -> dict[str, str]:
    if versions is None:
        versions = read_retained_json(root, "versions.json")
    require(set(versions) == set(PACKAGE_IDS) and all(safe_component(version) for version in versions.values()),
            "The shared feed has invalid package identities.")
    names = {f"{package}.{version}.nupkg" for package, version in versions.items()}
    symbols = {f"{package}.{version}.snupkg" for package, version in versions.items()}
    feed = retained_input(root, "feed")
    require(feed.is_dir(), "The shared feed directory is missing.")
    actual = {path.name for path in feed.iterdir()}
    require(names <= actual <= names | symbols,
            "The shared feed does not contain exactly the selected packages.")
    hashes = {}
    for package, version in sorted(versions.items()):
        filename = f"{package}.{version}.nupkg"
        path = retained_input(root, f"feed/{filename}")
        require(path.is_file(), f"The shared package is not a regular file: {filename}.")
        hashes[filename] = verified_package_digest(path, package, version, source_commit=source_commit)
    return hashes


def checked_pack_feed(producer: Path, *, source_commit: str | None = None) -> tuple[dict, dict, dict]:
    source_before = validate_retained_source_manifest(read_retained_json(producer, "source-before.json"))
    source_after = read_retained_json(producer, "source-after-pack.json")
    require(source_before == validate_retained_source_manifest(source_after),
            "The shared feed has inconsistent producer source fingerprints.")
    versions = read_retained_json(producer, "versions.json")
    hashes = read_retained_json(producer, "feed-hashes.json")
    require(hashes == pack_feed_hashes(producer, versions, source_commit=source_commit),
            "The shared feed differs from its recorded package hashes.")
    return source_after, versions, hashes


def stage_pack_feed(producer: Path, consumer: Path) -> None:
    source_after, _, hashes = checked_pack_feed(producer)
    consumer_before = validate_retained_source_manifest(read_retained_json(consumer, "source-before.json"))
    require(source_after["sha256"] == consumer_before,
            "The shared feed was packed from a different source fingerprint.")
    feed = retained_input(consumer, "feed")
    require(feed.is_dir() and not any(feed.iterdir()), "The consumer feed must start empty.")
    for name, digest in hashes.items():
        target = feed / name
        with retained_input(producer, f"feed/{name}").open("rb") as source, target.open("xb") as sink:
            shutil.copyfileobj(source, sink)
        require(sha256(target) == digest, f"A shared package changed while staging: {name}.")
    write_json(consumer / "source-after-pack.json", source_after)
    write_json(consumer / "feed-hashes.json", hashes)


def input_files(root: Path, directory: Path, *, exclude_outputs: bool = False) -> Iterator[Path]:
    checked_input(root, directory)
    require(directory.is_dir(), f"Input directory is missing: {directory}")
    pending = [directory]
    while pending:
        current = pending.pop()
        for path in current.iterdir():
            if exclude_outputs and path.name in ("obj", "bin"):
                continue
            checked_input(root, path)
            if path.is_file():
                yield path
            elif path.is_dir():
                pending.append(path)
            else:
                raise EvidenceError(f"Input is not a regular file or directory: {path}")


def fixture_inputs(root: Path) -> tuple[list[tuple[dict, Path]], list[tuple[dict, Path]]]:
    manifest = checked_input(root, root / "tests" / "PackageSmoke" / "EmbeddingFixtureInputs.json")
    require(manifest.is_file(), "The independent fixture inventory is missing or is not a file.")

    def unique_keys(pairs: list[tuple[str, object]]) -> dict:
        result = {}
        for key, value in pairs:
            require(key not in result, "The independent fixture inventory has duplicate keys.")
            result[key] = value
        return result

    specification = json.loads(manifest.read_bytes(), object_pairs_hook=unique_keys)
    require(isinstance(specification, dict) and type(specification.get("schemaVersion")) is int
            and specification["schemaVersion"] == 1, "The independent fixture inventory schema is invalid.")
    directories, files = specification.get("directories"), specification.get("files")
    require(isinstance(directories, list) and isinstance(files, list),
            "The independent fixture inventory lists are invalid.")
    names: set[str] = set()

    def prepare(items: list, directory: bool) -> list[tuple[dict, Path]]:
        prepared = []
        for item in items:
            require(isinstance(item, dict), "An independent fixture entry is invalid.")
            name, source = item.get("name"), item.get("source")
            require(safe_component(name), "A fixture destination name is unsafe.")
            folded_name = name.casefold()
            require(folded_name not in names, "Fixture destination names must be distinct.")
            names.add(folded_name)
            require(isinstance(source, str), "A fixture source path must be a string.")
            parts = source.replace("\\", "/").split("/")
            require(all(safe_component(part) for part in parts), "A fixture source path is unsafe.")
            path = checked_input(root, root.joinpath(*parts))
            require(path.is_dir() if directory else path.is_file(), "A fixture source is missing or has the wrong type.")
            size = item.get("bytes")
            digest = item.get("treeSha256" if directory else "sha256")
            require(type(size) is int and size >= 0 and isinstance(digest, str)
                    and re.fullmatch(r"[0-9a-f]{64}", digest) is not None,
                    "An independent fixture byte count or hash is invalid.")
            if directory:
                require(type(item.get("files")) is int and item["files"] >= 0,
                        "An independent fixture file count is invalid.")
            prepared.append((item, path))
        return prepared

    return prepare(directories, True), prepare(files, False)


def source_manifest(root: Path) -> dict:
    files: dict[str, Path] = {}

    def add(path: Path) -> None:
        checked_input(root, path)
        require(path.is_file(), f"Input file is missing: {path}")
        files[source_relative_path(root, path)] = path

    for package in PACKAGE_IDS:
        directory = root / "src" / package
        for path in input_files(root, directory, exclude_outputs=True):
            add(path)
    for name in (".gitattributes", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
                 "global.json", "NuGet.config", "version.json", "README.md", "LICENSE", "NOTICE"):
        add(root / name)
    templates = checked_input(root, root / "tests" / "PackageSmoke")
    require(templates.is_dir(), "The embedding consumer source directory is missing.")
    for path in templates.glob("Embedding*"):
        checked_input(root, path)
        if path.is_file():
            add(path)
    for name in ("test-embedding-packages.ps1", "packages.json", "package_build.py", "check_packages.py",
                 "specification/safe_xml.py", "specification/native_publish.py", "oci_fixture.py"):
        add(root / "eng" / name)
    directories, fixture_files = fixture_inputs(root)
    for _, directory in directories:
        for path in input_files(root, directory):
            add(path)
    for _, path in fixture_files:
        add(path)
    entries = []
    for name in sorted(files):
        path = checked_input(root, files[name])
        entries.append({"path": name, "sha256": sha256(path)})
    digest = hashlib.sha256(json.dumps(entries, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
    return {"schemaVersion": 2, "sha256": digest, "files": entries}


def inventory(assets_path: Path, versions_path: Path, feed: Path, cache: Path,
              framework: str, rid: str, destination: Path, artifact_root: Path | None = None) -> dict:
    assets = json.loads(assets_path.read_bytes())
    versions = json.loads(versions_path.read_bytes())
    validate_assets(assets, versions)
    targets = assets["targets"]
    target = targets.get(f"{framework}/{rid}")
    require(target is not None, "The exact restored target is absent.")
    artifact_root = (artifact_root if artifact_root is not None else destination.parent).resolve()
    destination = destination.resolve()
    feed = feed.resolve()
    artifact_relative_path(artifact_root, destination)
    artifact_relative_path(artifact_root, feed)
    packages = []
    assemblies = []
    native_assets = []
    destination.mkdir(parents=True, exist_ok=True)
    for name, version in versions.items():
        package = feed / f"{name}.{version}.nupkg"
        require(package.is_file(), f"Fresh-feed package is missing: {name}.")
        packages.append({"id": name, "version": version, "path": artifact_relative_path(artifact_root, package),
                         "sha256": sha256(package)})
    for identity, item in sorted(target.items()):
        library = assets["libraries"][identity]
        if library.get("type") != "package":
            continue
        package_name, version = identity.split("/")
        package_root = cache / library["path"]
        selected_assets = {asset: "managed" for asset in item.get("runtime", {}) if asset.lower().endswith(".dll")}
        selected_assets.update({asset: "native" for asset in item.get("native", {})})
        for asset, properties in item.get("runtimeTargets", {}).items():
            if properties.get("rid") == rid:
                kind = properties.get("assetType")
                if kind == "native" or kind == "runtime" and asset.lower().endswith(".dll"):
                    selected_assets[asset] = "native" if kind == "native" else "managed"
        for asset, kind in sorted(selected_assets.items()):
            original = package_root / asset
            require(original.resolve().is_relative_to(cache.resolve()), "A package asset escapes the isolated cache.")
            filename = Path(asset).name
            require(safe_component(filename), "A package asset has an unsafe filename.")
            archive_path = (feed / f"{package_name}.{version}.nupkg" if package_name in versions else
                            package_root / f"{package_name.lower()}.{version}.nupkg")
            with zipfile.ZipFile(archive_path) as archive:
                expected = hashlib.sha256(archive.read(asset)).hexdigest()
            require(original.is_file() and sha256(original) == expected, "Restored bytes differ from the nupkg.")
            require(not forbidden_native_module(filename), "A prohibited native Git/OPC asset was restored.")
            # Keep long NuGet IDs and filenames in the manifest, not in the retained path.
            asset_key = hashlib.sha256("\0".join((identity, asset, expected)).encode("utf-8")).hexdigest()
            retained = destination / kind / asset_key
            retained.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(original, retained)
            require(sha256(retained) == expected, "Retained bytes differ from the nupkg.")
            evidence = {"name": Path(filename).stem if kind == "managed" else filename,
                        "package": identity, "asset": asset, "path": artifact_relative_path(artifact_root, retained),
                        "sha256": expected}
            (assemblies if kind == "managed" else native_assets).append(evidence)
    require(set(PACKAGE_IDS).issubset({entry["name"] for entry in assemblies}), "Package runtime assets are incomplete.")
    return {"schemaVersion": 2, "framework": framework, "runtimeIdentifier": rid,
            "packages": packages, "assemblies": assemblies, "nativeAssets": native_assets}


def stage_fixtures(root: Path, destination: Path, artifact_root: Path | None = None) -> dict:
    artifact_root = (artifact_root if artifact_root is not None else destination.parent).resolve()
    destination = destination.resolve()
    relative_root = artifact_relative_path(artifact_root, destination)
    directories, files = fixture_inputs(root)
    prepared = []
    overlay = {}
    for item, source in directories:
        entries = []
        for path in input_files(root, source):
            entries.append({"path": path.relative_to(source).as_posix(),
                            "bytes": path.stat().st_size, "sha256": sha256(path)})
        entries.sort(key=lambda entry: entry["path"])
        digest = hashlib.sha256(json.dumps(entries, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
        require(digest == item["treeSha256"] and len(entries) == item["files"]
                and sum(entry["bytes"] for entry in entries) == item["bytes"], "Independent frozen fixture bytes changed.")
        if item["name"] == "oci":
            overlay = {Path("oci") / path: (Path("oci") / target, data)
                       for path, (target, data) in oci_fixture.current_model_overlay(source).items()}
        for entry in entries:
            prepared.append((source / entry["path"], Path(item["name"]) / entry["path"],
                             entry["sha256"], entry["bytes"]))
    for item, source in files:
        require(source.stat().st_size == item["bytes"] and sha256(source) == item["sha256"],
                "An independently pinned fixture input changed.")
        prepared.append((source, Path(item["name"]), item["sha256"], item["bytes"]))
    retained = []
    destination.mkdir(parents=True, exist_ok=False)
    for source, relative, digest, size in prepared:
        checked_input(root, source)
        data = None
        if relative in overlay:
            require(sha256(source) == digest, "Fixture bytes changed before applying the model overlay.")
            relative, data = overlay[relative]
            digest, size = hashlib.sha256(data).hexdigest(), len(data)
        target = destination / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        if data is not None:
            target.write_bytes(data)
        else:
            shutil.copyfile(source, target)
        require(sha256(target) == digest, "Fixture bytes changed while copying.")
        retained.append({"path": relative.as_posix(), "sha256": digest, "bytes": size})
    return {"schemaVersion": 2, "root": relative_root, "files": retained}


def main() -> None:
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(dest="command", required=True)
    publish = commands.add_parser("verify-publish")
    publish.add_argument("--log", type=Path, required=True)
    sources = commands.add_parser("sources")
    sources.add_argument("--root", type=Path, required=True)
    sources.add_argument("--output", type=Path, required=True)
    fixtures = commands.add_parser("fixtures")
    fixtures.add_argument("--root", type=Path, required=True)
    fixtures.add_argument("--destination", type=Path, required=True)
    fixtures.add_argument("--output", type=Path, required=True)
    retained_fixtures = commands.add_parser("verify-fixtures")
    retained_fixtures.add_argument("--inventory", type=Path, required=True)
    retained_binaries = commands.add_parser("verify-binaries")
    retained_binaries.add_argument("--summary", type=Path, required=True)
    artifact_inventory = commands.add_parser("inventory-artifact")
    artifact_inventory.add_argument("--summary", type=Path, required=True)
    downloaded = commands.add_parser("verify-artifact")
    downloaded.add_argument("--summary", type=Path, required=True)
    downloaded.add_argument("--framework", choices=("net8.0", "net10.0", "net11.0"), required=True)
    downloaded.add_argument("--rid", choices=("win-x64", "win-arm64", "linux-x64", "linux-arm64"), required=True)
    matrix = commands.add_parser("verify-matrix")
    matrix.add_argument("--cell", action="append", nargs=3, metavar=("FRAMEWORK", "RID", "SUMMARY"), required=True)
    matrix.add_argument("--producer-run", type=Path)
    matrix.add_argument("--source-commit")
    matrix.add_argument("--tracked-source-sha256")
    matrix.add_argument("--output", type=Path)
    record_feed = commands.add_parser("record-feed")
    record_feed.add_argument("--run", type=Path, required=True)
    stage_feed = commands.add_parser("stage-feed")
    stage_feed.add_argument("--producer-run", type=Path, required=True)
    stage_feed.add_argument("--consumer-run", type=Path, required=True)
    verify_feed = commands.add_parser("verify-feed")
    verify_feed.add_argument("--run", type=Path, required=True)
    verify_feed.add_argument("--source-commit")
    packages = commands.add_parser("inventory")
    for name in ("assets", "versions", "feed", "cache", "destination", "output"):
        packages.add_argument("--" + name, type=Path, required=True)
    packages.add_argument("--framework", required=True)
    packages.add_argument("--rid", required=True)
    reports = commands.add_parser("report")
    reports.add_argument("--input", type=Path, required=True)
    reports.add_argument("--framework", required=True)
    reports.add_argument("--rid", required=True)
    reports.add_argument("--mode", choices=("native", "jit", "masked-jit"), required=True)
    reports.add_argument("--inventory", type=Path)
    args = parser.parse_args()
    if args.command == "verify-publish":
        native_publish.verify_log(args.log, MAX_RETAINED_JSON_BYTES)
    elif args.command == "sources":
        write_json(args.output, source_manifest(args.root.resolve()))
    elif args.command == "fixtures":
        write_json(args.output, stage_fixtures(args.root.resolve(), args.destination, args.output.parent))
    elif args.command == "verify-fixtures":
        root = retained_evidence_root(args.inventory)
        manifest = read_retained_json(root, args.inventory.name)
        validate_retained_fixtures(manifest, root)
        print("Validated retained fixture inventory.")
    elif args.command == "verify-binaries":
        root = retained_evidence_root(args.summary)
        summary = read_retained_json(root, args.summary.name)
        validate_retained_binaries(summary, root)
        print("Validated retained native and managed-control binaries.")
    elif args.command == "inventory-artifact":
        root = retained_evidence_root(args.summary)
        summary = read_retained_json(root, args.summary.name)
        validate_retained_binaries(summary, root)
        output = root / "artifact-inventory.json"
        require(not os.path.lexists(output), "The embedding artifact inventory already exists.")
        contents = json_text(embedding_artifact_inventory(root))
        with tempfile.TemporaryDirectory(dir=root) as staging:
            staged = Path(staging) / output.name
            staged.write_text(contents, encoding="utf-8")
            try:
                # Publish a directory entry without opening or replacing the destination.
                os.link(staged, output)
            except FileExistsError as error:
                raise EvidenceError("The embedding artifact inventory already exists.") from error
        print("Inventoried the embedding artifact payload.")
    elif args.command == "verify-artifact":
        validate_downloaded_artifact(args.summary, args.framework, args.rid)
        print(f"Validated downloaded development embedding evidence: {args.framework} {args.rid}.")
    elif args.command == "verify-matrix":
        report = validate_downloaded_matrix([(framework, rid, Path(summary)) for framework, rid, summary in args.cell],
                                   args.producer_run.resolve() if args.producer_run is not None else None,
                                   source_commit=args.source_commit, tracked_source_sha256=args.tracked_source_sha256)
        if args.output is not None:
            with args.output.open("x", encoding="utf-8", newline="\n") as stream:
                json.dump(report, stream, indent=2, sort_keys=True)
                stream.write("\n")
        print(f"Validated {len(args.cell)} development embedding cells against one source fingerprint and one exact package set.")
    elif args.command == "record-feed":
        write_json(args.run / "feed-hashes.json", pack_feed_hashes(args.run.resolve()))
    elif args.command == "stage-feed":
        stage_pack_feed(args.producer_run.resolve(), args.consumer_run.resolve())
    elif args.command == "verify-feed":
        checked_pack_feed(args.run.resolve(), source_commit=args.source_commit)
    elif args.command == "inventory":
        write_json(args.output, inventory(args.assets, args.versions, args.feed, args.cache,
                                         args.framework, args.rid, args.destination, args.output.parent))
    else:
        root = retained_evidence_root(args.input)
        report = read_retained_json(root, args.input.name)
        validate_report(report, args.framework, args.rid, args.mode)
        if args.mode == "native":
            require(args.inventory is not None, "Native evidence requires a package inventory.")
            root = retained_evidence_root(args.inventory)
            manifest = read_retained_json(root, args.inventory.name)
            validate_retained_inventory(manifest, root)
            validate_report_inventory(report, manifest)
        print(f"Validated {args.mode} evidence: {args.framework} {args.rid}.")


if __name__ == "__main__":
    main()
