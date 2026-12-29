#!/usr/bin/env python3
# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Build a schemaVersion:1 native execution receipt from a real TRX result and an
independently captured native-execution proof.

This is the first concrete building block toward the release/specification
qualification gate's native-evidence requirement (see docs/releasing.md and
docs/roadmap.md). It converts one already-executed, already-verified native
test run into the exact receipt shape `eng/specification/manage.py`'s
`release_check` validates. It does not itself qualify any package or
specification requirement, generate a native test host, decide which
requirements a test maps to, or run tests.
"""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import sys
from pathlib import Path
from typing import Any
import xml.etree.ElementTree as ET

xml_spec = importlib.util.spec_from_file_location("_native_receipt_safe_xml", Path(__file__).with_name("safe_xml.py"))
assert xml_spec is not None and xml_spec.loader is not None
safe_xml = importlib.util.module_from_spec(xml_spec)
xml_spec.loader.exec_module(safe_xml)

FRAMEWORKS = ("net8.0", "net10.0", "net11.0")
RIDS = ("win-x64", "win-arm64", "linux-x64", "linux-arm64")
MAX_TRX_BYTES = 64 * 1024 * 1024
MAX_PROOF_BYTES = 4096
TRX_NAMESPACE = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
# Outcomes not explicitly recognized as "Passed" or "NotExecuted" (skipped) are
# conservatively folded into "failed"; an unrecognized outcome is never evidence.
SKIPPED_OUTCOME = "NotExecuted"
PASSED_OUTCOME = "Passed"
UNSUCCESSFUL_COUNTERS = (
    "failed", "error", "timeout", "aborted", "inconclusive", "passedButRunAborted",
    "notRunnable", "notExecuted", "disconnected", "inProgress", "pending",
)
CASE_COUNT_COUNTERS = ("total", "executed", "passed")
NATIVE_PROOF_ERROR = (
    "Native-execution proof does not establish nativeAot=true with zero JIT-compiled "
    "methods; a JIT/managed run must never be accepted as native evidence."
)


class ReceiptError(ValueError):
    """The supplied TRX or native-execution proof does not support a receipt."""


def require(condition: bool, message: str) -> None:
    if not condition:
        raise ReceiptError(message)


def element(tag: str) -> str:
    return f"{{{TRX_NAMESPACE}}}{tag}"


def parse_trx(path: Path) -> dict[str, str]:
    """Returns {bareMethodName: worstOutcome} for every executed test method.

    A parameterized method's outcome is "Passed" only when every one of its
    executions passed; any other execution taints the whole method, matching
    the ledger's per-method `testIds` granularity.
    """
    _, outcomes, _ = parse_trx_document(path)
    return outcomes


def parse_trx_document(path: Path) -> tuple[ET.Element, dict[str, str], str]:
    require(path.is_file(), f"TRX file is missing: {path}")
    with path.open("rb") as stream:
        raw = stream.read(MAX_TRX_BYTES + 1)
    require(0 < len(raw) <= MAX_TRX_BYTES, "TRX file is empty or exceeds the byte limit.")
    require(
        b"<!DOCTYPE" not in raw and b"<!ENTITY" not in raw,
        "TRX must not declare a DOCTYPE or entity.",
    )
    try:
        root = safe_xml.parse(raw)
    except safe_xml.UnsafeXmlError as error:
        raise ReceiptError("TRX must not declare a DOCTYPE or entity.") from error
    except safe_xml.InvalidXmlError as error:
        raise ReceiptError(f"TRX is not well-formed XML: {error}") from error

    require(root.tag == element("TestRun"), "TRX root must be a TestRun.")
    definition_sections = root.findall(element("TestDefinitions"))
    require(bool(definition_sections), "TRX has no TestDefinitions section.")
    require(len(definition_sections) == 1, "TRX must contain exactly one TestDefinitions section.")
    definitions = definition_sections[0]
    require(
        all(entry.tag == element("UnitTest") for entry in definitions),
        "TRX contains an unsupported test definition type.",
    )
    method_by_id: dict[str, str] = {}
    for unit_test in definitions.findall(element("UnitTest")):
        test_id = unit_test.get("id")
        methods = unit_test.findall(element("TestMethod"))
        require(len(methods) == 1, "TRX must contain exactly one TestMethod per test definition.")
        method = methods[0]
        class_name = method.get("className")
        name = method.get("name")
        require(
            bool(test_id and test_id.strip()) and bool(class_name and class_name.strip())
            and bool(name and name.strip()),
            "Malformed TestDefinitions entry.",
        )
        require(test_id not in method_by_id, f"Duplicate TRX test definition ID: {test_id}")
        method_by_id[test_id] = name

    result_sections = root.findall(element("Results"))
    require(bool(result_sections), "TRX has no Results section.")
    require(len(result_sections) == 1, "TRX must contain exactly one Results section.")
    results = result_sections[0]
    require(
        all(entry.tag == element("UnitTestResult") for entry in results),
        "TRX contains an unsupported test result type.",
    )
    summaries = root.findall(element("ResultSummary"))
    require(len(summaries) <= 1, "TRX must contain at most one ResultSummary section.")
    counters = summaries[0].findall(element("Counters")) if summaries else []
    require(len(counters) <= 1, "TRX ResultSummary must contain at most one Counters section.")
    reported_counters: dict[str, str] = {}
    if counters:
        for key in (*UNSUCCESSFUL_COUNTERS, *CASE_COUNT_COUNTERS):
            value = counters[0].get(key)
            if value is not None:
                require(value.isascii() and value.isdecimal(), f"TRX counter {key} is invalid.")
                reported_counters[key] = value
    entries = results.findall(element("UnitTestResult"))
    require(bool(entries), "TRX contains no test results.")
    rank = {PASSED_OUTCOME: 0, SKIPPED_OUTCOME: 1}
    worst: dict[str, str] = {}
    for entry in entries:
        require(
            not any(
                child is not entry and child.tag in {element("InnerResults"), element("UnitTestResult")}
                for child in entry.iter()
            ),
            "TRX contains an unsupported nested test result.",
        )
        test_id = entry.get("testId")
        outcome = entry.get("outcome")
        require(bool(outcome) and test_id in method_by_id, "Unmapped or malformed UnitTestResult.")
        method = method_by_id[test_id]
        if method not in worst or rank.get(outcome, 2) > rank.get(worst[method], 2):
            worst[method] = outcome
    if summaries and all(outcome == PASSED_OUTCOME for outcome in worst.values()):
        require(
            summaries[0].get("outcome") in ("Completed", "Passed"),
            "TRX ResultSummary does not indicate a successful run.",
        )
        for key in UNSUCCESSFUL_COUNTERS:
            if key in reported_counters:
                require(not any(digit != "0" for digit in reported_counters[key]),
                        f"TRX counter {key} contradicts passing test results.")
        for key in CASE_COUNT_COUNTERS:
            if key in reported_counters:
                require((reported_counters[key].lstrip("0") or "0") == str(len(entries)),
                        f"TRX counter {key} contradicts passing test results.")
    return root, worst, hashlib.sha256(raw).hexdigest()


def unique_proof_object(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        require(key not in result, f"Native-execution proof has a duplicate JSON key: {key}")
        result[key] = value
    return result


def invalid_proof_constant(value: str) -> None:
    raise ReceiptError(f"Native-execution proof has an invalid JSON constant: {value}")


def parse_proof_bytes(raw: bytes) -> tuple[Any, str]:
    require(0 < len(raw) <= MAX_PROOF_BYTES, "Native-execution proof file is empty or too large.")
    try:
        document = json.loads(
            raw.decode("utf-8"),
            object_pairs_hook=unique_proof_object,
            parse_constant=invalid_proof_constant,
        )
    except (UnicodeError, json.JSONDecodeError) as error:
        raise ReceiptError(f"Native-execution proof is not valid JSON: {error}") from error
    except RecursionError as error:
        raise ReceiptError("Native-execution proof exceeds the JSON parser's nesting limit.") from error
    except ReceiptError:
        raise
    except ValueError as error:
        raise ReceiptError(f"Native-execution proof JSON number exceeds the parser limit: {error}") from error
    return document, hashlib.sha256(raw).hexdigest()


def read_proof(path: Path) -> tuple[Any, str, bytes]:
    require(path.is_file(), f"Native-execution proof file is missing: {path}")
    with path.open("rb") as stream:
        raw = stream.read(MAX_PROOF_BYTES + 1)
    document, proof_sha256 = parse_proof_bytes(raw)
    return document, proof_sha256, raw


def require_native_proof(document: Any) -> dict[str, Any]:
    if (
        not isinstance(document, dict)
        or document.get("nativeAot") is not True
        or type(document.get("jitCompiledMethods")) is not int
        or document["jitCompiledMethods"] != 0
    ):
        raise ReceiptError(NATIVE_PROOF_ERROR)
    return document


def verify_native_proof(path: Path) -> tuple[dict[str, Any], str]:
    """Requires the same nativeAot=true/jitCompiledMethods=0 evidence the sample
    executables' `runtime-info` command reports; a JIT/managed run is never accepted."""
    document, proof_sha256, _ = read_proof(path)
    return require_native_proof(document), proof_sha256


def prepare_receipt(
    trx: Path, proof: Path, framework: str, rid: str, *, _managed_control_proof: bytes | None = None,
) -> tuple[dict[str, Any], ET.Element, dict[str, Any], str, str]:
    require(framework in FRAMEWORKS, f"Unsupported framework: {framework!r}")
    require(rid in RIDS, f"Unsupported RID: {rid!r}")
    if _managed_control_proof is None:
        proof_value, proof_sha256 = verify_native_proof(proof)
    else:
        managed, proof_sha256 = parse_proof_bytes(_managed_control_proof)
        require(isinstance(managed, dict) and managed.get("nativeAot") is False
                and type(managed.get("jitCompiledMethods")) is int and managed["jitCompiledMethods"] > 0,
                "A supplied proof snapshot must be a managed control.")
        proof_value = require_native_proof(managed)
    root, outcomes, trx_sha256 = parse_trx_document(trx)
    passed = sorted(method for method, outcome in outcomes.items() if outcome == PASSED_OUTCOME)
    skipped = sorted(method for method, outcome in outcomes.items() if outcome == SKIPPED_OUTCOME)
    failed = sorted(set(outcomes) - set(passed) - set(skipped))
    receipt = {
        "schemaVersion": 1,
        "framework": framework,
        "rid": rid,
        "nativeExecutable": True,
        "passedTestIds": passed,
        "failedTestIds": failed,
        "skippedTestIds": skipped,
    }
    return receipt, root, proof_value, trx_sha256, proof_sha256


def build_receipt(
    trx: Path, proof: Path, framework: str, rid: str, *, _managed_control_proof: bytes | None = None,
) -> dict[str, Any]:
    receipt, _, _, _, _ = prepare_receipt(trx, proof, framework, rid, _managed_control_proof=_managed_control_proof)
    return receipt


def encoded(value: Any) -> bytes:
    return (json.dumps(value, ensure_ascii=True, indent=2, sort_keys=True) + "\n").encode("utf-8")


def main(argv: list[str] | None = None, *, _managed_control_proof: bytes | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--trx", type=Path, required=True, help="A real TRX file from a native test run.")
    parser.add_argument(
        "--native-proof", type=Path, required=True,
        help="A JSON file with nativeAot=true and jitCompiledMethods=0 from the same native run.",
    )
    parser.add_argument("--framework", required=True, choices=FRAMEWORKS)
    parser.add_argument("--rid", required=True, choices=RIDS)
    parser.add_argument("--output", type=Path, required=True, help="A new receipt file; never overwritten.")
    args = parser.parse_args(argv)
    try:
        require(not args.output.exists(), f"Receipt output already exists: {args.output}")
        receipt = build_receipt(
            args.trx, args.native_proof, args.framework, args.rid,
            _managed_control_proof=_managed_control_proof,
        )
        contents = encoded(receipt)
        args.output.parent.mkdir(parents=True, exist_ok=True)
        try:
            with args.output.open("xb") as stream:
                stream.write(contents)
        except FileExistsError as error:
            raise ReceiptError(f"Receipt output already exists: {args.output}") from error
    except (ReceiptError, OSError, UnicodeError) as error:
        print(f"Native receipt error: {error}", file=sys.stderr)
        return 1
    warning = (
        " This receipt has failed/skipped methods and can never satisfy a release row."
        if receipt["failedTestIds"] or receipt["skippedTestIds"] else ""
    )
    print(
        f"Wrote a schemaVersion:1 native execution receipt for {args.framework}/{args.rid}: "
        f"{len(receipt['passedTestIds'])} passed, {len(receipt['failedTestIds'])} failed, "
        f"{len(receipt['skippedTestIds'])} skipped.{warning} "
        "Schema-1 receipts do not qualify stable releases."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
