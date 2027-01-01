#!/usr/bin/env python3
# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Publish and execute source-bound TUnit suites on their actual native host."""

from __future__ import annotations

import argparse
from collections import Counter, defaultdict
from collections.abc import Iterable
import contextlib
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys
import tempfile
from typing import Any, NamedTuple
import xml.etree.ElementTree as ET

from specification import manage, native_identities, native_publish, native_receipt

ROOT = Path(__file__).resolve().parents[1]
SUITES = (
    "XRegistry.Core.Tests", "XRegistry.Models.Tests", "XRegistry.Validation.Tests",
    "XRegistry.Server.Tests", "XRegistry.AspNetCore.Tests", "XRegistry.Http.Tests",
    "XRegistry.Storage.File.Tests", "XRegistry.Federation.Tests",
    "XRegistry.Publication.Tests", "XRegistry.Publication.Server.Tests",
    "XRegistry.File.Tests", "XRegistry.Git.Tests", "XRegistry.Oci.Tests",
)
LOCAL_STORAGE_SUITES = frozenset({
    "XRegistry.Federation.Tests", "XRegistry.Http.Tests",
    "XRegistry.Publication.Server.Tests", "XRegistry.Storage.File.Tests",
    "XRegistry.Bridge.Tests",
})
SAMPLE_SUITES = ("XRegistry.Bridge.Tests", "XRegistry.SampleHosting.Tests")
EXCLUDED = {
    "XRegistry.Federation.LegacyOracle.Tests": "The retired JSON-LD oracle runs only in the managed gate.",
    "XRegistry.OpcUa.Tests": "OPC UA binding Native AOT qualification is outside this generic gate.",
    "XRegistry.SampleHosting.Tests": "Sample hosting is qualified separately from generic library suites.",
    "XRegistry.Bridge.Tests": "The bridge sample has its own native qualification gate.",
}
FIXTURE_INPUTS = {
    "XRegistry.Models.Tests": {
        "XREGISTRY_TEST_FFMPEG": "program",
        "XREGISTRY_TEST_MEDIAMTX": "program",
        "XREGISTRY_TEST_GSTREAMER_PYTHON": "program",
    },
    "XRegistry.AspNetCore.Tests": {
        "XREGISTRY_TEST_AIORTC": "directory",
        "XREGISTRY_TEST_TURN_PORT": "port",
        "XREGISTRY_TEST_TURN_PASSWORD": "turn-password",
    },
    "XRegistry.Federation.Tests": {
        "XREGISTRY_TEST_MQTT_BROKER": "setting",
        "XREGISTRY_TEST_MQTT_CA": "file",
        "XREGISTRY_TEST_MQTT_SENDER_PASSWORD": "setting",
        "XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD": "setting",
        "XREGISTRY_TEST_MQTT_PAHO": "directory",
        "XREGISTRY_TEST_OPENUSD_PYTHON": "program",
    },
}
PROOF_CLASS = "XRegistry.Tests.NativeExecutionProofTests"
PROOF_METHOD = "NativeAotStatusIsReportedWhenRequested"
OS_ONLY_CASES = (
    ("linux", "XRegistry.Storage.File.Tests", "CommittedCleanupTests",
     "LinuxCleanupFailurePreservesConfirmedCommitAndSubsequentConflict", ("",)),
    ("linux", "XRegistry.Storage.File.Tests", "CommittedCleanupTests",
     "PreparationPreservesFailureWhenLinuxStagingCleanupRefusesASymlink", ("(True)", "(False)")),
    *(("win", "XRegistry.Storage.File.Tests", "CommittedCleanupTests", method, ("",)) for method in (
        "StoreReportsConfirmedCommitWhenStagedFileCleanupFails",
        "StoreKeepsAnUncommittedFailureWhenStagedFileCleanupAlsoFails",
        "AdapterPreservesAnUncommittedFailureWhenStagedFileCleanupAlsoFails",
        "PreparationPreservesInputFailureWhenEarlierStagingCleanupFails",
        "PreparationPreservesCancellationWhenEarlierStagingCleanupFails",
        "PreparationPreservesInputFailureWhenOperationCleanupAlsoFails",
        "PreparationDisposesItsCandidateIfOperationCleanupPreventsHandoff",
        "AdapterReportsConfirmedCommitWhenStoreCleanupFails",
    )),
    ("win", "XRegistry.Storage.File.Tests", "CommittedCleanupTests",
     "AdapterPreservesConflictAndOperationCleanupFailure", ("(True)", "(False)")),
    ("win", "XRegistry.Publication.Server.Tests", "PublicationChannelLifecycleTests",
     "FilePersistenceConflictWithCleanupFailureIsNotRetried",
     ("(publish, prepare)", "(publish, commit)", "(delete, prepare)", "(delete, commit)")),
)


class NativeRunSnapshot(NamedTuple):
    receipt: dict[str, Any]
    cases: int
    inventory: Counter[tuple[str, str, str]]
    trx_sha256: str
    proof_sha256: str


class ManagedControlSnapshot(NamedTuple):
    trx_sha256: str
    proof_sha256: str


class ObservedRunIdentity(NamedTuple):
    discovery: dict[str, tuple[int, str]]
    summary_sha256: str
    observed_report_sha256: str
    test_ids: dict[str, tuple[str, str | None]]
    requirement_test_ids: dict[str, tuple[str, ...]]
    test_projects: dict[str, str] | None = None


def supplemental_suites(framework: str) -> tuple[str, ...]:
    return ("XRegistry.OpcUa.Tests",) + (SAMPLE_SUITES if framework in ("net10.0", "net11.0") else ())


def excluded_projects(projects: list[str]) -> dict[str, str]:
    return {name: reason for name, reason in EXCLUDED.items() if name not in projects}


def require(condition: bool, message: str) -> None:
    if not condition:
        raise ValueError(message)


def digest(path: Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def source_file_digest(path: Path, name: str, expected_blob: bytes) -> str:
    sha256 = hashlib.sha256()
    git_blob = hashlib.sha1(usedforsecurity=False)
    with path.open("rb") as stream:
        remaining = os.fstat(stream.fileno()).st_size
        git_blob.update(f"blob {remaining}\0".encode("ascii"))
        while remaining:
            block = stream.read(min(1024 * 1024, remaining))
            if not block:
                break
            remaining -= len(block)
            git_blob.update(block)
            sha256.update(block)
        require(remaining == 0 and not stream.read(1) and git_blob.hexdigest().encode("ascii") == expected_blob,
                f"Tracked source bytes do not match the committed Git blob: {name}")
    return sha256.hexdigest()


def require_retained_digest(path: Path, expected: str, limit: int, label: str) -> None:
    hasher = hashlib.sha256()
    remaining = limit + 1
    with path.open("rb") as stream:
        while remaining:
            block = stream.read(min(1024 * 1024, remaining))
            if not block:
                break
            hasher.update(block)
            remaining -= len(block)
    require(remaining > 0 and hasher.hexdigest() == expected,
            f"{label} changed or exceeded its byte limit after verification.")


def native_host() -> str:
    systems = {"Windows": "win", "Linux": "linux"}
    machines = {"amd64": "x64", "x86_64": "x64", "aarch64": "arm64", "arm64": "arm64"}
    system, machine = platform.system(), platform.machine().lower()
    require(system in systems and machine in machines, "A native Windows/Linux x64/ARM64 host is required.")
    require(sys.maxsize > 2**32, "A 64-bit Python process is required.")
    return systems[system] + "-" + machines[machine]


def source_inventory(root: Path) -> dict:
    require(os.name != "nt" or callable(getattr(Path, "is_junction", None)),
            "Python must support Windows junction detection to inventory tracked sources.")
    environment = {key: value for key, value in os.environ.items() if not key.upper().startswith("GIT_")}
    environment.update(GIT_NO_REPLACE_OBJECTS="1", GIT_OPTIONAL_LOCKS="0")

    def git(*args: str, input_bytes: bytes | None = None, timeout: int = 30) -> bytes:
        command = ["git", "-C", str(root), "-c", "core.fsmonitor=false", "-c", "core.untrackedCache=false", *args]
        if input_bytes is None:
            return subprocess.check_output(command, timeout=timeout, env=environment)
        return subprocess.check_output(command, timeout=timeout, env=environment, input=input_bytes)

    git_root = git("rev-parse", "--show-toplevel").decode("utf-8").strip()
    require(bool(git_root) and Path(git_root).resolve() == root.resolve(),
            "Git source root does not match the requested source root.")
    commit = git("rev-parse", "HEAD").decode("ascii").strip()
    require(re.fullmatch(r"[0-9a-f]{40}", commit) is not None
            and any(digit != "0" for digit in commit), "Source commit ID is invalid.")
    index = git("ls-files", "-v", "--stage", "-z")
    require(bool(index) and index.endswith(b"\0"), "The tracked source index is empty or malformed.")
    paths: dict[str, Path] = {}
    indexed: dict[str, tuple[bytes, bytes]] = {}
    for entry in index[:-1].split(b"\0"):
        header, separator, raw_name = entry.partition(b"\t")
        fields = header.split(b" ")
        require(bool(separator) and len(fields) == 4, "A tracked source index entry is malformed.")
        flag, mode, object_id, stage = fields
        require(flag == b"H", "Tracked sources must not use assume-unchanged or skip-worktree flags "
                "or contain unresolved index entries.")
        require(mode in (b"100644", b"100755") and stage == b"0",
                "Tracked sources must be regular files without unresolved index stages.")
        require(re.fullmatch(rb"[0-9a-f]{40}", object_id) is not None
                and any(digit != ord("0") for digit in object_id), "A tracked source object ID is invalid.")
        name = raw_name.decode("utf-8")
        require("\\" not in name and name not in paths, "A tracked source path is ambiguous or duplicated.")
        path = manage.contained(root, name)
        require(path.is_file(), f"A tracked source file is missing: {name}")
        paths[name] = path
        indexed[name] = (mode, object_id)
    names = sorted(paths)
    encoded_names = [name.encode("utf-8") for name in names]
    attribute_input = b"\0".join(encoded_names) + b"\0"
    known_paths = set(encoded_names)
    project_dirs = {name.rpartition("/")[0] for name in names if name.endswith(".csproj")}

    def source_attributes() -> tuple[tuple[bytes, bytes, bytes], ...]:
        output = git("check-attr", "--all", "--stdin", "-z", input_bytes=attribute_input)
        if not output:
            return ()
        require(output.endswith(b"\0"), "Git returned malformed source attributes.")
        values = output[:-1].split(b"\0")
        require(len(values) % 3 == 0, "Git returned malformed source attributes.")
        attributes: dict[tuple[bytes, bytes], bytes] = {}
        for offset in range(0, len(values), 3):
            name, attribute, value = values[offset:offset + 3]
            key = (name, attribute)
            require(name in known_paths and bool(attribute) and key not in attributes,
                    "Git returned malformed source attributes.")
            require(attribute != b"filter", "Tracked sources must not use Git clean filters.")
            attributes[key] = value
        return tuple(sorted((name, attribute, value) for (name, attribute), value in attributes.items()))

    def check_ignored_paths() -> None:
        output = git("ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z")
        if not output:
            return
        require(output.endswith(b"\0"), "Git returned malformed ignored source paths.")
        for raw in output[:-1].split(b"\0"):
            path = raw.decode("utf-8")
            directory = path.endswith("/")
            parts = path.rstrip("/").split("/")
            parents = parts if directory else parts[:-1]
            require(bool(parents) and (
                parents[0] in {"artifacts", "TestResults"} or
                any(name in {"__pycache__", ".pytest_cache"} or
                    name in {"bin", "obj"} and "/".join(parents[:index]) in project_dirs
                    for index, name in enumerate(parents))
            ), f"Remove ignored non-output files before producing source-bound native suite evidence: {path!r}")

    attributes = source_attributes()
    require(not git("status", "--porcelain", "--untracked-files=normal").strip(),
            "Commit source changes before producing source-bound native suite evidence.")
    check_ignored_paths()
    committed = git("ls-tree", "-r", "-z", "--full-tree", commit)
    require(bool(committed) and committed.endswith(b"\0"), "The committed source tree is empty or malformed.")
    tree: dict[str, tuple[bytes, bytes]] = {}
    for entry in committed[:-1].split(b"\0"):
        header, separator, raw_name = entry.partition(b"\t")
        fields = header.split(b" ")
        require(bool(separator) and len(fields) == 3 and fields[1] == b"blob",
                "The committed source tree is malformed or contains nonregular entries.")
        name = raw_name.decode("utf-8")
        require(name not in tree, "The committed source tree contains duplicate paths.")
        tree[name] = (fields[0], fields[2])
    require(tree == indexed, "The tracked source index does not match the source commit.")
    require(source_attributes() == attributes, "Git source attributes changed during inventory.")
    files = [{"path": name, "sha256": source_file_digest(paths[name], name, indexed[name][1])}
             for name in names]
    require(source_attributes() == attributes, "Git source attributes changed during inventory.")
    final_git_root = git("rev-parse", "--show-toplevel").decode("utf-8").strip()
    require(bool(final_git_root) and Path(final_git_root).resolve() == root.resolve(),
            "Git source root changed while the inventory was collected.")
    require(git("rev-parse", "HEAD").decode("ascii").strip() == commit,
            "Source commit changed while the inventory was collected.")
    require(git("ls-files", "-v", "--stage", "-z") == index,
            "Tracked source index changed while the inventory was collected.")
    check_ignored_paths()
    require(not git("status", "--porcelain", "--untracked-files=normal").strip(),
            "Source inputs changed while the inventory was collected.")
    encoded = json.dumps(files, ensure_ascii=True, sort_keys=True).encode()
    return {"commit": commit, "sha256": hashlib.sha256(encoded).hexdigest(), "files": files}


def validate_suite_inventory(root: Path, tracked_paths: Iterable[str]) -> None:
    actual = set()
    for path in tracked_paths:
        if not path.startswith("tests/") or not path.lower().endswith(".csproj"):
            continue
        project = manage.contained(root, path)
        try:
            declaration = ET.parse(project).getroot()
        except ET.ParseError as error:
            raise ValueError(f"Cannot classify malformed test project XML: {path}") from error
        if any((value.text or "").strip().lower() == "true"
               for value in declaration.findall(".//{*}IsTestProject")):
            actual.add(path)
    expected = {f"tests/{name}/{name}.csproj" for name in (*SUITES, *EXCLUDED)}
    if actual != expected:
        added = ", ".join(sorted(actual - expected)) or "none"
        missing = ", ".join(sorted(expected - actual)) or "none"
        raise ValueError("Every test project must be explicitly classified in the native suite gate. "
                         f"Unclassified: {added}; missing: {missing}.")


def run_recorded(arguments: list[str], log: Path, environment: dict[str, str],
                 *, timeout: int, expected_exit: int = 0) -> None:
    with log.open("wb") as stream:
        result = subprocess.run(arguments, cwd=ROOT, env=environment, stdout=stream,
                                stderr=subprocess.STDOUT, timeout=timeout, check=False)
    require(result.returncode == expected_exit,
            f"Command exited {result.returncode}, expected {expected_exit}; see {log}.")


def verify_publish(log: Path, executable: Path) -> str:
    require(executable.is_file(), f"The native executable is missing: {executable}")
    return native_publish.verify_log(log, manage.MAX_JSON_BYTES)


def verify_run(trx: Path, proof: Path, framework: str, rid: str, *, project: str | None = None) -> NativeRunSnapshot:
    receipt, root, proof_value, trx_sha256, proof_sha256 = native_receipt.prepare_receipt(
        trx, proof, framework, rid
    )
    verify_process(proof_value, rid, framework)
    require(not receipt["failedTestIds"] and (project is not None or not receipt["skippedTestIds"]),
            "The native suite has failed or skipped methods.")
    inventory = applicable_cases(root, project, rid)
    require(has_proof_case(inventory), "The same-process native proof test did not pass.")
    return NativeRunSnapshot(receipt, sum(inventory.values()), inventory, trx_sha256, proof_sha256)


def verify_process(value: object, rid: str, framework: str) -> None:
    system, architecture = rid.split("-")
    require(isinstance(value, dict)
            and value.get("os") == system and value.get("processArchitecture") == architecture
            and value.get("osArchitecture") == architecture,
            "The same-process proof does not match the selected native OS/architecture.")
    runtime_majors = {"net8.0": 8, "net10.0": 10, "net11.0": 11}
    require(framework in runtime_majors and type(value.get("runtimeMajor")) is int
            and value["runtimeMajor"] == runtime_majors[framework],
            "The same-process proof does not match the selected .NET runtime.")


def verify_managed_proof(value: object) -> None:
    require(isinstance(value, dict) and value.get("nativeAot") is False
            and type(value.get("jitCompiledMethods")) is int and value["jitCompiledMethods"] > 0,
            "The matching managed control must report false with a positive JIT count.")


def case_inventory(trx: Path) -> Counter[tuple[str, str, str]]:
    root, _, _ = native_receipt.parse_trx_document(trx)
    return case_inventory_from_root(root)


def case_inventory_from_root(root: ET.Element) -> Counter[tuple[str, str, str]]:
    inventory: Counter[tuple[str, str, str]] = Counter()
    for (class_name, method, display, _), count in case_outcomes_from_root(root).items():
        inventory[(class_name, method, display)] += count
    return inventory


def os_cases(project: str | None, os_name: str) -> Counter[tuple[str, str, str]]:
    return Counter((f"{suite}.{class_name}", method, method + suffix)
                   for required_os, suite, class_name, method, suffixes in OS_ONLY_CASES
                   if suite == project and required_os == os_name for suffix in suffixes)


def os_exclusions(project: str | None, rid: str) -> Counter[tuple[str, str, str]]:
    return os_cases(project, "linux" if rid.startswith("win-") else "win")


def describe_exclusions(exclusions: Counter[tuple[str, str, str]]) -> list[dict[str, str]]:
    return [{"className": class_name, "methodName": method, "displayName": display}
            for class_name, method, display in sorted(exclusions)]


def applicable_cases(root: ET.Element, project: str | None, rid: str,
                     *, require_complete_trx: bool = False) -> Counter[tuple[str, str, str]]:
    passed: Counter[tuple[str, str, str]] = Counter()
    skipped: Counter[tuple[str, str, str]] = Counter()
    exclusions = os_exclusions(project, rid)
    excluded_os = ("Linux" if rid.startswith("win-") else "Windows") if exclusions else None
    outcomes = case_outcomes_from_root(root, excluded_os=excluded_os, require_execution_ids=require_complete_trx)
    for (class_name, method, display, outcome), count in outcomes.items():
        require(outcome in (native_receipt.PASSED_OUTCOME, native_receipt.SKIPPED_OUTCOME),
                "Every applicable case must pass.")
        cases = passed if outcome == native_receipt.PASSED_OUTCOME else skipped
        cases[(class_name, method, display)] += count
    require(skipped == exclusions and not (passed.keys() & exclusions.keys()),
            "Skipped cases do not match the exact platform exclusions.")
    required = os_cases(project, rid.partition("-")[0])
    require(all(passed[case] == count for case, count in required.items()),
            "The applicable platform-only cases must each pass exactly once.")
    if skipped or require_complete_trx:
        verify_trx_summary(root, sum(passed.values()), sum(skipped.values()), required=require_complete_trx)
    if require_complete_trx:
        require(sum(count for (class_name, method, _), count in passed.items()
                    if class_name == PROOF_CLASS and method == PROOF_METHOD) == 1,
                "A complete TRX requires exactly one passing same-process proof case.")
    return passed


def verify_trx_summary(root: ET.Element, passed: int, skipped: int, *, required: bool) -> None:
    summaries = root.findall(native_receipt.element("ResultSummary"))
    require(len(summaries) == 1 or (not summaries and not required),
            "A complete TRX requires exactly one ResultSummary.")
    if not summaries:
        return
    summary = summaries[0]
    require(summary.get("outcome") in ("Completed", "Passed"),
            "The TRX summary does not indicate a successful run.")
    sections = summary.findall(native_receipt.element("Counters"))
    require(len(sections) == 1 or (not sections and not required),
            "A complete TRX requires exactly one Counters section.")
    if not sections:
        return
    counters = sections[0]
    expected = dict.fromkeys(native_receipt.UNSUCCESSFUL_COUNTERS, 0)
    expected.update(total=passed + skipped, executed=passed, passed=passed, notExecuted=skipped)
    for name, count in expected.items():
        value = counters.get(name)
        if required or value is not None:
            require(value is not None, f"The complete TRX summary is missing counter {name}.")
            assert value is not None
            require(value.isascii() and value.isdecimal() and (value.lstrip("0") or "0") == str(count),
                    f"TRX counter {name} contradicts the passing cases and verified platform exclusions.")


def case_outcomes_from_root(root: ET.Element, *, excluded_os: str | None = None, require_execution_ids: bool = False
                            ) -> Counter[tuple[str, str, str, str | None]]:
    if root.tag != native_receipt.element("TestRun"):
        raise ValueError("The TRX root must be a TestRun.")
    definition_sections = root.findall(native_receipt.element("TestDefinitions"))
    result_sections = root.findall(native_receipt.element("Results"))
    if len(definition_sections) != 1 or len(result_sections) != 1:
        raise ValueError("The TRX must contain exactly one TestDefinitions and Results section.")
    definitions_node, results_node = definition_sections[0], result_sections[0]
    definitions: dict[str, tuple[str, str]] = {}
    declared_executions: dict[str, str] = {}
    for entry in definitions_node.findall(native_receipt.element("UnitTest")):
        methods = entry.findall(native_receipt.element("TestMethod"))
        if len(methods) != 1:
            raise ValueError("The TRX must contain exactly one method per test definition.")
        method = methods[0]
        test_id = entry.get("id")
        class_name = method.get("className")
        name = method.get("name")
        if not test_id or not test_id.strip():
            raise ValueError("The TRX test definition ID is missing.")
        if not class_name or not class_name.strip() or not name or not name.strip():
            raise ValueError("The TRX test class or method is missing.")
        if test_id in definitions:
            raise ValueError("The TRX contains a duplicate test definition ID.")
        definitions[test_id] = (class_name, name)
        executions = entry.findall(native_receipt.element("Execution"))
        if require_execution_ids or executions:
            execution = executions[0].get("id") if len(executions) == 1 else None
            if not execution or not execution.strip():
                raise ValueError("The TRX test definition has an invalid execution ID.")
            declared_executions[test_id] = execution
    inventory: Counter[tuple[str, str, str, str | None]] = Counter()
    observed: set[str] = set()
    observed_executions: set[str] = set()
    missing_execution_ids = False
    for entry in results_node.findall(native_receipt.element("UnitTestResult")):
        test_id = entry.get("testId")
        display = entry.get("testName")
        if not display or not display.strip():
            raise ValueError("The TRX case display name is missing.")
        if test_id is None or test_id not in definitions:
            raise ValueError("The TRX case definition is missing.")
        execution = entry.get("executionId")
        if execution is None:
            missing_execution_ids = True
        else:
            require(bool(execution.strip()), "The TRX execution ID is missing.")
            require(execution not in observed_executions, "The TRX contains a duplicate execution ID.")
            observed_executions.add(execution)
        if test_id in declared_executions:
            require(execution is not None, "The TRX execution ID is missing.")
            require(execution == declared_executions[test_id], "The TRX execution ID does not match its test definition.")
        outcome = entry.get("outcome")
        if outcome == native_receipt.SKIPPED_OUTCOME and excluded_os is not None:
            traces = entry.findall(native_receipt.element("Output") + "/" + native_receipt.element("DebugTrace"))
            reasons = [line.strip() for trace in traces for line in (trace.text or "").splitlines()
                       if line.strip().startswith("Skipped:")]
            require(reasons == [f"Skipped: Test is restricted to run on the following operating systems: `{excluded_os}`."],
                    "The TRX skip reason does not establish a platform restriction.")
        observed.add(test_id)
        inventory[(*definitions[test_id], display, outcome)] += 1
    if not inventory:
        raise ValueError("The TRX contains no test results.")
    if definitions.keys() - observed:
        raise ValueError("The TRX has test definitions without results.")
    require(not observed_executions or not missing_execution_ids, "The TRX execution ID is missing.")
    return inventory


def has_proof_case(inventory: Counter[tuple[str, str, str]]) -> bool:
    return any(class_name == PROOF_CLASS and method == PROOF_METHOD
               for class_name, method, _ in inventory)


def trx_display_name(display: str) -> str:
    # TUnit escapes XML-incompatible control characters when writing TRX names.
    return re.sub(r"[\x00-\x08\x0b\x0c\x0e-\x1f\ufffe\uffff]",
                  lambda match: f"\\u{ord(match[0]):04x}", display)


def read_discovery(path: Path, project: str) -> tuple[dict[str, tuple], Counter[tuple[str, str, str]], str]:
    raw = manage.read_json_bytes(path)
    document = manage.parse_json_bytes(raw)
    require(isinstance(document, dict) and type(document.get("schemaVersion")) is int
            and document["schemaVersion"] == 1 and isinstance(document.get("tests"), list)
            and bool(document["tests"]), "Invalid or empty TUnit discovery document.")
    identities: dict[str, tuple] = {}
    cases: Counter[tuple[str, str, str]] = Counter()
    for entry in document["tests"]:
        require(isinstance(entry, dict) and isinstance(entry.get("type"), dict),
                "Invalid TUnit discovered case.")
        details = entry["type"]
        uid, display = entry.get("uid"), entry.get("displayName")
        assembly, namespace, class_name, method, returns = (
            details.get(key) for key in ("assemblyFullName", "namespace", "typeName", "methodName", "returnTypeFullName")
        )
        arity, parameters = details.get("methodArity"), details.get("parameterTypeFullNames")
        require(all(isinstance(value, str) and value.strip()
                    for value in (uid, display, assembly, class_name, method, returns))
                and isinstance(namespace, str) and type(arity) is int and arity >= 0
                and isinstance(parameters, list)
                and all(isinstance(value, str) and value.strip() for value in parameters),
                "Invalid TUnit discovered identity or signature.")
        require(assembly.partition(",")[0] == project,
                f"TUnit discovered a case outside the selected test assembly: {project}")
        require(uid not in identities, "Duplicate TUnit discovered case UID.")
        full_name = f"{namespace}.{class_name}" if namespace else class_name
        identities[uid] = (assembly, full_name, method, arity, tuple(parameters), returns, display)
        case = (full_name, method, trx_display_name(display))
        require(case not in cases, "Discovered case names are ambiguous in TRX.")
        cases[case] = 1
    return identities, cases, hashlib.sha256(raw).hexdigest()


def discovery_identity_digest(identities: dict[str, tuple]) -> str:
    hasher = hashlib.sha256()
    for uid in sorted(identities):
        record = json.dumps((uid, *identities[uid]), ensure_ascii=True, separators=(",", ":"))
        hasher.update(record.encode("ascii") + b"\n")
    return hasher.hexdigest()


def verify_discovery(native: Path, managed: Path, executed: Counter[tuple[str, str, str]], project: str) -> dict:
    native_ids, native_cases, native_sha = read_discovery(native, project)
    managed_ids, _, managed_sha = read_discovery(managed, project)
    require(native_ids == managed_ids, "Native and managed discovered case identities or signatures differ.")
    require(native_cases == executed, "Discovered and executed case inventories differ.")
    require_retained_digest(native, native_sha, manage.MAX_JSON_BYTES, "Native discovery")
    require_retained_digest(managed, managed_sha, manage.MAX_JSON_BYTES, "Managed discovery")
    return {"cases": len(native_ids), "nativeSha256": native_sha, "managedSha256": managed_sha,
            "identitySha256": discovery_identity_digest(native_ids)}


def verify_control(trx: Path, native_inventory: Counter[tuple[str, str, str]], proof: Path,
                   framework: str, rid: str, rejected: Path, *, project: str | None = None) -> ManagedControlSnapshot:
    root, outcomes, trx_sha256 = native_receipt.parse_trx_document(trx)
    require(outcomes.get(PROOF_METHOD) == "Passed"
            and (project is not None or all(v == "Passed" for v in outcomes.values())),
            "Every managed baseline method, including the proof method, must pass.")
    value, proof_sha256, proof_bytes = native_receipt.read_proof(proof)
    verify_process(value, rid, framework)
    control_cases = applicable_cases(root, project, rid)
    require(has_proof_case(control_cases), "The same-process managed proof test did not pass.")
    require(control_cases == native_inventory,
            "Native and managed runs must execute the same classes, methods and parameterized cases.")
    verify_managed_proof(value)
    require(not rejected.exists(), "The rejected-control receipt path must be fresh.")
    diagnostics = io.StringIO()
    with contextlib.redirect_stderr(diagnostics):
        result = native_receipt.main([
            "--trx", str(trx), "--native-proof", str(proof), "--framework", framework,
            "--rid", rid, "--output", str(rejected),
        ], _managed_control_proof=proof_bytes)
    diagnostic = diagnostics.getvalue().strip()
    require(result == 1 and not rejected.exists()
            and diagnostic == f"Native receipt error: {native_receipt.NATIVE_PROOF_ERROR}",
            f"The receipt converter did not reject the managed control as non-native "
            f"(exit {result}): {diagnostic or 'no diagnostic'}")
    require_retained_digest(trx, trx_sha256, native_receipt.MAX_TRX_BYTES, "Managed TRX")
    require_retained_digest(proof, proof_sha256, native_receipt.MAX_PROOF_BYTES, "Managed proof")
    return ManagedControlSnapshot(trx_sha256, proof_sha256)


def write_json(path: Path, value: dict) -> None:
    path.write_text(json.dumps(value, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def managed_suite_assembly(suite: Path, name: str) -> Path:
    directory = manage.contained(suite, f"build/bin/{name}")
    assemblies = list(directory.rglob(name + ".dll"))
    require(len(assemblies) == 1, "Exactly one matching managed test assembly is required.")
    return manage.contained(suite, assemblies[0].relative_to(suite).as_posix())


def missing_fixture_settings(name: str, environment: dict[str, str]) -> list[str]:
    missing = []
    for setting, kind in FIXTURE_INPUTS.get(name, {}).items():
        value = environment.get(setting, "")
        if (not value.strip()
                or (kind == "program" and shutil.which(value, path=environment.get("PATH", "")) is None)
                or (kind == "file" and not Path(value).is_file())
                or (kind == "directory" and not Path(value).is_dir())
                or (setting == "XREGISTRY_TEST_AIORTC" and not all(
                    (Path(value) / package / "__init__.py").is_file() for package in ("aiortc", "aiohttp")))
                or (setting == "XREGISTRY_TEST_MQTT_PAHO" and not
                    (Path(value) / "paho" / "mqtt" / "__init__.py").is_file())
                or (kind == "port" and (re.fullmatch(r"0*[0-9]{1,5}", value) is None
                                        or not 1 <= int(value[-5:]) <= 65535))
                or (kind == "turn-password" and re.fullmatch(r"[0-9a-fA-F]{32}", value) is None)):
            missing.append(setting)
    return missing


def execute_suite(name: str, framework: str, rid: str, run: Path,
                  environment: dict[str, str], *, check_discovery: bool = False) -> dict:
    require(name in SUITES or name in supplemental_suites(framework),
            "The native suite is not in the classified inventory.")
    missing = missing_fixture_settings(name, environment)
    require(not missing, f"{name} requires fixture settings before publish: {', '.join(missing)}.")
    if rid.startswith("linux-") and name in LOCAL_STORAGE_SUITES:
        scratch = environment.get("TMPDIR")
        require(bool(scratch), f"{name} requires an ext4 scratch directory in TMPDIR.")
        magic = subprocess.check_output(["stat", "-f", "-c", "%t", "--", scratch], timeout=15, env=environment)
        require(magic.strip() == b"ef53", f"{name} requires local ext4 scratch storage before publish.")
    suite = run / name
    suite.mkdir()
    native = suite / "native"
    build = suite / "build"
    project = ROOT / "tests" / name / (name + ".csproj")
    executable = native / (name + (".exe" if rid.startswith("win-") else ""))
    publish_log = suite / "publish.log"
    run_recorded([
        "dotnet", "publish", str(project), "-c", "Release", "-f", framework, "-r", rid,
        "--self-contained", "--artifacts-path", str(build), "-p:PublishAot=true",
        "-p:IsAotCompatible=true", "-p:TrimmerSingleWarn=false", "-p:IlcTreatWarningsAsErrors=true",
        "-p:SuppressTrimAnalysisWarnings=false", "-p:UseSharedCompilation=false", "-o", str(native),
        "--nologo", "-v", "minimal",
    ], publish_log, environment, timeout=1800)
    publish_sha256 = verify_publish(publish_log, executable)
    managed = managed_suite_assembly(suite, name)
    executable_sha256 = digest(executable)
    managed_sha256 = digest(managed)
    run_recorded(["dotnet", "--info"], suite / "dotnet-info.log", environment, timeout=30)
    if name == "XRegistry.Bridge.Tests":
        # MTP changes the working directory to the test output, which can be outside the checkout.
        environment = environment | {"XREGISTRY_BRIDGE_TEST_ROOT": str(ROOT)}
    discovery_paths = (suite / "native-discovery.json", suite / "managed-discovery.json")
    discovery_hashes = None
    if check_discovery:
        discovery_args = ["--list-tests", "json", "--no-ansi"]
        run_recorded([str(executable), *discovery_args], discovery_paths[0], environment, timeout=120)
        native_discovery_sha = manage.sha256(manage.read_json_bytes(discovery_paths[0]))
        run_recorded(["dotnet", str(managed), *discovery_args], discovery_paths[1],
                     environment, timeout=120)
        discovery_hashes = (native_discovery_sha, manage.sha256(manage.read_json_bytes(discovery_paths[1])))
    proof = suite / "proof.json"
    native_environment = environment | {"XREGISTRY_NATIVE_PROOF_PATH": str(proof)}
    if name == "XRegistry.Bridge.Tests":
        native_environment["XREGISTRY_BRIDGE_REQUIRE_NATIVE"] = "1"
    common = ["--minimum-expected-tests", "1", "--zero-tests-policy", "strict",
              "--timeout", "5m", "--no-ansi", "--report-trx"]
    run_recorded([str(executable), *common, "--report-trx-filename", "native.trx",
                  "--results-directory", str(suite / "results")],
                 suite / "native.log", native_environment, timeout=360)
    native_trx = suite / "results" / "native.trx"
    snapshot = verify_run(native_trx, proof, framework, rid, project=name)
    control_environment = environment | {"XREGISTRY_NATIVE_PROOF_PATH": str(suite / "managed-proof.json")}
    control_environment.pop("XREGISTRY_BRIDGE_REQUIRE_NATIVE", None)
    run_recorded([
        "dotnet", str(managed), *common, "--report-trx-filename", "control.trx",
        "--results-directory", str(suite / "control-results"),
    ], suite / "managed.log", control_environment, timeout=360)
    control = verify_control(suite / "control-results" / "control.trx", snapshot.inventory,
                             suite / "managed-proof.json",
                             framework, rid, suite / "rejected-receipt.json", project=name)
    exclusions = os_exclusions(name, rid)
    discovery = None
    if discovery_hashes is not None:
        discovery = verify_discovery(*discovery_paths, snapshot.inventory + exclusions, name)
        require((discovery["nativeSha256"], discovery["managedSha256"]) == discovery_hashes,
                "TUnit discovery files changed after listing the cases.")
    require_retained_digest(native_trx, snapshot.trx_sha256, native_receipt.MAX_TRX_BYTES, "Native TRX")
    require_retained_digest(proof, snapshot.proof_sha256, native_receipt.MAX_PROOF_BYTES, "Native proof")
    require_retained_digest(publish_log, publish_sha256, manage.MAX_JSON_BYTES, "Native publish log")
    require(digest(executable) == executable_sha256, "Native executable changed after publish verification.")
    require(digest(managed) == managed_sha256, "Managed control assembly changed after publish verification.")
    method_counts: Counter[tuple[str, str]] = Counter()
    for (class_name, method, _), count in snapshot.inventory.items():
        method_counts[(class_name, method)] += count
    require(sum(method_counts.values()) == snapshot.cases, "Native method and case inventories disagree.")
    method_inventory = {
        "schemaVersion": 1, "kind": "development-native-tunit-method-inventory", "releaseQualified": False,
        "project": name, "framework": framework, "rid": rid,
        "trxSha256": snapshot.trx_sha256, "proofSha256": snapshot.proof_sha256,
        "managedTrxSha256": control.trx_sha256, "managedProofSha256": control.proof_sha256,
        "methodGroups": [
            {"className": class_name, "methodName": method, "passedCases": count}
            for (class_name, method), count in sorted(method_counts.items())
        ],
    }
    inventory_bytes = native_receipt.encoded(method_inventory)
    inventory_path = suite / "method-inventory.json"
    with inventory_path.open("xb") as stream:
        stream.write(inventory_bytes)
    inventory_sha256 = hashlib.sha256(inventory_bytes).hexdigest()
    require_retained_digest(inventory_path, inventory_sha256, len(inventory_bytes), "Native method inventory")
    receipt = native_receipt.encoded(snapshot.receipt)
    receipt_path = suite / "receipt.json"
    with receipt_path.open("xb") as stream:
        stream.write(receipt)
    receipt_sha256 = hashlib.sha256(receipt).hexdigest()
    require_retained_digest(receipt_path, receipt_sha256, len(receipt), "Native receipt")
    result = {
        "project": name, "outcome": "passed", "cases": snapshot.cases,
        "observedMethodGroups": len(method_counts), "executableSha256": executable_sha256,
        "managedSha256": managed_sha256, "trxSha256": snapshot.trx_sha256,
        "proofSha256": snapshot.proof_sha256, "managedTrxSha256": control.trx_sha256,
        "managedProofSha256": control.proof_sha256, "receiptSha256": receipt_sha256,
        "publishLogSha256": publish_sha256,
        "methodInventorySha256": inventory_sha256,
    }
    if discovery is not None:
        result["discovery"] = discovery
    if exclusions:
        result["platformExcludedCases"] = describe_exclusions(exclusions)
    return result


def build_observed_test_id_report(run: Path, source: dict, projects: list[str], suites: list[dict],
                                  framework: str, rid: str, *,
                                  require_complete_trx: bool = False) -> tuple[bytes, dict, list[dict], list[dict]]:
    require(isinstance(source, dict) and isinstance(source.get("commit"), str)
            and re.fullmatch(r"[a-f0-9]{40}", source["commit"]) is not None
            and isinstance(source.get("sha256"), str) and manage.HASH.fullmatch(source["sha256"]) is not None
            and isinstance(source.get("files"), list), "The source inventory is invalid.")
    def captured_input(relative: Path) -> tuple[Path, str]:
        name = relative.as_posix()
        hashes = [entry.get("sha256") for entry in source["files"]
                  if isinstance(entry, dict) and entry.get("path") == name]
        require(len(hashes) == 1 and isinstance(hashes[0], str) and manage.HASH.fullmatch(hashes[0]) is not None,
                f"The source inventory must contain one valid digest for {name}.")
        return manage.contained(ROOT, name), hashes[0]

    ledger_path, ledger_sha256 = captured_input(manage.LEDGER)
    scope_path, scope_sha256 = captured_input(manage.SCOPE)
    lock_path, lock_sha256 = captured_input(manage.LOCK)
    ledger = manage.read_verified_json(ledger_path, ledger_sha256, "The requirement ledger changed.")
    lock = manage.read_verified_json(lock_path, lock_sha256, "Specification lock changed.")
    require(bool(projects) and len(projects) == len(suites) and len(projects) == len(set(projects))
            and (all(project in SUITES for project in projects) or set(projects) == set(supplemental_suites(framework))),
            "The observed method report requires distinct classified projects.")

    inventories: list[dict] = []
    inventory_fields = {
        "schemaVersion", "kind", "releaseQualified", "project", "framework", "rid",
        "trxSha256", "proofSha256", "managedTrxSha256", "managedProofSha256", "methodGroups",
    }
    for project, suite in zip(projects, suites, strict=True):
        require(isinstance(suite, dict) and suite.get("project") == project
                and suite.get("outcome") == "passed"
                and isinstance(suite.get("methodInventorySha256"), str)
                and manage.HASH.fullmatch(suite["methodInventorySha256"]) is not None,
                "A successful suite and its method-inventory digest are required.")
        path = manage.contained(run, f"{project}/method-inventory.json")
        inventory = manage.read_verified_json(
            path, suite["methodInventorySha256"], f"The observed method inventory changed: {project}"
        )
        require(isinstance(inventory, dict) and set(inventory) == inventory_fields
                and type(inventory.get("schemaVersion")) is int and inventory["schemaVersion"] == 1
                and inventory.get("kind") == "development-native-tunit-method-inventory"
                and inventory.get("releaseQualified") is False
                and inventory.get("project") == project and inventory.get("framework") == framework
                and inventory.get("rid") == rid and isinstance(inventory.get("methodGroups"), list)
                and bool(inventory["methodGroups"])
                and all(isinstance(suite.get(key), str) and manage.HASH.fullmatch(suite[key]) is not None
                        and inventory.get(key) == suite[key]
                        for key in ("trxSha256", "proofSha256", "managedTrxSha256", "managedProofSha256")),
                f"The observed method inventory is invalid: {project}")
        inventories.append(inventory)

    require(isinstance(ledger, dict) and isinstance(ledger.get("requirements"), list),
            "The requirement ledger is invalid.")
    selected_rows = list(manage.selected_release_rows(ROOT, ledger, lock, scope_sha256=scope_sha256))
    require(bool(selected_rows), "The selected requirement inventory is empty.")
    mapped = native_identities.map_observed_test_ids({"requirements": selected_rows}, inventories)
    for project, suite, inventory in zip(projects, suites, inventories, strict=True):
        groups = inventory["methodGroups"]
        require(type(suite.get("observedMethodGroups")) is int and suite["observedMethodGroups"] == len(groups)
                and type(suite.get("cases")) is int
                and suite["cases"] == sum(group["passedCases"] for group in groups),
                f"The observed method counts do not match the suite: {project}")
    document = {
        "schemaVersion": 1,
        "kind": "development-observed-ledger-method-groups",
        "releaseQualified": False,
        "discoveryCompletenessEstablished": False,
        "overloadIdentityAvailable": False,
        "framework": framework,
        "rid": rid,
        "sourceCommit": source["commit"],
        "sourceSha256": source["sha256"],
        "ledgerSha256": ledger_sha256,
        "scopeSha256": scope_sha256,
        "lockSha256": lock_sha256,
        "requirementScope": "selected-release-sources",
        "selectedRequirements": len(selected_rows),
        "supersededRequirementsExcluded": len(ledger["requirements"]) - len(selected_rows),
        "selectedProjects": projects,
        "allGenericProjectsSelected": set(projects) == set(SUITES),
        "excludedProjects": sorted(excluded_projects(projects)),
        "methodInventories": [
            {"project": project, "sha256": suite["methodInventorySha256"],
             "executableSha256": suite.get("executableSha256"), "managedSha256": suite.get("managedSha256"),
             "publishLogSha256": suite.get("publishLogSha256")}
            for project, suite in zip(projects, suites, strict=True)
        ],
        "candidateLimitPerTestId": native_identities.MAX_CANDIDATES_PER_ID,
        "testIds": mapped,
    }
    checked_discoveries = []
    signature_observations: dict[tuple[str, str, str], dict[str, int | str]] = {}
    requested_signatures = {item["testId"] for item in mapped if manage.NATIVE_SIGNATURE_ID.fullmatch(item["testId"])}
    matched_signatures: dict[str, dict] = {}
    discovered_only = []
    for project, suite, inventory in zip(projects, suites, inventories, strict=True):
        exclusions = os_exclusions(project, rid)
        require(suite.get("platformExcludedCases", []) == describe_exclusions(exclusions),
                f"The reported platform exclusions are invalid: {project}")
        executable = project + (".exe" if rid.startswith("win-") else "")
        suite_dir = manage.contained(run, project)
        native_binary = manage.contained(suite_dir, f"native/{executable}")
        publish_log = manage.contained(suite_dir, "publish.log")
        require(verify_publish(publish_log, native_binary) == suite.get("publishLogSha256"),
                f"The retained native publish log differs from the original: {project}")
        for path, key in (
            (native_binary, "executableSha256"),
            (managed_suite_assembly(suite_dir, project), "managedSha256"),
        ):
            expected = suite.get(key)
            require(isinstance(expected, str) and manage.HASH.fullmatch(expected) is not None
                    and path.is_file() and digest(path) == expected,
                    f"Observed method input {path.relative_to(run).as_posix()} changed after verification.")
        artifacts = (
            ("method-inventory.json", "methodInventorySha256", manage.MAX_JSON_BYTES),
            ("results/native.trx", "trxSha256", native_receipt.MAX_TRX_BYTES),
            ("proof.json", "proofSha256", native_receipt.MAX_PROOF_BYTES),
            ("control-results/control.trx", "managedTrxSha256", native_receipt.MAX_TRX_BYTES),
            ("managed-proof.json", "managedProofSha256", native_receipt.MAX_PROOF_BYTES),
        )
        for relative, key, limit in artifacts:
            path = manage.contained(run, f"{project}/{relative}")
            require_retained_digest(path, suite[key], limit, f"Observed method input {project}/{relative}")
        for relative, key, validate in (
            ("proof.json", "proofSha256", native_receipt.require_native_proof),
            ("managed-proof.json", "managedProofSha256", verify_managed_proof),
        ):
            path = manage.contained(run, f"{project}/{relative}")
            value, actual_digest, _ = native_receipt.read_proof(path)
            require(actual_digest == suite[key], f"Observed method input {project}/{relative} changed after verification.")
            verify_process(value, rid, framework)
            validate(value)
        executed_cases = []
        expected_groups = {(group["className"], group["methodName"]): group["passedCases"]
                           for group in inventory["methodGroups"]}
        for relative, key in (("results/native.trx", "trxSha256"),
                              ("control-results/control.trx", "managedTrxSha256")):
            path = manage.contained(run, f"{project}/{relative}")
            trx, _, trx_digest = native_receipt.parse_trx_document(path)
            require(trx_digest == suite[key], f"Observed method input {project}/{relative} changed after verification.")
            cases = applicable_cases(trx, project, rid, require_complete_trx=require_complete_trx)
            require(has_proof_case(cases),
                    f"The retained TRX is missing the same-process proof case: {project}/{relative}")
            groups: Counter[tuple[str, str]] = Counter()
            for (class_name, method, _), count in cases.items():
                groups[(class_name, method)] += count
            require(groups == expected_groups,
                    f"The retained TRX does not match the observed method inventory: {project}/{relative}")
            executed_cases.append(cases)
        require(executed_cases[0] == executed_cases[1],
                f"The retained native and managed TRX cases differ: {project}")
        if "discovery" in suite:
            discovery = suite["discovery"]
            require(isinstance(discovery, dict)
                    and set(discovery) == {"cases", "nativeSha256", "managedSha256", "identitySha256"}
                    and type(discovery["cases"]) is int and discovery["cases"] == suite["cases"] + sum(exclusions.values())
                    and all(isinstance(discovery[key], str) and manage.HASH.fullmatch(discovery[key]) is not None
                            for key in ("nativeSha256", "managedSha256", "identitySha256")),
                    f"The observed discovery summary is invalid: {project}")
            discovered = []
            listed_cases = None
            for flavor in ("native", "managed"):
                relative = f"{project}/{flavor}-discovery.json"
                path = manage.contained(run, relative)
                identities, cases, actual_digest = read_discovery(path, project)
                require(actual_digest == discovery[f"{flavor}Sha256"],
                        f"Observed method input {relative} changed after verification.")
                require_retained_digest(path, discovery[f"{flavor}Sha256"], manage.MAX_JSON_BYTES,
                                        f"Observed method input {relative}")
                discovered.append(identities)
                if listed_cases is None:
                    listed_cases = cases
            require(discovered[0] == discovered[1], f"The checked discovery identities differ: {project}")
            require(executed_cases[0] + exclusions == listed_cases,
                    f"The checked discovery does not match the passing TRX cases: {project}")
            require(discovery_identity_digest(discovered[0]) == discovery["identitySha256"],
                    f"The retained discovery identity digest does not match: {project}")
            signatures: dict[tuple[str, str], Counter[tuple]] = defaultdict(Counter)
            case_counts: Counter[tuple[str, str]] = Counter()
            for assembly, class_name, method, arity, parameters, returns, display in discovered[0].values():
                key = (class_name, method)
                applicable = (class_name, method, trx_display_name(display)) not in exclusions
                signatures[key][(assembly, arity, parameters, returns)] += int(applicable)
                if applicable:
                    case_counts[key] += 1
            require(case_counts == {(g["className"], g["methodName"]): g["passedCases"]
                                    for g in inventory["methodGroups"]},
                    f"The checked discovery case counts do not match the method inventory: {project}")
            for (class_name, method), values in signatures.items():
                if (class_name, method) not in case_counts:
                    discovered_only.append((project, class_name, method))
                observation: dict[str, int | str] = {"discoveredSignatures": len(values)}
                signature_candidates = values.items() if len(values) == 1 or requested_signatures else ()
                for (assembly, arity, parameters, returns), passed_cases in signature_candidates:
                    identity = {
                        "project": project,
                        "className": class_name,
                        "methodName": method,
                        "assemblyFullName": assembly,
                        "methodArity": arity,
                        "parameterTypeFullNames": parameters,
                        "returnTypeFullName": returns,
                    }
                    fingerprint = manage.sha256(native_receipt.encoded(identity))
                    if len(values) == 1:
                        observation["singleDiscoveredSignatureSha256"] = fingerprint
                    selector = f"signature:{fingerprint}"
                    if selector in requested_signatures:
                        require(selector not in matched_signatures, f"Native signature selector is ambiguous: {selector}")
                        matched_signatures[selector] = {
                            "project": project,
                            "className": class_name,
                            "methodName": method,
                            "passedCases": passed_cases,
                            "discoveredSignatures": 1,
                            "singleDiscoveredSignatureSha256": fingerprint,
                        }
                signature_observations[(project, class_name, method)] = observation
            checked_discoveries.append({"project": project, **discovery})
    if checked_discoveries:
        if discovered_only:
            mapped = native_identities.map_observed_test_ids({"requirements": selected_rows}, inventories,
                                                             discovered_only=tuple(discovered_only))
            document["testIds"] = mapped
        document["checkedDiscoveries"] = checked_discoveries
        for item in mapped:
            if candidate := matched_signatures.get(item["testId"]):
                item["candidateGroups"] = [candidate]
                item["observedGroupCount"] = int(candidate["passedCases"] > 0)
                if not candidate["passedCases"]:
                    item["discoveredOnlyGroupCount"] = 1
                continue
            for group in item["candidateGroups"]:
                observation = signature_observations.get((group["project"], group["className"], group["methodName"]))
                if observation is not None:
                    group.update(observation)
    if excluded := {suite["project"]: suite["platformExcludedCases"] for suite in suites if "platformExcludedCases" in suite}:
        document["platformExcludedCases"] = excluded
    document["requirementDiagnostics"] = native_identities.requirement_diagnostics(selected_rows, mapped)
    contents = native_receipt.encoded(document)
    require(len(contents) <= manage.MAX_JSON_BYTES, "The observed test-ID report exceeds its byte limit.")
    for path, expected, label in ((ledger_path, ledger_sha256, "Requirement ledger"),
                                  (scope_path, scope_sha256, "Specification scope"),
                                  (lock_path, lock_sha256, "Specification lock")):
        require_retained_digest(path, expected, manage.MAX_JSON_BYTES, label)
    summary = {
        "file": "observed-test-ids.json",
        "sha256": hashlib.sha256(contents).hexdigest(),
        "testIds": len(mapped),
        "withoutObservedGroups": sum(item["observedGroupCount"] == 0 for item in mapped),
        "withMultipleObservedGroups": sum(item["observedGroupCount"] > 1 for item in mapped),
        "truncatedTestIds": sum(item["candidatesTruncated"] for item in mapped),
    }
    return contents, summary, mapped, selected_rows


def write_observed_test_id_report(run: Path, source: dict, projects: list[str], suites: list[dict],
                                  framework: str, rid: str) -> dict:
    contents, result, _, _ = build_observed_test_id_report(run, source, projects, suites, framework, rid)
    report = manage.contained(run, result["file"])
    with report.open("xb") as stream:
        stream.write(contents)
    require_retained_digest(report, result["sha256"], len(contents), "Observed test-ID report")
    return result


def verify_observed_run(run: Path, source: dict, framework: str, rid: str,
                        *, require_complete: bool = False, supplemental: bool = False) -> ObservedRunIdentity:
    before = manage.read_json(manage.contained(run, "source-before.json"))
    after = manage.read_json(manage.contained(run, "source-after.json"))
    require(before == after == source, "The retained native source inventories do not match the verified checkout.")
    summary_path = manage.contained(run, "summary.json")
    summary_bytes = manage.read_json_bytes(summary_path)
    summary = manage.parse_json_bytes(summary_bytes)
    require(isinstance(summary, dict) and type(summary.get("schemaVersion")) is int and summary["schemaVersion"] == 1
            and summary.get("scope") == "development-native-tunit-suites" and summary.get("releaseQualified") is False
            and summary.get("outcome") == "passed" and summary.get("framework") == framework
            and summary.get("rid") == rid and summary.get("sourceCommit") == source["commit"]
            and summary.get("sourceSha256") == source["sha256"],
            "The retained native summary does not match the requested cell and source.")
    projects, suites = summary.get("selectedProjects"), summary.get("suites")
    require(isinstance(projects, list) and all(isinstance(project, str) for project in projects)
            and isinstance(suites, list) and summary.get("excludedProjects") == excluded_projects(projects),
            "The retained native summary has an invalid suite inventory.")
    if supplemental:
        require(require_complete and set(projects) == set(supplemental_suites(framework)),
                "A supplemental run requires all binding and sample suites for its framework.")
    elif require_complete:
        require(set(projects) == set(SUITES), "A complete retained run requires all generic suites.")
    if require_complete:
        require(all(isinstance(suite, dict) and "discovery" in suite for suite in suites),
                "A complete retained run requires discovery for every selected suite.")
    contents, expected, mapped, selected_rows = build_observed_test_id_report(
        run, source, projects, suites, framework, rid, require_complete_trx=require_complete)
    require(summary.get("observedTestIdReport") == expected, "The retained summary does not match the rebuilt report.")
    require_retained_digest(manage.contained(run, expected["file"]), expected["sha256"], len(contents),
                            "Retained observed test-ID report")
    with tempfile.TemporaryDirectory(prefix="native-control-check-") as scratch:
        for project, suite in zip(projects, suites, strict=True):
            directory = manage.contained(run, project)
            verified = verify_run(manage.contained(directory, "results/native.trx"),
                                  manage.contained(directory, "proof.json"), framework, rid, project=project)
            require(verified.trx_sha256 == suite["trxSha256"] and verified.proof_sha256 == suite["proofSha256"],
                    f"The retained native receipt inputs changed during verification: {project}")
            receipt = native_receipt.encoded(verified.receipt)
            receipt_digest = manage.sha256(receipt)
            require(suite.get("receiptSha256") == receipt_digest,
                    f"The retained summary does not match the rebuilt native receipt: {project}")
            require_retained_digest(manage.contained(directory, "receipt.json"), receipt_digest, len(receipt),
                                    f"Retained native receipt for {project}")
            control = verify_control(manage.contained(directory, "control-results/control.trx"), verified.inventory,
                                     manage.contained(directory, "managed-proof.json"), framework, rid,
                                     Path(scratch) / f"{project}-rejected.json", project=project)
            require(control.trx_sha256 == suite["managedTrxSha256"] and control.proof_sha256 == suite["managedProofSha256"],
                    f"The retained managed control inputs changed during verification: {project}")
    summary_digest = manage.sha256(summary_bytes)
    require_retained_digest(summary_path, summary_digest, len(summary_bytes), "Retained native run summary")
    requirement_test_ids: dict[str, tuple[str, ...]] = {}
    for row in selected_rows:
        if row["review"]["status"] != "informative":
            identifier = row["id"]
            require(identifier not in requirement_test_ids, f"Duplicate selected requirement ID: {identifier}")
            requirement_test_ids[identifier] = tuple(sorted(row["implementation"]["testIds"]))
    return ObservedRunIdentity(
        {suite["project"]: (suite["discovery"]["cases"], suite["discovery"]["identitySha256"])
         for suite in suites if "discovery" in suite},
        summary_digest,
        expected["sha256"],
        {item["testId"]: native_identities.test_id_resolution(item) for item in mapped},
        requirement_test_ids,
        {item["testId"]: item["candidateGroups"][0]["project"]
         for item in mapped if len(item["candidateGroups"]) == 1},
    )


def matrix_test_id_coverage(cells: dict[tuple[str, str], dict[str, tuple[str, str | None]]],
                            sample_tests: frozenset[str] = frozenset()) -> dict:
    test_ids = next(iter(cells.values())).keys()
    require(all(observed.keys() == test_ids for observed in cells.values()),
            "The verified native runs do not report the same source-bound test IDs.")
    ordered_cells = sorted(cells.items())
    gaps = []
    with_verified_exclusions = 0
    frameworks = {framework for framework, _ in cells}
    for test_id in sorted(test_ids):
        signatures: dict[str, list[dict[str, str]]] = defaultdict(list)
        unresolved = []
        passing_frameworks = set()
        excluded_signatures = set()
        applicable_frameworks = frameworks - {"net8.0"} if test_id in sample_tests else frameworks
        for (framework, rid), observed in ordered_cells:
            status, fingerprint = observed[test_id]
            cell = {"framework": framework, "rid": rid}
            if framework not in applicable_frameworks:
                require(status == "not-observed", "A sample-only test was also observed on an unsupported framework.")
                unresolved.append({**cell, "status": "framework-excluded"})
            elif status == "matched" and fingerprint is not None:
                signatures[fingerprint].append(cell)
                passing_frameworks.add(framework)
            else:
                unresolved.append({**cell, "status": status})
                if status == "platform-excluded":
                    excluded_signatures.add(fingerprint)
        if unresolved or len(signatures) != 1:
            gap = {
                "testId": test_id,
                "unresolvedCells": unresolved,
                "signatures": [{"sha256": digest, "cells": matches} for digest, matches in sorted(signatures.items())],
            }
            if (unresolved and len(signatures) == 1 and passing_frameworks == applicable_frameworks
                    and excluded_signatures.issubset(signatures)
                    and all(cell["status"] in ("platform-excluded", "framework-excluded") for cell in unresolved)):
                gap["allApplicableCellsPassed"] = True
                with_verified_exclusions += 1
            gaps.append(gap)
    return {
        "mappedTestIds": len(test_ids),
        "consistentPassingTestIds": len(test_ids) - len(gaps),
        "consistentPassingTestIdsWithVerifiedExclusions": with_verified_exclusions,
        "gaps": gaps,
    }


def matrix_requirement_coverage(requirements: dict[str, tuple[str, ...]], test_id_coverage: dict) -> dict:
    gaps = {gap["testId"]: gap for gap in test_id_coverage["gaps"]}
    unmapped_requirements = []
    unresolved_requirements = []
    requirements_with_verified_exclusions = []
    for requirement_id, test_ids in sorted(requirements.items()):
        if not test_ids:
            unmapped_requirements.append(requirement_id)
        elif missing := [test_id for test_id in test_ids if test_id in gaps]:
            unresolved_requirements.append({"requirementId": requirement_id, "testIds": missing})
            if all(gaps[test_id].get("allApplicableCellsPassed") is True for test_id in missing):
                uncovered_cells: set[tuple[str, str]] = set()
                if len(missing) == len(test_ids):
                    uncovered_cells = set.intersection(*(
                        {(cell["framework"], cell["rid"]) for cell in gaps[test_id]["unresolvedCells"]}
                        for test_id in missing
                    ))
                requirements_with_verified_exclusions.append({
                    "requirementId": requirement_id,
                    "testIds": missing,
                    "cellsWithoutPassingTests": [
                        {"framework": framework, "rid": rid} for framework, rid in sorted(uncovered_cells)
                    ],
                })
    return {
        "applicableRequirements": len(requirements),
        "requirementsWithConsistentPassingTestIds":
            len(requirements) - len(unmapped_requirements) - len(unresolved_requirements),
        "withoutTestIds": unmapped_requirements,
        "withUnresolvedTestIds": unresolved_requirements,
        "withOnlyVerifiedExclusions": requirements_with_verified_exclusions,
    }


def verify_observed_matrix(cells: list[tuple[str, str, Path]], source: dict,
                           supplemental_cells: list[tuple[str, str, Path]] | None = None) -> dict:
    expected = {(framework, rid) for framework in native_receipt.FRAMEWORKS for rid in native_receipt.RIDS}
    require(len(cells) == len(expected) and {(framework, rid) for framework, rid, _ in cells} == expected,
            "The native suite matrix needs exactly one retained run for each framework and RID.")
    supplemental_runs = {(framework, rid): run for framework, rid, run in supplemental_cells or ()}
    if supplemental_cells is not None:
        require(len(supplemental_cells) == len(expected) and set(supplemental_runs) == expected,
                "The supplemental matrix needs exactly one retained run for each framework and RID.")
    validate_suite_inventory(ROOT, (entry["path"] for entry in source["files"]))
    by_framework: dict[str, tuple[str, dict[str, tuple[int, str]]]] = {}
    test_ids_by_cell = {}
    requirement_test_ids = None
    verified_cells = []
    sample_tests: set[str] = set()
    for framework, rid, run in cells:
        verified = verify_observed_run(run, source, framework, rid, require_complete=True)
        discovered = dict(verified.discovery)
        observations = dict(verified.test_ids)
        cell = {"framework": framework, "rid": rid, "summarySha256": verified.summary_sha256,
                "observedReportSha256": verified.observed_report_sha256}
        if supplemental_runs:
            extra = verify_observed_run(supplemental_runs[framework, rid], source, framework, rid,
                                        require_complete=True, supplemental=True)
            require(extra.requirement_test_ids == verified.requirement_test_ids and
                    extra.test_ids.keys() == observations.keys(),
                    "The supplemental run does not match the generic run's requirement mappings.")
            require(set(extra.discovery) == set(supplemental_suites(framework)),
                    "The supplemental discovery does not cover the expected suites.")
            discovered.update(extra.discovery)
            cell["supplementalSummarySha256"] = extra.summary_sha256
            cell["supplementalObservedReportSha256"] = extra.observed_report_sha256
            for test_id, result in extra.test_ids.items():
                if result[0] == "not-observed":
                    continue
                require(observations[test_id][0] == "not-observed",
                        f"Mapped test occurs in both generic and supplemental runs: {test_id}")
                observations[test_id] = result
                if extra.test_projects and extra.test_projects.get(test_id) in SAMPLE_SUITES:
                    sample_tests.add(test_id)
        test_ids_by_cell[framework, rid] = observations
        if requirement_test_ids is None:
            requirement_test_ids = verified.requirement_test_ids
        require(requirement_test_ids == verified.requirement_test_ids,
                "The verified native runs do not report the same source-bound requirement mappings.")
        verified_cells.append(cell)
        if framework not in by_framework:
            by_framework[framework] = (rid, discovered)
            continue
        reference_rid, reference = by_framework[framework]
        for project in discovered:
            require(discovered[project] == reference[project],
                    f"Discovery differs for {project} on {framework}: {rid} versus {reference_rid}.")
    assert requirement_test_ids is not None
    observed_test_ids = next(iter(test_ids_by_cell.values())).keys()
    require(all(test_id in observed_test_ids
                for test_ids in requirement_test_ids.values() for test_id in test_ids),
            "The verified native runs omit test IDs from the source-bound requirement mappings.")
    test_id_coverage = matrix_test_id_coverage(test_ids_by_cell, frozenset(sample_tests))
    return {
        "schemaVersion": 1,
        "scope": "development-native-tunit-matrix",
        "releaseQualified": False,
        "sourceCommit": source["commit"],
        "sourceSha256": source["sha256"],
        "cells": sorted(verified_cells, key=lambda cell: (cell["framework"], cell["rid"])),
        "testIdCoverage": test_id_coverage,
        "requirementCoverage": matrix_requirement_coverage(requirement_test_ids, test_id_coverage),
        "frameworks": [
            {"framework": framework, "rids": sorted(native_receipt.RIDS), "suites": [
                {"project": project, "discoveredCases": count, "identitySha256": identity_sha256}
                for project, (count, identity_sha256) in sorted(discovered.items())
            ]}
            for framework, (_, discovered) in sorted(by_framework.items())
        ],
    }


def verify_observed_matrix_command(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(prog="run_native_suites.py verify-observed-matrix",
                                     description="Verify source and discovery across the retained native suite matrix.")
    parser.add_argument("--cell", action="append", nargs=3, metavar=("FRAMEWORK", "RID", "RUN"), required=True)
    parser.add_argument("--supplemental-cell", action="append", nargs=3, metavar=("FRAMEWORK", "RID", "RUN"))
    parser.add_argument("--output", type=Path, help="Write the verified development matrix report to a new file.")
    parser.add_argument("--require-requirement-coverage", action="store_true",
                        help="Require each applicable requirement to have passing mapped evidence in every cell.")
    parser.add_argument("--expected-ledger-sha256", help="Require this exact committed requirement ledger.")
    args = parser.parse_args(argv)
    try:
        source = source_inventory(ROOT)
        if args.expected_ledger_sha256 is not None:
            require(manage.HASH.fullmatch(args.expected_ledger_sha256) is not None and any(
                item["path"] == manage.LEDGER.as_posix() and item["sha256"] == args.expected_ledger_sha256
                for item in source["files"]
            ), "The verified checkout does not contain the expected requirement ledger.")
        report = verify_observed_matrix(resolve_cells(args.cell), source,
                                        resolve_cells(args.supplemental_cell) if args.supplemental_cell else None)
        require(source_inventory(ROOT) == source, "Source inputs changed while verifying the observed native matrix.")
        if args.require_requirement_coverage:
            require_matrix_requirement_coverage(report["requirementCoverage"])
            require(args.supplemental_cell, "Strict requirement coverage needs supplemental native evidence.")
        if args.output is not None:
            write_new_matrix_report(args.output, report)
        print(f"Verified {len(args.cell)} development native suite cells from one checkout with matching discovery per framework.")
        return 0
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"Native observed matrix verification error: {error}", file=sys.stderr)
        return 1


def require_matrix_requirement_coverage(coverage: dict) -> None:
    require(coverage["applicableRequirements"] > 0, "The selected source has no applicable requirements.")
    verified = {item["requirementId"]: item["cellsWithoutPassingTests"]
                for item in coverage["withOnlyVerifiedExclusions"]}
    unmapped = len(coverage["withoutTestIds"])
    unresolved = sum(item["requirementId"] not in verified for item in coverage["withUnresolvedTestIds"])
    uncovered = sum(bool(cells) for cells in verified.values())
    require(unmapped + unresolved + uncovered == 0,
            f"Native requirement coverage is incomplete: {unmapped} requirements without mappings, "
            f"{unresolved} with unresolved test identities or outcomes, and "
            f"{uncovered} with no passing test in at least one matrix cell.")


def verify_embedding_matrix(cells: list[tuple[str, str, Path]], producer: Path, source: dict) -> dict:
    path = ROOT / "tests" / "PackageSmoke" / "EmbeddingEvidence.py"
    spec = importlib.util.spec_from_file_location("_native_candidate_embedding_evidence", path)
    if spec is None or spec.loader is None:
        raise ValueError("The packaged-consumer verifier could not be loaded.")
    verifier = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(verifier)
    expected_manifest = verifier.source_manifest(ROOT)
    tracked = {entry["path"]: entry["sha256"] for entry in source["files"]}
    for entry in expected_manifest["files"]:
        require(tracked.get(entry["path"]) == entry["sha256"],
                f"Embedding input is not part of the verified checkout: {entry['path']}")
    return verifier.validate_downloaded_matrix(cells, producer, source_commit=source["commit"],
                                                tracked_source_sha256=source["sha256"],
                                                expected_source_manifest_sha256=expected_manifest["sha256"])


def verify_embedding_matrix_command(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(prog="run_native_suites.py verify-embedding-matrix",
                                     description="Verify raw packaged-consumer evidence against the exact checkout.")
    parser.add_argument("--cell", action="append", nargs=3, metavar=("FRAMEWORK", "RID", "SUMMARY"), required=True)
    parser.add_argument("--producer-run", type=Path, required=True)
    parser.add_argument("--commit", required=True, help="Expected full Git commit ID.")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args(argv)
    try:
        require(re.fullmatch(r"[a-f0-9]{40}", args.commit) is not None, "The expected source commit is invalid.")
        source = source_inventory(ROOT)
        require(source["commit"] == args.commit, "The verified checkout does not match the expected source commit.")
        report = verify_embedding_matrix(resolve_cells(args.cell), args.producer_run.resolve(), source)
        require(source_inventory(ROOT) == source, "Source inputs changed while verifying the embedding matrix.")
        write_new_matrix_report(args.output, report)
        print("Verified raw packaged consumers against the committed checkout and exact feed.")
        return 0
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"Native embedding matrix verification error: {error}", file=sys.stderr)
        return 1


def write_new_matrix_report(path: Path, report: dict) -> None:
    contents = native_receipt.encoded(report)
    require(len(contents) <= manage.MAX_JSON_BYTES, "The native matrix report exceeds its byte limit.")
    with path.open("xb") as stream:
        stream.write(contents)


def verify_candidate_command(argv: list[str]) -> int:
    from verify_native_samples import resolve_sample_cells, verify_sample_matrix

    parser = argparse.ArgumentParser(prog="run_native_suites.py verify-candidate",
                                     description="Verify native suite, packaged-consumer and sample evidence against one checkout.")
    parser.add_argument("--suite-cell", action="append", nargs=3, metavar=("FRAMEWORK", "RID", "RUN"), required=True)
    parser.add_argument("--supplemental-cell", action="append", nargs=3, metavar=("FRAMEWORK", "RID", "RUN"))
    parser.add_argument("--embedding-cell", action="append", nargs=3, metavar=("FRAMEWORK", "RID", "SUMMARY"), required=True)
    parser.add_argument("--sample-cell", action="append", nargs=3, metavar=("SAMPLE", "RID", "ARTIFACT"), required=True)
    parser.add_argument("--producer-run", type=Path, required=True)
    parser.add_argument("--require-requirement-coverage", action="store_true")
    parser.add_argument("--expected-package-version",
                        help="Require every verified producer package to have this exact release version.")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args(argv)
    try:
        sample_cells = resolve_sample_cells(args.sample_cell)
        source = source_inventory(ROOT)
        suites = verify_observed_matrix(resolve_cells(args.suite_cell), source,
                                        resolve_cells(args.supplemental_cell) if args.supplemental_cell else None)
        if args.require_requirement_coverage:
            require_matrix_requirement_coverage(suites["requirementCoverage"])
            require(args.supplemental_cell, "Strict requirement coverage needs supplemental native evidence.")
        embedding = verify_embedding_matrix(resolve_cells(args.embedding_cell), args.producer_run.resolve(), source)
        if args.expected_package_version is not None:
            packages = embedding["packages"]
            require(bool(packages) and all(package["version"] == args.expected_package_version for package in packages),
                    "The verified producer feed does not match the expected release package version.")
        samples = verify_sample_matrix(sample_cells, source)
        require(source_inventory(ROOT) == source, "Source inputs changed while verifying the native candidate.")
        report = {
            "schemaVersion": 1,
            "scope": "development-native-candidate",
            "releaseQualified": False,
            "sourceCommit": source["commit"],
            "trackedSourceSha256": source["sha256"],
            "producerSourceManifestSha256": embedding["sourceSha256"],
            "suiteMatrix": suites,
            "embeddingMatrix": embedding,
            "sampleMatrix": samples,
        }
        write_new_matrix_report(args.output, report)
        print("Verified native suites, packaged consumers and sample reports from one candidate checkout and exact feed.")
        return 0
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"Native candidate verification error: {error}", file=sys.stderr)
        return 1


def resolve_cells(cells: list[list[str]]) -> list[tuple[str, str, Path]]:
    return [(framework, rid, Path(path).resolve()) for framework, rid, path in cells]


def verify_observed_run_command(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(prog="run_native_suites.py verify-observed-run",
                                     description="Rebuild and verify retained native suite evidence without executing it.")
    parser.add_argument("--run", type=Path, required=True)
    parser.add_argument("--framework", choices=native_receipt.FRAMEWORKS, required=True)
    parser.add_argument("--rid", choices=native_receipt.RIDS, required=True)
    selection = parser.add_mutually_exclusive_group()
    selection.add_argument("--require-complete", action="store_true", help="Require the complete generic suite inventory.")
    selection.add_argument("--supplemental", action="store_true", help="Require the binding and sample inventory for this framework.")
    args = parser.parse_args(argv)
    try:
        source = source_inventory(ROOT)
        verify_observed_run(args.run.resolve(), source, args.framework, args.rid,
                            require_complete=args.require_complete or args.supplemental, supplemental=args.supplemental)
        require(source_inventory(ROOT) == source, "Source inputs changed while verifying the observed native run.")
        print(f"Verified retained development native suite evidence: {args.framework}/{args.rid}.")
        return 0
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"Native observed run verification error: {error}", file=sys.stderr)
        return 1


def verify_source_command(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(prog="run_native_suites.py verify-source",
                                     description="Check the exact committed checkout bytes without running suites.")
    parser.add_argument("--commit", required=True, help="Expected full Git commit ID.")
    parser.add_argument("--output", type=Path, help="Write the verified commit and checkout digest to a new file.")
    args = parser.parse_args(argv)
    try:
        require(re.fullmatch(r"[a-f0-9]{40}", args.commit) is not None, "The expected source commit is invalid.")
        source = source_inventory(ROOT)
        require(source["commit"] == args.commit, "The verified checkout does not match the expected source commit.")
        if args.output is not None:
            with args.output.open("xb") as stream:
                stream.write(native_receipt.encoded({"commit": source["commit"], "sha256": source["sha256"]}))
        print(source["sha256"])
        return 0
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"Native source check error: {error}", file=sys.stderr)
        return 1


def verify_fixtures_command(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(prog="run_native_suites.py verify-fixtures",
                                     description="Check native fixture settings without publishing any suites.")
    parser.add_argument("--project", choices=SUITES, action="append")
    args = parser.parse_args(argv)
    failures = 0
    for name in dict.fromkeys(args.project or SUITES):
        missing = missing_fixture_settings(name, dict(os.environ))
        if missing:
            print(f"{name} requires fixture settings: {', '.join(missing)}.", file=sys.stderr)
            failures += 1
    if not failures:
        print("Native fixture settings verified. Peer availability still requires execution.")
    return 1 if failures else 0


def main(argv: list[str] | None = None) -> int:
    argv = sys.argv[1:] if argv is None else argv
    if argv[:1] == ["verify-source"]:
        return verify_source_command(argv[1:])
    if argv[:1] == ["verify-observed-run"]:
        return verify_observed_run_command(argv[1:])
    if argv[:1] == ["verify-observed-matrix"]:
        return verify_observed_matrix_command(argv[1:])
    if argv[:1] == ["verify-candidate"]:
        return verify_candidate_command(argv[1:])
    if argv[:1] == ["verify-embedding-matrix"]:
        return verify_embedding_matrix_command(argv[1:])
    if argv[:1] == ["verify-fixtures"]:
        return verify_fixtures_command(argv[1:])
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--framework", choices=native_receipt.FRAMEWORKS, required=True)
    parser.add_argument("--rid", choices=native_receipt.RIDS, required=True)
    selection = parser.add_mutually_exclusive_group()
    selection.add_argument("--project", choices=SUITES, action="append")
    selection.add_argument("--supplemental", action="store_true",
                           help="Execute the separate OPC UA and applicable sample suites with discovery and test IDs.")
    parser.add_argument("--artifacts-root", type=Path, required=True)
    parser.add_argument("--work-root", type=Path, required=True,
                        help="Existing local filesystem directory for test TEMP/TMP/TMPDIR; NTFS/ext4 is required by storage.")
    parser.add_argument("--report-observed-test-ids", action="store_true",
                        help="Write development-only ledger-to-observed-method diagnostics.")
    parser.add_argument("--check-discovery", action="store_true",
                        help="Check listed native and managed case signatures against the executed cases.")
    args = parser.parse_args(argv)
    try:
        require(args.rid == native_host(), "Cross-compilation/emulation is not native execution evidence.")
        if args.supplemental:
            projects = list(supplemental_suites(args.framework))
            args.check_discovery = True
            args.report_observed_test_ids = True
        else:
            projects = args.project if args.project is not None else list(SUITES)
        require(len(projects) == len(set(projects)), "Each suite may be selected only once.")
        for directory in (args.artifacts_root, args.work_root):
            require(directory.is_absolute() and directory.is_dir(), "Artifact and work roots must be existing absolute directories.")
        programs = ("dotnet", "git", "python") + (("pwsh",) if args.rid.startswith("win-") else ())
        for program in programs:
            require(shutil.which(program) is not None, f"Required build/test program is missing from PATH: {program}")
        environment = dict(os.environ) | {k: str(args.work_root) for k in ("TEMP", "TMP", "TMPDIR")}
        environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US"
        environment["MSBUILDDISABLENODEREUSE"] = "1"
        if os.name == "nt":
            installer = Path(os.environ["ProgramFiles(x86)"]) / "Microsoft Visual Studio" / "Installer"
            environment["PATH"] = str(installer) + os.pathsep + environment.get("PATH", "")
        fixture_errors = [
            f"{name}: {', '.join(missing)}"
            for name in projects if (missing := missing_fixture_settings(name, environment))
        ]
        require(not fixture_errors, "Selected suites require fixture settings before publish: " + "; ".join(fixture_errors))

        before = source_inventory(ROOT)
        validate_suite_inventory(ROOT, (entry["path"] for entry in before["files"]))
        run = Path(tempfile.mkdtemp(prefix="native-suites-", dir=args.artifacts_root))
        write_json(run / "source-before.json", before)
        summary = {
            "schemaVersion": 1, "scope": "development-native-tunit-suites", "releaseQualified": False,
            "framework": args.framework, "rid": args.rid, "outcome": "running",
            "sourceCommit": before["commit"], "sourceSha256": before["sha256"],
            "selectedProjects": projects, "excludedProjects": excluded_projects(projects), "suites": [],
        }
        write_json(run / "summary.json", summary)
        for name in projects:
            print(f"Native suite {name}: {args.framework}/{args.rid}; evidence {run}", flush=True)
            try:
                result = execute_suite(name, args.framework, args.rid, run, environment,
                                       check_discovery=args.check_discovery)
            except (OSError, ValueError, subprocess.SubprocessError, native_receipt.ReceiptError) as error:
                result = {"project": name, "outcome": "failed", "error": str(error)}
                print(f"{name}: {error}", file=sys.stderr, flush=True)
            summary["suites"].append(result)
            try:
                after = source_inventory(ROOT)
                write_json(run / "source-after.json", after)
                require(after == before, "Source inputs changed during native qualification.")
            except (OSError, ValueError, subprocess.SubprocessError) as error:
                summary["sourceError"] = str(error)
                summary["outcome"] = "failed"
                write_json(run / "summary.json", summary)
                raise
            write_json(run / "summary.json", summary)
        summary["outcome"] = "passed" if all(s["outcome"] == "passed" for s in summary["suites"]) else "failed"
        if summary["outcome"] == "passed" and args.report_observed_test_ids:
            try:
                summary["observedTestIdReport"] = write_observed_test_id_report(
                    run, before, projects, summary["suites"], args.framework, args.rid
                )
                after = source_inventory(ROOT)
                write_json(run / "source-after.json", after)
                require(after == before, "Source inputs changed during observed test-ID reporting.")
            except (OSError, ValueError, subprocess.SubprocessError) as error:
                summary["outcome"] = "failed"
                summary["identityReportError"] = str(error)
                write_json(run / "summary.json", summary)
                raise
        write_json(run / "summary.json", summary)
        print(f"Native suite gate {summary['outcome']}: {run}", flush=True)
        return 0 if summary["outcome"] == "passed" else 1
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"Native suite gate error: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
