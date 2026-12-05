# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

from __future__ import annotations

import contextlib
import importlib.util
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import MagicMock, patch
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location(
    "native_receipt_tool", ROOT / "eng" / "specification" / "native_receipt.py"
)
assert SPEC is not None and SPEC.loader is not None
tool = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(tool)

NAMESPACE = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"


def trx(cases: list[tuple[str, str, str]]) -> bytes:
    """Builds a minimal, real-shaped TRX: cases is (testId, methodName, outcome)."""
    definitions = "".join(
        f'<UnitTest id="{test_id}"><TestMethod className="Fixture.{method}" name="{method}" /></UnitTest>'
        for test_id, method, _ in cases
    )
    results = "".join(
        f'<UnitTestResult testId="{test_id}" outcome="{outcome}" />'
        for test_id, _, outcome in cases
    )
    return (
        f'<?xml version="1.0" encoding="UTF-8"?>'
        f'<TestRun xmlns="{NAMESPACE}">'
        f"<TestDefinitions>{definitions}</TestDefinitions>"
        f"<Results>{results}</Results>"
        f"</TestRun>"
    ).encode("utf-8")


def proof(*, native: bool = True, jit_compiled: int = 0) -> bytes:
    return json.dumps({"nativeAot": native, "jitCompiledMethods": jit_compiled}).encode("utf-8")


class NativeReceiptTests(unittest.TestCase):
    def setUp(self) -> None:
        directory = tempfile.TemporaryDirectory(prefix="xregistry-native-receipt-test-")
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.trx_path = self.root / "results.trx"
        self.proof_path = self.root / "native-proof.json"
        self.output_path = self.root / "receipt.json"

    def test_all_passed_cases_produce_a_clean_receipt(self) -> None:
        self.trx_path.write_bytes(trx([
            ("1", "FirstRequirementTest", "Passed"),
            ("2", "SecondRequirementTest", "Passed"),
        ]))
        self.proof_path.write_bytes(proof())
        receipt = tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")
        self.assertEqual(receipt, {
            "schemaVersion": 1, "framework": "net10.0", "rid": "win-x64",
            "nativeExecutable": True,
            "passedTestIds": ["FirstRequirementTest", "SecondRequirementTest"],
            "failedTestIds": [], "skippedTestIds": [],
        })

    def test_one_failing_parameterized_execution_taints_the_whole_method(self) -> None:
        self.trx_path.write_bytes(trx([
            ("1", "ParameterizedTest", "Passed"),
            ("2", "ParameterizedTest", "Failed"),
            ("3", "ParameterizedTest", "Passed"),
        ]))
        self.proof_path.write_bytes(proof())
        receipt = tool.build_receipt(self.trx_path, self.proof_path, "net8.0", "linux-x64")
        self.assertEqual(receipt["passedTestIds"], [])
        self.assertEqual(receipt["failedTestIds"], ["ParameterizedTest"])

    def test_multiple_results_for_one_definition_keep_the_worst_outcome(self) -> None:
        root = ET.fromstring(trx([("1", "ParameterizedTest", "Passed")]))
        results = root.find(tool.element("Results"))
        assert results is not None
        ET.SubElement(results, tool.element("UnitTestResult"), testId="1", outcome="Failed")
        self.trx_path.write_bytes(ET.tostring(root, encoding="utf-8", xml_declaration=True))
        self.proof_path.write_bytes(proof())
        receipt = tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")
        self.assertEqual(receipt["passedTestIds"], [])
        self.assertEqual(receipt["failedTestIds"], ["ParameterizedTest"])

    def test_filtered_report_ignores_definitions_without_results(self) -> None:
        root = ET.fromstring(trx([
            ("1", "SelectedTest", "Passed"),
            ("2", "UnselectedTest", "Passed"),
        ]))
        results = root.find(tool.element("Results"))
        assert results is not None
        results.remove(results[1])
        summary = ET.SubElement(root, tool.element("ResultSummary"), outcome="Completed")
        ET.SubElement(summary, tool.element("Counters"), total="1", executed="1", passed="1")
        self.trx_path.write_bytes(ET.tostring(root, encoding="utf-8", xml_declaration=True))
        self.proof_path.write_bytes(proof())
        receipt = tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")
        self.assertEqual(receipt["passedTestIds"], ["SelectedTest"])
        self.assertEqual(receipt["failedTestIds"], [])
        self.assertEqual(receipt["skippedTestIds"], [])

    def test_skipped_execution_is_reported_as_skipped_not_passed(self) -> None:
        self.trx_path.write_bytes(trx([("1", "SkippedTest", "NotExecuted")]))
        self.proof_path.write_bytes(proof())
        receipt = tool.build_receipt(self.trx_path, self.proof_path, "net8.0", "win-arm64")
        self.assertEqual(receipt["passedTestIds"], [])
        self.assertEqual(receipt["failedTestIds"], [])
        self.assertEqual(receipt["skippedTestIds"], ["SkippedTest"])

    def test_unrecognized_outcome_is_conservatively_treated_as_failed(self) -> None:
        self.trx_path.write_bytes(trx([("1", "InconclusiveTest", "Inconclusive")]))
        self.proof_path.write_bytes(proof())
        receipt = tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "linux-arm64")
        self.assertEqual(receipt["passedTestIds"], [])
        self.assertEqual(receipt["failedTestIds"], ["InconclusiveTest"])

    def test_missing_empty_oversized_or_malformed_trx_is_rejected(self) -> None:
        self.proof_path.write_bytes(proof())
        with self.assertRaisesRegex(tool.ReceiptError, "missing"):
            tool.build_receipt(self.root / "absent.trx", self.proof_path, "net10.0", "win-x64")
        self.trx_path.write_bytes(b"")
        with self.assertRaisesRegex(tool.ReceiptError, "byte limit"):
            tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")
        self.trx_path.write_bytes(b"<not-xml")
        with self.assertRaisesRegex(tool.ReceiptError, "well-formed"):
            tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")
        with tempfile.TemporaryDirectory() as directory:
            oversized = Path(directory) / "oversized.trx"
            with oversized.open("wb") as stream:
                stream.seek(tool.MAX_TRX_BYTES)
                stream.write(b"0")
            with self.assertRaisesRegex(tool.ReceiptError, "byte limit"):
                tool.build_receipt(oversized, self.proof_path, "net10.0", "win-x64")

    def test_doctype_or_entity_declarations_are_rejected_before_parsing(self) -> None:
        self.proof_path.write_bytes(proof())
        for payload in (
            b'<?xml version="1.0"?><!DOCTYPE TestRun><TestRun xmlns="' + NAMESPACE.encode() + b'" />',
            b'<?xml version="1.0"?><!DOCTYPE TestRun [<!ENTITY x "y">]><TestRun xmlns="'
            + NAMESPACE.encode() + b'" />',
        ):
            with self.subTest(payload=payload):
                self.trx_path.write_bytes(payload)
                with self.assertRaisesRegex(tool.ReceiptError, "DOCTYPE or entity"):
                    tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")

    def test_utf16_doctype_and_entity_declarations_are_rejected(self) -> None:
        self.proof_path.write_bytes(proof())
        document = trx([("1", "SomeTest", "Passed")]).decode("utf-8").replace(
            'encoding="UTF-8"', 'encoding="UTF-16"'
        )
        declarations = (
            "<!DOCTYPE TestRun>",
            '<!DOCTYPE TestRun [<!ENTITY result "Passed">]>',
            '<!DOCTYPE TestRun SYSTEM "file:///missing.dtd">',
        )
        for encoding, bom in (("utf-16-le", b"\xff\xfe"), ("utf-16-be", b"\xfe\xff")):
            for declaration in declarations:
                with self.subTest(encoding=encoding, declaration=declaration):
                    source = document.replace("<TestRun", declaration + "<TestRun", 1)
                    if "<!ENTITY" in declaration:
                        source = source.replace('outcome="Passed"', 'outcome="&result;"')
                    payload = bom + source.encode(encoding)
                    self.assertNotIn(b"<!DOCTYPE", payload)
                    self.trx_path.write_bytes(payload)
                    with self.assertRaisesRegex(tool.ReceiptError, "DOCTYPE or entity"):
                        tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")

    def test_valid_utf16_trx_remains_accepted(self) -> None:
        self.proof_path.write_bytes(proof())
        document = trx([("1", "SomeTest", "Passed")]).decode("utf-8").replace(
            'encoding="UTF-8"', 'encoding="UTF-16"'
        )
        for encoding, bom in (("utf-16-le", b"\xff\xfe"), ("utf-16-be", b"\xfe\xff")):
            with self.subTest(encoding=encoding):
                self.trx_path.write_bytes(bom + document.encode(encoding))
                receipt = tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")
                self.assertEqual(receipt["passedTestIds"], ["SomeTest"])

    def test_unknown_xml_encoding_is_reported_as_invalid_trx(self) -> None:
        self.proof_path.write_bytes(proof())
        for encoding in (b"unknown-encoding", b"GB18030"):
            with self.subTest(encoding=encoding):
                self.trx_path.write_bytes(trx([("1", "SomeTest", "Passed")]).replace(
                    b'encoding="UTF-8"', b'encoding="' + encoding + b'"'
                ))
                with self.assertRaisesRegex(tool.ReceiptError, "not well-formed"):
                    tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")

    def test_report_and_proof_reads_are_bounded_before_size_validation(self) -> None:
        for path, limit_name, callback in (
            (self.trx_path, "MAX_TRX_BYTES", tool.parse_trx),
            (self.proof_path, "MAX_PROOF_BYTES", tool.verify_native_proof),
        ):
            with self.subTest(limit=limit_name):
                path.write_bytes(b"fixture")
                stream = MagicMock()
                stream.__enter__.return_value = stream
                stream.read.return_value = b"x" * 9
                with patch.object(Path, "open", return_value=stream), patch.object(tool, limit_name, 8):
                    with self.assertRaises(tool.ReceiptError):
                        callback(path)
                stream.read.assert_called_once_with(9)

    def test_report_and_proof_byte_limits_are_inclusive(self) -> None:
        report = trx([("1", "SomeTest", "Passed")])
        evidence = proof()
        self.trx_path.write_bytes(report)
        self.proof_path.write_bytes(evidence)
        for path, limit_name, data, callback in (
            (self.trx_path, "MAX_TRX_BYTES", report, tool.parse_trx),
            (self.proof_path, "MAX_PROOF_BYTES", evidence, tool.verify_native_proof),
        ):
            with self.subTest(limit=limit_name):
                with patch.object(tool, limit_name, len(data)):
                    callback(path)
                with patch.object(tool, limit_name, len(data) - 1):
                    with self.assertRaises(tool.ReceiptError):
                        callback(path)

    def test_missing_test_definitions_results_or_unmapped_result_ids_are_rejected(self) -> None:
        self.proof_path.write_bytes(proof())
        unmapped = (
            f'<TestRun xmlns="{NAMESPACE}"><TestDefinitions />'
            f'<Results><UnitTestResult testId="missing" outcome="Passed" /></Results></TestRun>'
        ).encode()
        for payload, message in (
            (f'<TestRun xmlns="{NAMESPACE}"><Results /></TestRun>'.encode(), "TestDefinitions"),
            (f'<TestRun xmlns="{NAMESPACE}"><TestDefinitions /></TestRun>'.encode(), "Results"),
            (unmapped, "Unmapped"),
        ):
            with self.subTest(message=message):
                self.trx_path.write_bytes(payload)
                with self.assertRaisesRegex(tool.ReceiptError, message):
                    tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")
        self.trx_path.write_bytes(
            f'<TestRun xmlns="{NAMESPACE}"><TestDefinitions>'
            f'<UnitTest id="1"><TestMethod className="F.A" name="A" /></UnitTest>'
            f"</TestDefinitions><Results /></TestRun>".encode()
        )
        with self.assertRaisesRegex(tool.ReceiptError, "no test results"):
            tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")

    def test_ambiguous_trx_structure_cannot_produce_a_receipt(self) -> None:
        self.proof_path.write_bytes(proof())
        messages = {
            "root": "root must be a TestRun",
            "definitions": "exactly one TestDefinitions",
            "results": "exactly one Results",
            "summaries": "at most one ResultSummary",
            "counters": "at most one Counters",
            "definition-type": "unsupported test definition type",
            "result-type": "unsupported test result type",
            "nested-result": "unsupported nested test result",
            "nested-other-result": "unsupported nested test result",
            "direct-nested-result": "unsupported nested test result",
            "multiple-methods": "exactly one TestMethod",
            "missing-method": "exactly one TestMethod",
            "blank-id": "Malformed TestDefinitions",
            "blank-class": "Malformed TestDefinitions",
            "missing-class": "Malformed TestDefinitions",
            "blank-method": "Malformed TestDefinitions",
        }
        for change, message in messages.items():
            with self.subTest(change=change):
                root = ET.fromstring(trx([("1", "SomeTest", "Passed")]))
                definitions = root.find(tool.element("TestDefinitions"))
                results = root.find(tool.element("Results"))
                assert definitions is not None and results is not None
                unit = definitions.find(tool.element("UnitTest"))
                assert unit is not None
                method = unit.find(tool.element("TestMethod"))
                assert method is not None
                if change == "root":
                    root.tag = tool.element("NotATestRun")
                elif change == "definitions":
                    root.append(ET.fromstring(ET.tostring(definitions)))
                elif change == "results":
                    hidden = ET.SubElement(root, tool.element("Results"))
                    ET.SubElement(hidden, tool.element("UnitTestResult"), testId="1", outcome="Failed")
                elif change == "summaries":
                    ET.SubElement(root, tool.element("ResultSummary"), outcome="Completed")
                    ET.SubElement(root, tool.element("ResultSummary"), outcome="Completed")
                elif change == "counters":
                    summary = ET.SubElement(root, tool.element("ResultSummary"), outcome="Completed")
                    ET.SubElement(summary, tool.element("Counters"), failed="0")
                    ET.SubElement(summary, tool.element("Counters"), failed="1")
                elif change == "definition-type":
                    ET.SubElement(definitions, tool.element("UnknownTest"), id="2")
                elif change == "result-type":
                    ET.SubElement(results, tool.element("UnknownResult"), testId="1", outcome="Failed")
                elif change == "nested-result":
                    nested = ET.SubElement(results[0], tool.element("InnerResults"))
                    ET.SubElement(nested, tool.element("UnitTestResult"), testId="1", outcome="Failed")
                elif change == "nested-other-result":
                    nested = ET.SubElement(results[0], tool.element("InnerResults"))
                    ET.SubElement(nested, tool.element("UnknownResult"), testId="1", outcome="Failed")
                elif change == "direct-nested-result":
                    ET.SubElement(results[0], tool.element("UnitTestResult"), testId="1", outcome="Failed")
                elif change == "multiple-methods":
                    unit.append(ET.fromstring(ET.tostring(method)))
                elif change == "missing-method":
                    unit.remove(method)
                elif change == "blank-id":
                    unit.set("id", " ")
                elif change == "blank-class":
                    method.set("className", " ")
                elif change == "missing-class":
                    del method.attrib["className"]
                else:
                    method.set("name", " ")
                self.trx_path.write_bytes(ET.tostring(root, encoding="utf-8", xml_declaration=True))

                with self.assertRaisesRegex(tool.ReceiptError, message):
                    tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")
                with contextlib.redirect_stderr(io.StringIO()):
                    code = tool.main([
                        "--trx", str(self.trx_path), "--native-proof", str(self.proof_path),
                        "--framework", "net10.0", "--rid", "win-x64", "--output", str(self.output_path),
                    ])
                self.assertEqual(code, 1)
                self.assertFalse(self.output_path.exists())

    def test_unsuccessful_run_summary_cannot_produce_a_passing_receipt(self) -> None:
        self.proof_path.write_bytes(proof())
        for outcome in ("Failed", "Error", "Aborted", "NotExecuted", "Unknown", None):
            with self.subTest(outcome=outcome):
                root = ET.fromstring(trx([("1", "SomeTest", "Passed")]))
                summary = ET.SubElement(root, tool.element("ResultSummary"))
                if outcome is not None:
                    summary.set("outcome", outcome)
                self.trx_path.write_bytes(ET.tostring(root, encoding="utf-8", xml_declaration=True))
                with self.assertRaisesRegex(tool.ReceiptError, "ResultSummary does not indicate a successful run"):
                    tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")
                with contextlib.redirect_stderr(io.StringIO()):
                    code = tool.main([
                        "--trx", str(self.trx_path), "--native-proof", str(self.proof_path),
                        "--framework", "net10.0", "--rid", "win-x64", "--output", str(self.output_path),
                    ])
                self.assertEqual(code, 1)
                self.assertFalse(self.output_path.exists())

    def test_run_summary_preserves_success_and_failure_reporting(self) -> None:
        self.proof_path.write_bytes(proof())
        for case_outcome, summary_outcome, expected in (
            ("Passed", "Completed", "passedTestIds"),
            ("Passed", "Passed", "passedTestIds"),
            ("Failed", "Failed", "failedTestIds"),
        ):
            with self.subTest(case_outcome=case_outcome, summary_outcome=summary_outcome):
                root = ET.fromstring(trx([("1", "SomeTest", case_outcome)]))
                ET.SubElement(root, tool.element("ResultSummary"), outcome=summary_outcome)
                self.trx_path.write_bytes(ET.tostring(root, encoding="utf-8", xml_declaration=True))
                receipt = tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")
                for key in ("passedTestIds", "failedTestIds", "skippedTestIds"):
                    self.assertEqual(receipt[key], ["SomeTest"] if key == expected else [])

    def test_summary_counters_cannot_hide_unsuccessful_or_incomplete_results(self) -> None:
        self.proof_path.write_bytes(proof())
        for key, value in (
            ("failed", "1"), ("error", "1"), ("timeout", "1"), ("aborted", "1"),
            ("inconclusive", "1"), ("passedButRunAborted", "1"), ("notRunnable", "1"),
            ("notExecuted", "1"), ("disconnected", "1"), ("inProgress", "1"), ("pending", "1"),
            ("failed", "-1"), ("failed", "NaN"), ("failed", ""), ("failed", "\u0661"),
        ):
            with self.subTest(key=key, value=value):
                root = ET.fromstring(trx([("1", "SomeTest", "Passed")]))
                summary = ET.SubElement(root, tool.element("ResultSummary"), outcome="Completed")
                ET.SubElement(summary, tool.element("Counters"), {key: value})
                self.trx_path.write_bytes(ET.tostring(root, encoding="utf-8", xml_declaration=True))
                with self.assertRaisesRegex(tool.ReceiptError, f"TRX counter {key}"):
                    tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")
                with contextlib.redirect_stderr(io.StringIO()):
                    code = tool.main([
                        "--trx", str(self.trx_path), "--native-proof", str(self.proof_path),
                        "--framework", "net10.0", "--rid", "win-x64", "--output", str(self.output_path),
                    ])
                self.assertEqual(code, 1)
                self.assertFalse(self.output_path.exists())

    def test_invalid_summary_counter_is_rejected_even_when_a_test_failed(self) -> None:
        root = ET.fromstring(trx([("1", "SomeTest", "Failed")]))
        summary = ET.SubElement(root, tool.element("ResultSummary"), outcome="Failed")
        ET.SubElement(summary, tool.element("Counters"), failed="invalid")
        self.trx_path.write_bytes(ET.tostring(root, encoding="utf-8", xml_declaration=True))
        self.proof_path.write_bytes(proof())
        with self.assertRaisesRegex(tool.ReceiptError, "TRX counter failed is invalid"):
            tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")

    def test_summary_case_counts_must_match_passing_results(self) -> None:
        self.proof_path.write_bytes(proof())
        for key in ("total", "executed", "passed"):
            for value in ("0", "2", "-1", "invalid", ""):
                with self.subTest(key=key, value=value):
                    root = ET.fromstring(trx([("1", "SomeTest", "Passed")]))
                    summary = ET.SubElement(root, tool.element("ResultSummary"), outcome="Completed")
                    ET.SubElement(summary, tool.element("Counters"), {key: value})
                    self.trx_path.write_bytes(ET.tostring(root, encoding="utf-8", xml_declaration=True))
                    with self.assertRaisesRegex(tool.ReceiptError, f"TRX counter {key}"):
                        tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")
                    with contextlib.redirect_stderr(io.StringIO()):
                        code = tool.main([
                            "--trx", str(self.trx_path), "--native-proof", str(self.proof_path),
                            "--framework", "net10.0", "--rid", "win-x64", "--output", str(self.output_path),
                        ])
                    self.assertEqual(code, 1)
                    self.assertFalse(self.output_path.exists())

    def test_zero_summary_counters_allow_passing_results(self) -> None:
        root = ET.fromstring(trx([("1", "SomeTest", "Passed")]))
        summary = ET.SubElement(root, tool.element("ResultSummary"), outcome="Completed")
        counts = {key: "0" for key in tool.UNSUCCESSFUL_COUNTERS}
        counts.update({key: "001" for key in tool.CASE_COUNT_COUNTERS})
        ET.SubElement(summary, tool.element("Counters"), counts)
        self.trx_path.write_bytes(ET.tostring(root, encoding="utf-8", xml_declaration=True))
        self.proof_path.write_bytes(proof())
        receipt = tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")
        self.assertEqual(receipt["passedTestIds"], ["SomeTest"])
        self.assertEqual(receipt["failedTestIds"], [])
        self.assertEqual(receipt["skippedTestIds"], [])

    def test_jit_or_malformed_native_proof_is_never_accepted(self) -> None:
        self.trx_path.write_bytes(trx([("1", "SomeTest", "Passed")]))
        for payload, message in (
            (proof(native=False, jit_compiled=42), "nativeAot=true"),
            (proof(native=True, jit_compiled=1), "nativeAot=true"),
            (b"{not json", "not valid JSON"),
            (b"", "empty or too large"),
        ):
            with self.subTest(payload=payload):
                self.proof_path.write_bytes(payload)
                with self.assertRaisesRegex(tool.ReceiptError, message):
                    tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")

    def test_native_proof_rejects_duplicate_keys_at_every_depth(self) -> None:
        self.trx_path.write_bytes(trx([("1", "SomeTest", "Passed")]))
        for payload in (
            b'{"nativeAot":false,"nativeAot":true,"jitCompiledMethods":0}',
            b'{"nativeAot":true,"jitCompiledMethods":1,"jitCompiledMethods":0}',
            b'{"nativeAot":true,"jitCompiledMethods":0,"extra":{"key":1,"key":2}}',
        ):
            with self.subTest(payload=payload):
                self.proof_path.write_bytes(payload)
                with self.assertRaisesRegex(tool.ReceiptError, "duplicate JSON key"):
                    tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")

    def test_native_proof_rejects_non_json_numeric_constants(self) -> None:
        self.trx_path.write_bytes(trx([("1", "SomeTest", "Passed")]))
        for constant in (b"NaN", b"Infinity", b"-Infinity"):
            with self.subTest(constant=constant):
                self.proof_path.write_bytes(
                    b'{"nativeAot":true,"jitCompiledMethods":0,"extra":' + constant + b"}"
                )
                with self.assertRaisesRegex(tool.ReceiptError, "invalid JSON constant"):
                    tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "win-x64")

    def test_native_proof_reports_json_nesting_limit(self) -> None:
        self.proof_path.write_bytes(proof())
        with patch.object(tool.json, "loads", side_effect=RecursionError("nesting limit")):
            with self.assertRaisesRegex(tool.ReceiptError, "nesting limit"):
                tool.verify_native_proof(self.proof_path)

    def test_native_proof_reports_integer_conversion_limit(self) -> None:
        self.proof_path.write_bytes(proof())
        with patch.object(tool.json, "loads", side_effect=ValueError("integer conversion limit")):
            with self.assertRaisesRegex(tool.ReceiptError, "JSON number exceeds"):
                tool.verify_native_proof(self.proof_path)

    def test_managed_proof_snapshot_reports_integer_conversion_limit(self) -> None:
        managed = proof(native=False, jit_compiled=42)
        with patch.object(tool.json, "loads", side_effect=ValueError("integer conversion limit")):
            with self.assertRaisesRegex(tool.ReceiptError, "JSON number exceeds"):
                tool.build_receipt(
                    self.trx_path, self.proof_path, "net10.0", "win-x64",
                    _managed_control_proof=managed,
                )

    def test_cli_does_not_create_receipt_when_proof_integer_conversion_fails(self) -> None:
        self.trx_path.write_bytes(trx([("1", "SomeTest", "Passed")]))
        self.proof_path.write_bytes(proof())
        stderr = io.StringIO()
        with contextlib.redirect_stderr(stderr), \
                patch.object(tool.json, "loads", side_effect=ValueError("integer conversion limit")):
            status = tool.main([
                "--trx", str(self.trx_path), "--native-proof", str(self.proof_path),
                "--framework", "net10.0", "--rid", "win-x64", "--output", str(self.output_path),
            ])
        self.assertEqual(status, 1)
        self.assertIn("Native receipt error: Native-execution proof JSON number exceeds", stderr.getvalue())
        self.assertFalse(self.output_path.exists())

    def test_unsupported_framework_or_rid_is_rejected(self) -> None:
        self.trx_path.write_bytes(trx([("1", "SomeTest", "Passed")]))
        self.proof_path.write_bytes(proof())
        with self.assertRaisesRegex(tool.ReceiptError, "Unsupported framework"):
            tool.build_receipt(self.trx_path, self.proof_path, "net9.0", "win-x64")
        with self.assertRaisesRegex(tool.ReceiptError, "Unsupported RID"):
            tool.build_receipt(self.trx_path, self.proof_path, "net10.0", "osx-arm64")

    def test_cli_writes_output_once_and_never_overwrites_an_existing_receipt(self) -> None:
        self.trx_path.write_bytes(trx([("1", "SomeTest", "Passed")]))
        self.proof_path.write_bytes(proof())
        stdout = io.StringIO()
        with contextlib.redirect_stdout(stdout):
            code = tool.main([
                "--trx", str(self.trx_path), "--native-proof", str(self.proof_path),
                "--framework", "net10.0", "--rid", "win-x64", "--output", str(self.output_path),
            ])
        self.assertEqual(code, 0)
        self.assertIn("1 passed, 0 failed, 0 skipped", stdout.getvalue())
        document = json.loads(self.output_path.read_bytes())
        self.assertEqual(document["passedTestIds"], ["SomeTest"])
        original = self.output_path.read_bytes()

        stderr = io.StringIO()
        with contextlib.redirect_stderr(stderr):
            code = tool.main([
                "--trx", str(self.trx_path), "--native-proof", str(self.proof_path),
                "--framework", "net10.0", "--rid", "win-x64", "--output", str(self.output_path),
            ])
        self.assertEqual(code, 1)
        self.assertIn("already exists", stderr.getvalue())
        self.assertEqual(self.output_path.read_bytes(), original)

    def test_cli_reports_schema_one_release_limit_for_all_outcomes(self) -> None:
        self.proof_path.write_bytes(proof())
        for outcome, field in (("Passed", "passedTestIds"),
                               ("Failed", "failedTestIds"),
                               ("NotExecuted", "skippedTestIds")):
            with self.subTest(outcome=outcome):
                self.trx_path.write_bytes(trx([("1", "SomeTest", outcome)]))
                output = self.root / f"{outcome}.json"
                stdout = io.StringIO()
                with contextlib.redirect_stdout(stdout):
                    code = tool.main([
                        "--trx", str(self.trx_path), "--native-proof", str(self.proof_path),
                        "--framework", "net10.0", "--rid", "win-x64", "--output", str(output),
                    ])
                self.assertEqual(code, 0)
                self.assertIn("Schema-1 receipts do not qualify stable releases.", stdout.getvalue())
                self.assertEqual(json.loads(output.read_bytes())[field], ["SomeTest"])

    def test_cli_does_not_overwrite_receipt_created_after_initial_check(self) -> None:
        self.trx_path.write_bytes(trx([("1", "SomeTest", "Passed")]))
        self.proof_path.write_bytes(proof())
        build_receipt = tool.build_receipt
        concurrent_contents = b"receipt from another writer"

        def create_concurrent_receipt(*args, **kwargs):
            receipt = build_receipt(*args, **kwargs)
            self.output_path.write_bytes(concurrent_contents)
            return receipt

        stderr = io.StringIO()
        with patch.object(tool, "build_receipt", side_effect=create_concurrent_receipt), \
                contextlib.redirect_stderr(stderr):
            code = tool.main([
                "--trx", str(self.trx_path), "--native-proof", str(self.proof_path),
                "--framework", "net10.0", "--rid", "win-x64", "--output", str(self.output_path),
            ])
        self.assertEqual(code, 1)
        self.assertIn("already exists", stderr.getvalue())
        self.assertEqual(self.output_path.read_bytes(), concurrent_contents)

    def test_cli_managed_snapshot_rejects_even_when_the_proof_path_is_native(self) -> None:
        self.trx_path.write_bytes(trx([("1", "SomeTest", "Passed")]))
        native = proof()
        self.proof_path.write_bytes(native)
        stderr = io.StringIO()
        with contextlib.redirect_stderr(stderr):
            code = tool.main([
                "--trx", str(self.trx_path), "--native-proof", str(self.proof_path),
                "--framework", "net10.0", "--rid", "win-x64", "--output", str(self.output_path),
            ], _managed_control_proof=proof(native=False, jit_compiled=1))
        self.assertEqual(code, 1)
        self.assertIn(tool.NATIVE_PROOF_ERROR, stderr.getvalue())
        self.assertEqual(self.proof_path.read_bytes(), native)
        self.assertFalse(self.output_path.exists())

    def test_cli_cannot_use_nonmanaged_snapshots_to_issue_a_receipt(self) -> None:
        self.trx_path.write_bytes(trx([("1", "SomeTest", "Passed")]))
        self.proof_path.write_bytes(proof())
        for payload in (
            proof(),
            proof(native=False, jit_compiled=0),
            b'{"nativeAot":false,"jitCompiledMethods":true}',
            b'{"nativeAot":false,"jitCompiledMethods":-1}',
            b"[]",
        ):
            with self.subTest(payload=payload):
                stderr = io.StringIO()
                with contextlib.redirect_stderr(stderr):
                    code = tool.main([
                        "--trx", str(self.trx_path), "--native-proof", str(self.proof_path),
                        "--framework", "net10.0", "--rid", "win-x64", "--output", str(self.output_path),
                    ], _managed_control_proof=payload)
                self.assertEqual(code, 1)
                self.assertIn("must be a managed control", stderr.getvalue())
                self.assertFalse(self.output_path.exists())

    def test_cli_warns_when_the_receipt_can_never_satisfy_a_release_row(self) -> None:
        self.trx_path.write_bytes(trx([("1", "FailingTest", "Failed")]))
        self.proof_path.write_bytes(proof())
        stdout = io.StringIO()
        with contextlib.redirect_stdout(stdout):
            code = tool.main([
                "--trx", str(self.trx_path), "--native-proof", str(self.proof_path),
                "--framework", "net10.0", "--rid", "win-x64", "--output", str(self.output_path),
            ])
        self.assertEqual(code, 0)
        self.assertIn("can never satisfy a release row", stdout.getvalue())


if __name__ == "__main__":
    unittest.main()
