# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

from __future__ import annotations

import contextlib
import hashlib
import io
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "eng"))
import run_native_suites as tool


class NativeSuiteRunnerTests(unittest.TestCase):
    def setUp(self) -> None:
        programs = patch.object(tool.shutil, "which", return_value="fixture-program")
        programs.start()
        self.addCleanup(programs.stop)
        directory = tempfile.TemporaryDirectory(prefix="xregistry-native-suites-")
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.proof = self.root / "proof.json"
        self.native = self.root / "native.trx"
        self.managed = self.root / "managed.trx"
        self.rejected = self.root / "rejected.json"
        self.write_proof()
        self.write_trx(self.native)
        self.write_trx(self.managed, prefix="control")

    def write_proof(self, **overrides) -> None:
        value = {"nativeAot": True, "jitCompiledMethods": 0, "runtimeMajor": 10, "os": "win",
                 "processArchitecture": "x64", "osArchitecture": "x64"}
        self.proof.write_text(json.dumps(value | overrides), encoding="utf-8")

    @staticmethod
    def reject_control(_arguments, *, _managed_control_proof) -> int:
        print(f"Native receipt error: {tool.native_receipt.NATIVE_PROOF_ERROR}", file=sys.stderr)
        return 1

    def write_trx(self, path: Path, *, prefix="native", cases=None, skip_reason=None) -> None:
        if cases is None:
            cases = [(tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", "Passed"),
                     ("Fixture.Values", "Parameterized", "Parameterized(1)", "Passed"),
                     ("Fixture.Values", "Parameterized", "Parameterized(2)", "Passed")]
        root = ET.Element(tool.native_receipt.element("TestRun"))
        definitions = ET.SubElement(root, tool.native_receipt.element("TestDefinitions"))
        results = ET.SubElement(root, tool.native_receipt.element("Results"))
        for i, (class_name, method, display, outcome) in enumerate(cases):
            identifier = prefix + str(i)
            unit = ET.SubElement(definitions, tool.native_receipt.element("UnitTest"), id=identifier)
            ET.SubElement(unit, tool.native_receipt.element("TestMethod"), className=class_name, name=method)
            result = ET.SubElement(results, tool.native_receipt.element("UnitTestResult"),
                                   testId=identifier, testName=display, outcome=outcome)
            if outcome == "NotExecuted" and skip_reason is not None:
                output = ET.SubElement(result, tool.native_receipt.element("Output"))
                ET.SubElement(output, tool.native_receipt.element("DebugTrace")).text = skip_reason
        ET.ElementTree(root).write(path, encoding="utf-8", xml_declaration=True)

    @staticmethod
    def add_unreported_definition(path: Path) -> None:
        root = ET.fromstring(path.read_bytes())
        definitions = root.find(tool.native_receipt.element("TestDefinitions"))
        assert definitions is not None
        missing = ET.SubElement(definitions, tool.native_receipt.element("UnitTest"), id="missing")
        ET.SubElement(missing, tool.native_receipt.element("TestMethod"),
                      className="Fixture.Values", name="Parameterized")
        ET.ElementTree(root).write(path, encoding="utf-8", xml_declaration=True)

    def execute_fixture(self, directory: Path, *, mutate: str | None = None, cases=None,
                        name: str | None = None, check_discovery: bool = False) -> dict:
        directory.mkdir()
        name = tool.SUITES[0] if name is None else name
        suite = directory / name
        executable = suite / "native" / (name + ".exe")
        managed = suite / "build" / "bin" / name / "net10.0" / (name + ".dll")
        native_trx = suite / "results" / "native.trx"
        native_proof = suite / "proof.json"
        skip_reason = ("Skipped: Required fixture is absent." if mutate == "not-os-skip" else
                       "Skipped: Test is restricted to run on the following operating systems: `Linux`.")

        def discovery(log):
            entries = []
            keys = (tool.case_inventory(self.native) if cases is None
                    else [(class_name, method, display) for class_name, method, display, _ in cases])
            for index, (class_name, method, display) in enumerate(keys):
                namespace, _, type_name = class_name.rpartition(".")
                entries.append({"uid": str(index), "displayName": display, "type": {
                    "assemblyFullName": name, "namespace": namespace, "typeName": type_name,
                    "methodName": method, "methodArity": 0, "returnTypeFullName": "System.Void",
                    "parameterTypeFullNames": [],
                }})
            log.write_bytes(tool.native_receipt.encoded({"schemaVersion": 1, "tests": entries}))

        def fake_run(arguments, log, environment, *, timeout):
            if name == "XRegistry.Bridge.Tests" and "--report-trx" in arguments:
                self.assertEqual(environment["XREGISTRY_BRIDGE_TEST_ROOT"], str(tool.ROOT))
                self.assertEqual(environment.get("XREGISTRY_BRIDGE_REQUIRE_NATIVE"),
                                 "1" if arguments[0] == str(executable) else None)
            log.write_text("Generating native code\n" if arguments[:2] == ["dotnet", "publish"] else "")
            if arguments[:2] == ["dotnet", "publish"]:
                self.assertIn("-p:IlcTreatWarningsAsErrors=true", arguments)
                self.assertIn("-p:SuppressTrimAnalysisWarnings=false", arguments)
                executable.parent.mkdir(parents=True)
                executable.write_bytes(b"native executable")
                managed.parent.mkdir(parents=True)
                managed.write_bytes(b"managed assembly")
            elif arguments[:2] == ["dotnet", "--info"]:
                pass
            elif "--list-tests" in arguments:
                self.assertIn(arguments[:-3], ([str(executable)], ["dotnet", str(managed)]))
                self.assertEqual(arguments[-3:], ["--list-tests", "json", "--no-ansi"])
                discovery(log)
            elif arguments[0] == str(executable):
                native_trx.parent.mkdir()
                self.write_trx(native_trx, cases=cases, skip_reason=skip_reason)
                if mutate == "unreported":
                    self.add_unreported_definition(native_trx)
                native_proof.write_bytes(self.proof.read_bytes())
            elif arguments[:2] == ["dotnet", str(managed)]:
                control = suite / "control-results" / "control.trx"
                control.parent.mkdir()
                self.write_trx(control, prefix="control", cases=cases, skip_reason=skip_reason)
                if mutate == "control-mismatch":
                    self.write_trx(control, prefix="control", cases=[
                        (tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", "Passed"),
                    ])
                (suite / "managed-proof.json").write_text(json.dumps({
                    "nativeAot": False, "jitCompiledMethods": 100, "runtimeMajor": 10,
                    "os": "win", "processArchitecture": "x64", "osArchitecture": "x64",
                }), encoding="utf-8")
                if mutate == "trx":
                    self.write_trx(native_trx, cases=[
                        (tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", "Passed"),
                    ])
                elif mutate == "proof":
                    native_proof.write_bytes(b'{"nativeAot":false}')
                elif mutate == "executable":
                    executable.write_bytes(b"replacement native executable")
                elif mutate == "managed":
                    managed.write_bytes(b"replacement managed assembly")
                elif mutate == "publish-log":
                    (suite / "publish.log").write_bytes(b"Generating native code\nDifferent build\n")
                elif mutate == "discovery":
                    discovery_path = suite / "native-discovery.json"
                    discovery_path.write_bytes(discovery_path.read_bytes() + b"\n")
            else:
                raise AssertionError(f"Unexpected command: {arguments}")

        with patch.object(tool, "run_recorded", side_effect=fake_run), \
                contextlib.redirect_stderr(io.StringIO()):
            inputs = {"program": sys.executable, "directory": str(self.root), "file": str(self.proof),
                      "setting": "fixture", "port": "9000", "turn-password": "a" * 32}
            environment = {setting: inputs[kind] for setting, kind in tool.FIXTURE_INPUTS.get(name, {}).items()}
            return tool.execute_suite(name, "net10.0", "win-x64", directory, environment,
                                      check_discovery=check_discovery)

    def test_detached_bridge_runs_share_the_checkout_but_only_the_native_process_requires_aot(self) -> None:
        report = self.execute_fixture(self.root / "detached", name="XRegistry.Bridge.Tests", check_discovery=True)
        self.assertEqual(report["discovery"]["cases"], 3)

    def test_native_receipt_retains_actual_case_and_method_counts(self) -> None:
        snapshot = tool.verify_run(self.native, self.proof, "net10.0", "win-x64")
        self.assertEqual(snapshot.cases, 3)
        self.assertEqual(snapshot.receipt["passedTestIds"], [tool.PROOF_METHOD, "Parameterized"])
        self.assertEqual(snapshot.receipt["failedTestIds"], [])
        self.assertEqual(snapshot.receipt["skippedTestIds"], [])
        self.assertEqual(snapshot.trx_sha256, hashlib.sha256(self.native.read_bytes()).hexdigest())
        self.assertEqual(snapshot.proof_sha256, hashlib.sha256(self.proof.read_bytes()).hexdigest())

    def test_native_suite_rejects_failed_skipped_or_absent_proof_method(self) -> None:
        for outcome in ("Failed", "NotExecuted"):
            with self.subTest(outcome=outcome):
                self.write_trx(self.native, cases=[(tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", "Passed"),
                                                  ("Values", "Case", "case", outcome)])
                with self.assertRaisesRegex(ValueError, "failed or skipped"):
                    tool.verify_run(self.native, self.proof, "net10.0", "win-x64")
        self.write_trx(self.native, cases=[("Values", "Case", "case", "Passed")])
        with self.assertRaisesRegex(ValueError, "proof test"):
            tool.verify_run(self.native, self.proof, "net10.0", "win-x64")

    def test_native_suite_rejects_proof_method_only_in_another_class(self) -> None:
        self.write_trx(self.native, cases=[("Fixture.Impostor", tool.PROOF_METHOD, "proof", "Passed")])
        with self.assertRaisesRegex(ValueError, "proof test"):
            tool.verify_run(self.native, self.proof, "net10.0", "win-x64")

    def test_native_suite_accepts_proof_with_a_same_named_method_in_another_class(self) -> None:
        self.write_trx(self.native, cases=[(tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", "Passed"),
                                          ("Fixture.Impostor", tool.PROOF_METHOD, "other", "Passed")])
        snapshot = tool.verify_run(self.native, self.proof, "net10.0", "win-x64")
        self.assertEqual(snapshot.cases, 2)
        self.assertEqual(snapshot.receipt["passedTestIds"], [tool.PROOF_METHOD])

    def test_native_suite_rejects_nonpassing_proof_with_same_named_method_passing(self) -> None:
        for outcome in ("Failed", "NotExecuted"):
            with self.subTest(outcome=outcome):
                self.write_trx(self.native, cases=[(tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", outcome),
                                                  ("Fixture.Impostor", tool.PROOF_METHOD, "other", "Passed")])
                with self.assertRaisesRegex(ValueError, "failed or skipped"):
                    tool.verify_run(self.native, self.proof, "net10.0", "win-x64")

    def test_native_suite_rejects_managed_and_wrong_process_evidence(self) -> None:
        for overrides in ({"nativeAot": False}, {"jitCompiledMethods": 1},
                          {"os": "linux"}, {"processArchitecture": "arm64"},
                          {"osArchitecture": "arm64"}, {"osArchitecture": None}):
            with self.subTest(overrides=overrides):
                self.write_proof(**overrides)
                with self.assertRaises(ValueError):
                    tool.verify_run(self.native, self.proof, "net10.0", "win-x64")

    def test_matching_full_managed_control_is_rejected_without_receipt(self) -> None:
        self.write_proof(nativeAot=False, jitCompiledMethods=100)
        with contextlib.redirect_stderr(io.StringIO()):
            tool.verify_control(self.managed, tool.case_inventory(self.native), self.proof,
                                "net10.0", "win-x64", self.rejected)
        self.assertFalse(self.rejected.exists())

    def test_managed_control_requires_matching_host_architecture(self) -> None:
        self.write_proof(nativeAot=False, jitCompiledMethods=100, osArchitecture="arm64")
        with self.assertRaisesRegex(ValueError, "selected native OS/architecture"):
            tool.verify_control(self.managed, tool.case_inventory(self.native), self.proof,
                                "net10.0", "win-x64", self.rejected)
        self.assertFalse(self.rejected.exists())

    def test_native_and_managed_runs_require_the_selected_runtime(self) -> None:
        for value in (8, "10", 10.0, None):
            with self.subTest(runtime_major=value):
                self.write_proof(runtimeMajor=value)
                with self.assertRaisesRegex(ValueError, "selected .NET runtime"):
                    tool.verify_run(self.native, self.proof, "net10.0", "win-x64")
                self.write_proof(nativeAot=False, jitCompiledMethods=100, runtimeMajor=value)
                with self.assertRaisesRegex(ValueError, "selected .NET runtime"):
                    tool.verify_control(self.managed, tool.case_inventory(self.native), self.proof,
                                        "net10.0", "win-x64", self.rejected)
                self.assertFalse(self.rejected.exists())

    def test_managed_control_rejects_proof_method_only_in_another_class(self) -> None:
        cases = [("Fixture.Impostor", tool.PROOF_METHOD, "proof", "Passed")]
        self.write_trx(self.native, cases=cases)
        self.write_trx(self.managed, cases=cases)
        self.write_proof(nativeAot=False, jitCompiledMethods=100)
        with self.assertRaisesRegex(ValueError, "managed proof test"):
            tool.verify_control(self.managed, tool.case_inventory(self.native), self.proof,
                                "net10.0", "win-x64", self.rejected)
        self.assertFalse(self.rejected.exists())

    def test_managed_control_accepts_proof_with_same_named_method_in_another_class(self) -> None:
        cases = [(tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", "Passed"),
                 ("Fixture.Impostor", tool.PROOF_METHOD, "other", "Passed")]
        self.write_trx(self.native, cases=cases)
        self.write_trx(self.managed, cases=cases)
        self.write_proof(nativeAot=False, jitCompiledMethods=100)
        with contextlib.redirect_stderr(io.StringIO()):
            tool.verify_control(self.managed, tool.case_inventory(self.native), self.proof,
                                "net10.0", "win-x64", self.rejected)
        self.assertFalse(self.rejected.exists())

    def test_managed_control_rejects_nonpositive_noninteger_or_native_proof(self) -> None:
        for overrides in ({"nativeAot": True, "jitCompiledMethods": 0},
                          {"nativeAot": False, "jitCompiledMethods": 0},
                          {"nativeAot": False, "jitCompiledMethods": True},
                          {"nativeAot": False, "jitCompiledMethods": -1}):
            with self.subTest(overrides=overrides):
                self.write_proof(**overrides)
                with self.assertRaisesRegex(ValueError, "positive JIT"):
                    tool.verify_control(self.managed, tool.case_inventory(self.native), self.proof,
                                        "net10.0", "win-x64", self.rejected)
        self.assertFalse(self.rejected.exists())

    def test_managed_control_rejects_duplicate_proof_identity_fields(self) -> None:
        self.proof.write_bytes(
            b'{"nativeAot":false,"jitCompiledMethods":100,'
            b'"os":"linux","os":"win","processArchitecture":"x64"}'
        )
        with self.assertRaisesRegex(ValueError, "duplicate JSON key"):
            tool.verify_control(self.managed, tool.case_inventory(self.native), self.proof,
                                "net10.0", "win-x64", self.rejected)
        self.assertFalse(self.rejected.exists())

    def test_case_comparison_rejects_missing_changed_duplicate_and_cross_class_cases(self) -> None:
        self.write_proof(nativeAot=False, jitCompiledMethods=100)
        proof = (tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", "Passed")
        first = ("Fixture.Values", "Parameterized", "Parameterized(1)", "Passed")
        second = ("Fixture.Values", "Parameterized", "Parameterized(2)", "Passed")
        variants = ([proof, first], [proof, first, first], [proof, first, second, second],
                    [proof, first, ("Another.Class", *second[1:])],
                    [proof, first, (second[0], second[1], "Parameterized(3)", second[3])])
        for cases in variants:
            with self.subTest(cases=cases):
                self.write_trx(self.managed, cases=cases)
                with self.assertRaisesRegex(ValueError, "same classes"):
                    tool.verify_control(self.managed, tool.case_inventory(self.native), self.proof,
                                        "net10.0", "win-x64", self.rejected)

    def test_case_comparison_accepts_reordered_cases_and_different_trx_ids(self) -> None:
        inventory = tool.case_inventory(self.native)
        self.write_trx(self.managed, prefix="different", cases=[
            ("Fixture.Values", "Parameterized", "Parameterized(2)", "Passed"),
            ("Fixture.Values", "Parameterized", "Parameterized(1)", "Passed"),
            (tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", "Passed"),
        ])
        self.assertEqual(tool.case_inventory(self.managed), inventory)

    def test_native_suite_rejects_a_test_definition_without_a_result(self) -> None:
        self.add_unreported_definition(self.native)
        with self.assertRaisesRegex(ValueError, "definitions without results"):
            tool.verify_run(self.native, self.proof, "net10.0", "win-x64")

    def test_execute_suite_does_not_record_an_unreported_native_definition(self) -> None:
        directory = self.root / "unreported"
        with self.assertRaisesRegex(ValueError, "definitions without results"):
            self.execute_fixture(directory, mutate="unreported")
        suite = directory / tool.SUITES[0]
        self.assertFalse((suite / "receipt.json").exists())
        self.assertFalse((suite / "method-inventory.json").exists())
        self.assertFalse((suite / "control-results").exists())

    def test_managed_control_rejects_a_test_definition_without_a_result(self) -> None:
        inventory = tool.case_inventory(self.native)
        self.write_proof(nativeAot=False, jitCompiledMethods=100)
        self.add_unreported_definition(self.managed)
        with self.assertRaisesRegex(ValueError, "definitions without results"):
            tool.verify_control(self.managed, inventory, self.proof,
                                "net10.0", "win-x64", self.rejected)
        self.assertFalse(self.rejected.exists())

    def test_native_suite_accepts_multiple_results_for_one_test_definition(self) -> None:
        root = ET.fromstring(self.native.read_bytes())
        definitions = root.find(tool.native_receipt.element("TestDefinitions"))
        results = root.find(tool.native_receipt.element("Results"))
        assert definitions is not None and results is not None
        definitions.remove(definitions[2])
        shared_id = results[1].get("testId")
        assert shared_id is not None
        results[2].set("testId", shared_id)
        ET.ElementTree(root).write(self.native, encoding="utf-8", xml_declaration=True)
        snapshot = tool.verify_run(self.native, self.proof, "net10.0", "win-x64")
        self.assertEqual(snapshot.cases, 3)
        self.assertEqual(snapshot.inventory[("Fixture.Values", "Parameterized", "Parameterized(1)")], 1)
        self.assertEqual(snapshot.inventory[("Fixture.Values", "Parameterized", "Parameterized(2)")], 1)

    def test_retained_trx_execution_ids_must_be_unique_and_match_definitions(self) -> None:
        for change, diagnostic in (("matching", None), ("duplicate", "duplicate execution ID"),
                                   ("swapped", "does not match its test definition"),
                                   ("missing", "execution ID is missing")):
            with self.subTest(change=change):
                root = ET.fromstring(self.native.read_bytes())
                definitions = root.find(tool.native_receipt.element("TestDefinitions"))
                results = root.find(tool.native_receipt.element("Results"))
                assert definitions is not None and results is not None
                for index, (definition, result) in enumerate(zip(definitions, results, strict=True)):
                    execution = f"execution-{index}"
                    ET.SubElement(definition, tool.native_receipt.element("Execution"), id=execution)
                    result.set("executionId", execution)
                if change == "duplicate":
                    results[2].set("executionId", "execution-1")
                elif change == "swapped":
                    results[1].set("executionId", "execution-2")
                    results[2].set("executionId", "execution-1")
                elif change == "missing":
                    del results[2].attrib["executionId"]
                if diagnostic:
                    with self.assertRaisesRegex(ValueError, diagnostic):
                        tool.case_inventory_from_root(root)
                else:
                    self.assertEqual(sum(tool.case_inventory_from_root(root).values()), 3)

    def test_case_inventory_rejects_duplicate_sections_or_definition_ids(self) -> None:
        for change in ("definitions", "results", "id", "method"):
            with self.subTest(change=change):
                root = ET.fromstring(self.native.read_bytes())
                definitions = root.find(tool.native_receipt.element("TestDefinitions"))
                results = root.find(tool.native_receipt.element("Results"))
                assert definitions is not None and results is not None
                if change == "definitions":
                    root.append(ET.fromstring(ET.tostring(definitions)))
                elif change == "results":
                    root.append(ET.fromstring(ET.tostring(results)))
                elif change == "id":
                    definitions.append(ET.fromstring(ET.tostring(definitions[0])))
                else:
                    method = definitions[0].find(tool.native_receipt.element("TestMethod"))
                    assert method is not None
                    definitions[0].append(ET.fromstring(ET.tostring(method)))
                with self.assertRaisesRegex(ValueError, "exactly one|duplicate test definition"):
                    tool.case_inventory_from_root(root)

    def test_case_inventory_rejects_non_testrun_root_and_blank_identities(self) -> None:
        messages = {
            "root": "root must be a TestRun",
            "test_id": "definition ID is missing",
            "class": "class or method is missing",
            "method": "class or method is missing",
            "display": "display name is missing",
        }
        for change, message in messages.items():
            with self.subTest(change=change):
                root = ET.fromstring(self.native.read_bytes())
                definitions = root.find(tool.native_receipt.element("TestDefinitions"))
                results = root.find(tool.native_receipt.element("Results"))
                assert definitions is not None and results is not None
                method = definitions[0].find(tool.native_receipt.element("TestMethod"))
                assert method is not None
                if change == "root":
                    root.tag = tool.native_receipt.element("NotATestRun")
                elif change == "test_id":
                    definitions[0].set("id", " ")
                elif change == "class":
                    method.set("className", " ")
                elif change == "method":
                    method.set("name", " ")
                else:
                    results[0].set("testName", " ")
                with self.assertRaisesRegex(ValueError, message):
                    tool.case_inventory_from_root(root)

    def test_managed_comparison_uses_verified_native_inventory_after_report_replaced(self) -> None:
        snapshot = tool.verify_run(self.native, self.proof, "net10.0", "win-x64")
        self.write_trx(self.native, cases=[(tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", "Passed")])
        self.assertNotEqual(snapshot.inventory, tool.case_inventory(self.native))
        self.write_proof(nativeAot=False, jitCompiledMethods=100)
        with contextlib.redirect_stderr(io.StringIO()):
            tool.verify_control(self.managed, snapshot.inventory, self.proof,
                                "net10.0", "win-x64", self.rejected)
        self.assertFalse(self.rejected.exists())

    def test_retained_digest_rejects_same_length_changes_and_excess_bytes(self) -> None:
        snapshot = tool.verify_run(self.native, self.proof, "net10.0", "win-x64")
        for path, expected, label in (
            (self.native, snapshot.trx_sha256, "Native TRX"),
            (self.proof, snapshot.proof_sha256, "Native proof"),
        ):
            with self.subTest(label=label):
                original = path.read_bytes()
                tool.require_retained_digest(path, expected, len(original), label)
                changed = bytearray(original)
                changed[-1] ^= 1
                path.write_bytes(changed)
                with self.assertRaisesRegex(ValueError, "changed or exceeded"):
                    tool.require_retained_digest(path, expected, len(original), label)
                path.write_bytes(original + b" ")
                with self.assertRaisesRegex(ValueError, "changed or exceeded"):
                    tool.require_retained_digest(path, expected, len(original), label)
                path.write_bytes(original)

    def test_retained_digest_reads_at_most_the_limit_plus_one(self) -> None:
        sizes = []

        class RecordingStream(io.BytesIO):
            def read(self, size=-1):
                sizes.append(size)
                return super().read(size)

        with patch.object(Path, "open", return_value=RecordingStream(b"x" * 100)):
            with self.assertRaisesRegex(ValueError, "changed or exceeded"):
                tool.require_retained_digest(self.native, "0" * 64, 8, "Native TRX")
        self.assertEqual(sizes, [9])

    def test_execute_suite_retains_the_verified_native_hashes(self) -> None:
        directory = self.root / "unchanged"
        result = self.execute_fixture(directory)
        suite = directory / tool.SUITES[0]
        self.assertEqual(result["outcome"], "passed")
        self.assertEqual(result["cases"], 3)
        self.assertEqual(result["trxSha256"], hashlib.sha256(
            (suite / "results" / "native.trx").read_bytes()
        ).hexdigest())
        self.assertEqual(result["proofSha256"], hashlib.sha256((suite / "proof.json").read_bytes()).hexdigest())
        self.assertEqual(result["receiptSha256"], hashlib.sha256((suite / "receipt.json").read_bytes()).hexdigest())
        self.assertEqual(result["managedTrxSha256"], hashlib.sha256(
            (suite / "control-results" / "control.trx").read_bytes()
        ).hexdigest())
        self.assertEqual(result["managedProofSha256"], hashlib.sha256(
            (suite / "managed-proof.json").read_bytes()
        ).hexdigest())
        self.assertEqual(result["methodInventorySha256"], hashlib.sha256(
            (suite / "method-inventory.json").read_bytes()
        ).hexdigest())

    def test_execute_suite_preserves_project_class_method_and_case_counts(self) -> None:
        cases = [
            (tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", "Passed"),
            ("Fixture.First", "SameName", "SameName(1)", "Passed"),
            ("Fixture.First", "SameName", "SameName(1)", "Passed"),
            ("Fixture.Second", "SameName", "SameName(2)", "Passed"),
        ]
        inventories = []
        for index, name in enumerate(tool.SUITES[:2]):
            directory = self.root / f"qualified-{index}"
            result = self.execute_fixture(directory, cases=cases, name=name)
            suite = directory / name
            inventory_path = suite / "method-inventory.json"
            inventory = json.loads(inventory_path.read_bytes())
            self.assertEqual(set(inventory), {
                "schemaVersion", "kind", "releaseQualified", "project", "framework", "rid",
                "trxSha256", "proofSha256", "managedTrxSha256", "managedProofSha256", "methodGroups",
            })
            self.assertEqual(inventory["schemaVersion"], 1)
            self.assertEqual(inventory["kind"], "development-native-tunit-method-inventory")
            self.assertIs(inventory["releaseQualified"], False)
            self.assertEqual((inventory["project"], inventory["framework"], inventory["rid"]),
                             (name, "net10.0", "win-x64"))
            self.assertEqual(inventory["methodGroups"], [
                {"className": "Fixture.First", "methodName": "SameName", "passedCases": 2},
                {"className": "Fixture.Second", "methodName": "SameName", "passedCases": 1},
                {"className": tool.PROOF_CLASS, "methodName": tool.PROOF_METHOD, "passedCases": 1},
            ])
            self.assertTrue(all(type(group["passedCases"]) is int for group in inventory["methodGroups"]))
            self.assertEqual((result["cases"], result["observedMethodGroups"]), (4, 3))
            for key in ("trxSha256", "proofSha256", "managedTrxSha256", "managedProofSha256"):
                self.assertEqual(inventory[key], result[key])
            self.assertEqual(result["methodInventorySha256"],
                             hashlib.sha256(inventory_path.read_bytes()).hexdigest())
            receipt = json.loads((suite / "receipt.json").read_bytes())
            self.assertEqual(receipt["passedTestIds"], [tool.PROOF_METHOD, "SameName"])
            inventories.append(inventory)
        self.assertNotEqual(inventories[0]["project"], inventories[1]["project"])
        self.assertEqual(inventories[0]["methodGroups"], inventories[1]["methodGroups"])

    def test_execute_suite_does_not_record_inventory_after_control_mismatch(self) -> None:
        directory = self.root / "control-mismatch"
        with self.assertRaisesRegex(ValueError, "same classes"):
            self.execute_fixture(directory, mutate="control-mismatch")
        suite = directory / tool.SUITES[0]
        self.assertFalse((suite / "method-inventory.json").exists())
        self.assertFalse((suite / "receipt.json").exists())

    def test_execute_suite_rejects_replaced_method_inventory_before_receipt(self) -> None:
        verify = tool.require_retained_digest

        def check(path, expected, limit, label):
            if label == "Native method inventory":
                path.write_bytes(b"replaced")
            return verify(path, expected, limit, label)

        directory = self.root / "inventory-replaced"
        with patch.object(tool, "require_retained_digest", side_effect=check):
            with self.assertRaisesRegex(ValueError, "Native method inventory changed"):
                self.execute_fixture(directory)
        self.assertFalse((directory / tool.SUITES[0] / "receipt.json").exists())

    def test_execute_suite_rejects_unclassified_project_before_running(self) -> None:
        with patch.object(tool, "run_recorded") as run:
            with self.assertRaisesRegex(ValueError, "not in the classified inventory"):
                tool.execute_suite("Unknown.Tests", "net10.0", "win-x64", self.root, {})
        run.assert_not_called()
        self.assertFalse((self.root / "Unknown.Tests").exists())

    def test_execute_suite_rejects_native_artifacts_replaced_after_verification(self) -> None:
        for changed, message in (("trx", "Native TRX changed"), ("proof", "Native proof changed"),
                                 ("publish-log", "Native publish log changed")):
            with self.subTest(changed=changed):
                directory = self.root / changed
                with self.assertRaisesRegex(ValueError, message):
                    self.execute_fixture(directory, mutate=changed)
                suite = directory / tool.SUITES[0]
                self.assertFalse((suite / "receipt.json").exists())
                self.assertFalse((suite / "method-inventory.json").exists())

    def test_execute_suite_rejects_receipt_replaced_after_it_is_written(self) -> None:
        verify = tool.require_retained_digest

        def check(path, expected, limit, label):
            if label == "Native receipt":
                path.write_bytes(b"replaced")
            return verify(path, expected, limit, label)

        with patch.object(tool, "require_retained_digest", side_effect=check):
            with self.assertRaisesRegex(ValueError, "Native receipt changed"):
                self.execute_fixture(self.root / "receipt")

    def test_execute_suite_binds_discovery_to_the_pre_execution_lists(self) -> None:
        directory = self.root / "unchanged-discovery"
        result = self.execute_fixture(directory, check_discovery=True)
        suite = directory / tool.SUITES[0]
        self.assertEqual(result["discovery"], {
                "cases": 3,
                "nativeSha256": tool.digest(suite / "native-discovery.json"),
                "managedSha256": tool.digest(suite / "managed-discovery.json"),
                "identitySha256": tool.discovery_identity_digest(
                    tool.read_discovery(suite / "native-discovery.json", tool.SUITES[0])[0]),
        })
        directory = self.root / "changed-discovery"
        with self.assertRaisesRegex(ValueError, "discovery files changed"):
                self.execute_fixture(directory, check_discovery=True, mutate="discovery")
        self.assertFalse((directory / tool.SUITES[0] / "receipt.json").exists())

    def test_execute_suite_rejects_a_binary_replaced_after_execution(self) -> None:
        for changed, message in (("executable", "Native executable changed"),
                                 ("managed", "Managed control assembly changed")):
            with self.subTest(changed=changed):
                directory = self.root / changed
                with self.assertRaisesRegex(ValueError, message):
                    self.execute_fixture(directory, mutate=changed)
                suite = directory / tool.SUITES[0]
                self.assertFalse((suite / "receipt.json").exists())
                self.assertFalse((suite / "method-inventory.json").exists())

    def test_missing_peer_prerequisites_stop_only_the_affected_suite_before_publish(self) -> None:
        name = "XRegistry.Federation.Tests"
        environment = {"XREGISTRY_TEST_MQTT_CA": str(self.root),
                       "XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD": "test-secret"}
        with patch.object(tool, "run_recorded") as run:
            with self.assertRaisesRegex(ValueError, "requires fixture settings before publish") as raised:
                tool.execute_suite(name, "net10.0", "win-x64", self.root, environment)
            self.assertIn("XREGISTRY_TEST_MQTT_CA", str(raised.exception))
            self.assertIn("XREGISTRY_TEST_OPENUSD_PYTHON", str(raised.exception))
            self.assertNotIn("test-secret", str(raised.exception))
            run.assert_not_called()
        self.assertFalse((self.root / name).exists())
        self.assertEqual(self.execute_fixture(self.root / "core")["outcome"], "passed")

    def test_native_suite_accounts_for_only_the_exact_cases_excluded_on_its_platform(self) -> None:
        project = "XRegistry.Storage.File.Tests"
        excluded = tool.os_exclusions(project, "win-x64")
        proof = (tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", "Passed")
        required = [(*case, "Passed") for case in tool.os_cases(project, "win")]
        cases = [proof, *required, *((*case, "NotExecuted") for case in excluded)]
        result = self.execute_fixture(self.root / "classified", name=project, cases=cases, check_discovery=True)
        self.assertEqual(result["cases"], 11)
        self.assertEqual(result["discovery"]["cases"], 14)
        self.assertEqual(result["platformExcludedCases"], tool.describe_exclusions(excluded))
        with self.assertRaisesRegex(ValueError, "skip reason does not establish a platform restriction"):
            self.execute_fixture(self.root / "wrong-skip-reason", name=project, cases=cases, mutate="not-os-skip")
        for index, wrong in enumerate((cases[:-1],
                                       [*cases, ("Fixture.Other", "Run", "Run", "NotExecuted")],
                                       [*cases[:-1], (*cases[-1][:3], "Passed")])):
            with self.subTest(wrong=wrong), self.assertRaisesRegex(ValueError, "exact platform exclusions"):
                self.execute_fixture(self.root / f"classified-invalid-{index}", name=project, cases=wrong)
        for index, wrong in enumerate((cases[:1] + cases[2:], [*cases, required[0]])):
            with self.subTest(wrong=wrong), self.assertRaisesRegex(ValueError, "platform-only cases must each pass exactly once"):
                self.execute_fixture(self.root / f"required-invalid-{index}", name=project, cases=wrong)

    def test_complete_run_requires_execution_ids_summary_and_exactly_one_proof(self) -> None:
        root = ET.fromstring(self.native.read_bytes())
        element = tool.native_receipt.element
        definitions = root.find(element("TestDefinitions"))
        results = root.find(element("Results"))
        assert definitions is not None and results is not None
        with self.assertRaisesRegex(ValueError, "test definition has an invalid execution ID"):
            tool.applicable_cases(root, None, "win-x64", require_complete_trx=True)
        for index, (definition, result) in enumerate(zip(definitions, results, strict=True)):
            execution = f"execution-{index}"
            ET.SubElement(definition, element("Execution"), id=execution)
            result.set("executionId", execution)
        with self.assertRaisesRegex(ValueError, "exactly one ResultSummary"):
            tool.applicable_cases(root, None, "win-x64", require_complete_trx=True)

        summary = ET.SubElement(root, element("ResultSummary"), outcome="Completed")
        with self.assertRaisesRegex(ValueError, "exactly one Counters"):
            tool.applicable_cases(root, None, "win-x64", require_complete_trx=True)
        counters = ET.SubElement(summary, element("Counters"),
                                 {name: "0" for name in tool.native_receipt.UNSUCCESSFUL_COUNTERS})
        counters.attrib.update(total="3", executed="3", passed="3")
        self.assertEqual(sum(tool.applicable_cases(root, None, "win-x64", require_complete_trx=True).values()), 3)
        del counters.attrib["failed"]
        with self.assertRaisesRegex(ValueError, "missing counter failed"):
            tool.applicable_cases(root, None, "win-x64", require_complete_trx=True)
        counters.set("failed", "0")
        proof = definitions[1].find(element("TestMethod"))
        assert proof is not None
        proof.set("className", tool.PROOF_CLASS)
        proof.set("name", tool.PROOF_METHOD)
        with self.assertRaisesRegex(ValueError, "exactly one passing same-process proof"):
            tool.applicable_cases(root, None, "win-x64", require_complete_trx=True)

    def test_platform_exclusions_do_not_mask_contradictory_trx_summary(self) -> None:
        project = "XRegistry.Storage.File.Tests"
        required = tool.os_cases(project, "win")
        excluded = tool.os_exclusions(project, "win-x64")
        cases = [(tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", "Passed"),
                 *((*case, "Passed") for case in required), *((*case, "NotExecuted") for case in excluded)]
        self.write_trx(self.native, cases=cases,
                       skip_reason="Skipped: Test is restricted to run on the following operating systems: `Linux`.")
        root = ET.fromstring(self.native.read_bytes())
        summary = ET.SubElement(root, tool.native_receipt.element("ResultSummary"), outcome="Completed")
        counters = ET.SubElement(summary, tool.native_receipt.element("Counters"), total="14",
                                 executed="11", passed="11", notExecuted="3", failed="0")
        self.assertEqual(sum(tool.applicable_cases(root, project, "win-x64").values()), 11)
        for key, value in (("executed", "14"), ("passed", "14"), ("notExecuted", "0"), ("failed", "1")):
            with self.subTest(key=key):
                original = counters.get(key)
                counters.set(key, value)
                with self.assertRaisesRegex(ValueError, f"TRX counter {key} contradicts"):
                    tool.applicable_cases(root, project, "win-x64")
                counters.set(key, original)
        summary.set("outcome", "Failed")
        with self.assertRaisesRegex(ValueError, "does not indicate a successful run"):
            tool.applicable_cases(root, project, "win-x64")

    def test_verify_fixtures_checks_turn_settings_without_printing_values(self) -> None:
        project = "XRegistry.AspNetCore.Tests"
        for module in ("aiortc", "aiohttp"):
            package = self.root / module
            package.mkdir()
            (package / "__init__.py").touch()
        environment = {"XREGISTRY_TEST_AIORTC": str(self.root), "XREGISTRY_TEST_TURN_PORT": "65536",
                       "XREGISTRY_TEST_TURN_PASSWORD": "private-invalid-value"}
        with patch.dict(os.environ, environment, clear=True), contextlib.redirect_stderr(io.StringIO()) as errors:
            self.assertEqual(tool.main(["verify-fixtures", "--project", project]), 1)
            self.assertIn("XREGISTRY_TEST_TURN_PORT, XREGISTRY_TEST_TURN_PASSWORD", errors.getvalue())
            self.assertNotIn("private-invalid-value", errors.getvalue())
        environment.update(XREGISTRY_TEST_TURN_PORT="65535", XREGISTRY_TEST_TURN_PASSWORD="a" * 32)
        with patch.dict(os.environ, environment, clear=True), contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(tool.main(["verify-fixtures", "--project", project]), 0)

    def test_missing_peer_in_a_later_suite_prevents_any_publication(self) -> None:
        models = "XRegistry.Models.Tests"
        arguments = [
            "--framework", "net10.0", "--rid", "linux-x64",
            "--artifacts-root", str(self.root), "--work-root", str(self.root),
            "--project", "XRegistry.Core.Tests", "--project", models,
        ]
        with patch.dict(os.environ, {"ProgramFiles(x86)": str(self.root)}, clear=True), \
                patch.object(tool, "native_host", return_value="linux-x64"), \
                patch.object(tool.shutil, "which", return_value="program"), \
                patch.object(tool, "source_inventory") as inventory, \
                patch.object(tool, "execute_suite") as execute, \
                contextlib.redirect_stderr(io.StringIO()) as errors:
            self.assertEqual(tool.main(arguments), 1)
            self.assertIn(f"{models}: XREGISTRY_TEST_FFMPEG, XREGISTRY_TEST_MEDIAMTX, XREGISTRY_TEST_GSTREAMER_PYTHON",
                          errors.getvalue())
            inventory.assert_not_called()
            execute.assert_not_called()
        self.assertEqual(list(self.root.glob("native-suites-*")), [])

    def test_linux_storage_suite_rejects_overlay_scratch_before_compilation(self) -> None:
        project = "XRegistry.Storage.File.Tests"
        environment = dict(os.environ, TMPDIR=str(self.root))
        with patch.object(tool.subprocess, "check_output", return_value=b"794c7630\n"), \
                patch.object(tool, "run_recorded") as publish:
            with self.assertRaisesRegex(ValueError, "ext4.*scratch"):
                tool.execute_suite(project, "net10.0", "linux-x64", self.root, environment)
            publish.assert_not_called()
        self.assertFalse((self.root / project).exists())
        with patch.object(tool.subprocess, "check_output", return_value=b"ef53\n"), \
                patch.object(tool, "run_recorded", side_effect=ValueError("Reached publish.")):
            with self.assertRaisesRegex(ValueError, "Reached publish"):
                tool.execute_suite(project, "net10.0", "linux-x64", self.root, environment)

    def test_fixture_python_package_roots_must_contain_the_expected_modules(self) -> None:
        for project, setting, modules in (
            ("XRegistry.AspNetCore.Tests", "XREGISTRY_TEST_AIORTC", ("aiortc", "aiohttp")),
            ("XRegistry.Federation.Tests", "XREGISTRY_TEST_MQTT_PAHO", ("paho/mqtt",)),
        ):
            with self.subTest(setting=setting):
                environment = {setting: str(self.root)}
                self.assertIn(setting, tool.missing_fixture_settings(project, environment))
                for module in modules:
                    package = self.root / module
                    package.mkdir(parents=True)
                    (package / "__init__.py").touch()
                self.assertNotIn(setting, tool.missing_fixture_settings(project, environment))

    def test_fixture_programs_can_be_selected_by_name_on_the_supplied_path(self) -> None:
        executable = Path(sys.executable)
        project = "XRegistry.Models.Tests"
        environment = dict.fromkeys(tool.FIXTURE_INPUTS[project], executable.name)
        environment["PATH"] = str(executable.parent)
        self.assertEqual(tool.missing_fixture_settings(project, environment), [])

    def test_native_results_never_reopen_trx_with_an_unchecked_xml_parser(self) -> None:
        with patch.object(tool.ET, "parse", side_effect=AssertionError("unchecked XML parser")):
            inventory = tool.case_inventory(self.native)
            snapshot = tool.verify_run(self.native, self.proof, "net10.0", "win-x64")
        self.assertIn((tool.PROOF_CLASS, tool.PROOF_METHOD, "proof"), inventory)
        self.assertIn(tool.PROOF_METHOD, snapshot.receipt["passedTestIds"])
        self.assertEqual(snapshot.cases, 3)

    def test_discovery_reconciles_signatures_and_control_characters_with_trx(self) -> None:
        native, managed = self.root / "native.json", self.root / "managed.json"
        def case(uid, display, parameter):
            return {"uid": uid, "displayName": display, "type": {
                "assemblyFullName": "Fixture, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
                "namespace": "Fixture", "typeName": "Values",
                "methodName": "Run", "methodArity": 0, "returnTypeFullName": "System.Void",
                "parameterTypeFullNames": [parameter],
            }}

        one = case("one", "Run(a\x01)", "System.String")
        two = case("two", "Run(\uffff)", "System.Int32")
        def write(path, *cases):
            path.write_bytes(tool.native_receipt.encoded({"schemaVersion": 1, "tests": cases}))

        write(native, one, two)
        write(managed, two, one)
        executed = tool.Counter({("Fixture.Values", "Run", "Run(a\\u0001)"): 1,
                                 ("Fixture.Values", "Run", "Run(\\uffff)"): 1})
        first = tool.verify_discovery(native, managed, executed, "Fixture")
        self.assertEqual(first["cases"], 2)
        self.assertNotEqual(first["nativeSha256"], first["managedSha256"])
        self.assertEqual(tool.verify_discovery(managed, native, executed, "Fixture")["identitySha256"], first["identitySha256"])
        with self.assertRaisesRegex(ValueError, "outside the selected test assembly"):
            tool.verify_discovery(native, managed, executed, "DifferentFixture")
        with self.assertRaisesRegex(ValueError, "Discovered and executed"):
            tool.verify_discovery(native, managed, tool.Counter(), "Fixture")
        write(managed, one, case("two", "Run(\uffff)", "System.Int64"))
        with self.assertRaisesRegex(ValueError, "identities or signatures differ"):
            tool.verify_discovery(native, managed, executed, "Fixture")
        write(managed, one, one)
        with self.assertRaisesRegex(ValueError, "Duplicate.*UID"):
            tool.verify_discovery(native, managed, executed, "Fixture")
        write(native, one, case("literal", "Run(a\\u0001)", "System.Int32"))
        with self.assertRaisesRegex(ValueError, "ambiguous in TRX"):
            tool.verify_discovery(native, managed, executed, "Fixture")

    def test_native_verification_uses_one_report_and_proof_snapshot(self) -> None:
        with patch.object(tool.native_receipt, "parse_trx_document",
                          wraps=tool.native_receipt.parse_trx_document) as report, \
                patch.object(tool.native_receipt, "read_proof",
                             wraps=tool.native_receipt.read_proof) as proof_reader:
            snapshot = tool.verify_run(self.native, self.proof, "net10.0", "win-x64")
        report.assert_called_once_with(self.native)
        proof_reader.assert_called_once_with(self.proof)
        self.assertIn(tool.PROOF_METHOD, snapshot.receipt["passedTestIds"])
        self.assertEqual(snapshot.cases, 3)

    def test_managed_verification_uses_one_proof_snapshot_before_converter_control(self) -> None:
        self.write_proof(nativeAot=False, jitCompiledMethods=100)
        with patch.object(tool.native_receipt, "read_proof",
                          wraps=tool.native_receipt.read_proof) as proof_reader:
            tool.verify_control(self.managed, tool.case_inventory(self.native), self.proof,
                                "net10.0", "win-x64", self.rejected)
        proof_reader.assert_called_once_with(self.proof)
        self.assertFalse(self.rejected.exists())

    def test_managed_converter_uses_captured_proof_when_file_is_temporarily_replaced(self) -> None:
        self.write_proof(nativeAot=False, jitCompiledMethods=100)
        captured = self.proof.read_bytes()
        original_main = tool.native_receipt.main
        native = json.dumps({
            "nativeAot": True, "jitCompiledMethods": 0, "runtimeMajor": 10,
            "os": "win", "processArchitecture": "x64", "osArchitecture": "x64",
        }).encode("utf-8")

        def converter(arguments, *, _managed_control_proof):
            self.proof.write_bytes(native)
            try:
                return original_main(arguments, _managed_control_proof=_managed_control_proof)
            finally:
                self.proof.write_bytes(captured)

        with patch.object(tool.native_receipt, "main", side_effect=converter) as converter_call:
            tool.verify_control(self.managed, tool.case_inventory(self.native), self.proof,
                                "net10.0", "win-x64", self.rejected)
        self.assertEqual(converter_call.call_args.kwargs["_managed_control_proof"], captured)
        self.assertEqual(self.proof.read_bytes(), captured)
        self.assertFalse(self.rejected.exists())

    def test_managed_control_rejects_artifacts_changed_during_converter_control(self) -> None:
        self.write_proof(nativeAot=False, jitCompiledMethods=100)
        inventory = tool.case_inventory(self.native)
        for path, label in ((self.managed, "Managed TRX"), (self.proof, "Managed proof")):
            with self.subTest(label=label):
                original = path.read_bytes()

                def converter(_arguments, *, _managed_control_proof):
                    changed = bytearray(original)
                    changed[-1] ^= 1
                    path.write_bytes(changed)
                    return self.reject_control(_arguments, _managed_control_proof=_managed_control_proof)

                with patch.object(tool.native_receipt, "main", side_effect=converter):
                    with self.assertRaisesRegex(ValueError, label + " changed"):
                        tool.verify_control(self.managed, inventory, self.proof,
                                            "net10.0", "win-x64", self.rejected)
                self.assertFalse(self.rejected.exists())
                path.write_bytes(original)

    def test_managed_control_does_not_accept_unrelated_converter_failures(self) -> None:
        self.write_proof(nativeAot=False, jitCompiledMethods=100)

        def converter(_arguments, *, _managed_control_proof):
            print("Native receipt error: unrelated failure", file=sys.stderr)
            return 1

        with patch.object(tool.native_receipt, "main", side_effect=converter):
            with self.assertRaisesRegex(ValueError, "did not reject the managed control as non-native"):
                tool.verify_control(self.managed, tool.case_inventory(self.native), self.proof,
                                    "net10.0", "win-x64", self.rejected)
        self.assertFalse(self.rejected.exists())

    def test_failed_managed_baseline_and_existing_receipt_are_rejected(self) -> None:
        self.write_proof(nativeAot=False, jitCompiledMethods=100)
        self.write_trx(self.managed, cases=[(tool.PROOF_CLASS, tool.PROOF_METHOD, "proof", "Failed")])
        with self.assertRaisesRegex(ValueError, "baseline method"):
            tool.verify_control(self.managed, tool.case_inventory(self.native), self.proof,
                                "net10.0", "win-x64", self.rejected)
        self.write_trx(self.managed)
        self.rejected.write_text("existing", encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "fresh"):
            tool.verify_control(self.managed, tool.case_inventory(self.native), self.proof,
                                "net10.0", "win-x64", self.rejected)
        self.assertEqual(self.rejected.read_text(), "existing")

    def test_publication_requires_ilc_binary_and_zero_il_diagnostics(self) -> None:
        log, executable = self.root / "publish.log", self.root / "native.exe"
        log.write_text("Generating native code\n", encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "executable is missing"):
            tool.verify_publish(log, executable)
        executable.write_bytes(b"fixture")
        for text, error in (("Build succeeded", "ILC execution"),
                            ("Skipping Generating native code because the output is up to date", "ILC execution"),
                            ("error IL2026: compilation stopped before running ILC", "IL diagnostics"),
                            ("Generating native code\nwarning IL2026: fixture", "IL diagnostics"),
                            ("Generating native code\nerror IL3050: fixture", "IL diagnostics"),
                            ("Generating native code\nLINK : warning LNK4099: fixture", "linker diagnostics"),
                            ("Generating native code\n/usr/bin/ld: warning: fixture", "linker diagnostics"),
                            ("Generating native code\nld.lld: error: fixture", "linker diagnostics")):
            with self.subTest(text=text):
                log.write_text(text, encoding="utf-8")
                with self.assertRaisesRegex(ValueError, error):
                    tool.verify_publish(log, executable)
        log.write_bytes(b"  Generating native code\r\nBuild succeeded\r\n")
        tool.verify_publish(log, executable)

    def test_inventory_classifies_every_repository_test_project_and_rejects_new_ones(self) -> None:
        paths = []
        for name in (*tool.SUITES, *tool.EXCLUDED):
            project = self.root / "tests" / name / (name + ".csproj")
            project.parent.mkdir(parents=True)
            project.write_text("<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>")
            paths.append(project.relative_to(self.root).as_posix())
        duplicate = self.root / "tests" / "Other" / "Nested" / f"{tool.SUITES[0]}.csproj"
        duplicate.parent.mkdir(parents=True)
        duplicate.write_text("<Project><PropertyGroup><IsTestProject> True </IsTestProject></PropertyGroup></Project>")
        tool.validate_suite_inventory(self.root, paths)
        nested_path = duplicate.relative_to(self.root).as_posix()
        with self.assertRaisesRegex(ValueError, r"Unclassified: tests/Other/Nested/XRegistry\.Core\.Tests\.csproj"):
            tool.validate_suite_inventory(self.root, [*paths, nested_path])
        duplicate.write_text("<Project><PropertyGroup>")
        with self.assertRaisesRegex(ValueError, "malformed test project XML: tests/Other/Nested/"):
            tool.validate_suite_inventory(self.root, [*paths, nested_path])

    def test_dirty_source_is_rejected_before_hashing(self) -> None:
        (self.root / "tracked.cs").write_bytes(b"tracked")
        initial = self.source_git_output(self.source_index_entry("tracked.cs"))

        def check_output(arguments, *, timeout, env, input=None):
            result = initial(arguments, timeout=timeout, env=env, input=input)
            if tuple(arguments[7:]) == ("status", "--porcelain", "--untracked-files=normal"):
                return b" M src/example.cs"
            return result

        with patch.object(tool.subprocess, "check_output", side_effect=check_output), \
                patch.object(tool, "source_file_digest") as digest:
            with self.assertRaisesRegex(ValueError, "Commit source changes"):
                tool.source_inventory(self.root)
        digest.assert_not_called()

    @staticmethod
    def source_index_entry(name: str, *, flag: bytes = b"H", mode: bytes = b"100644",
                           object_id: bytes = b"a" * 40, stage: bytes = b"0") -> bytes:
        return b" ".join((flag, mode, object_id, stage)) + b"\t" + name.encode("utf-8") + b"\0"

    @staticmethod
    def blob_id(contents: bytes) -> bytes:
        return hashlib.sha1(f"blob {len(contents)}\0".encode("ascii") + contents,
                            usedforsecurity=False).hexdigest().encode("ascii")

    def source_git_output(self, index: bytes):
        outputs = {
            ("status", "--porcelain", "--untracked-files=normal"): b"",
            ("ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z"): b"",
            ("rev-parse", "--show-toplevel"): str(self.root).encode("utf-8") + b"\n",
            ("rev-parse", "HEAD"): b"b" * 40 + b"\n",
            ("ls-files", "-v", "--stage", "-z"): index,
        }
        entries = {}
        for entry in index.split(b"\0"):
            header, separator, name = entry.partition(b"\t")
            fields = header.split(b" ")
            if separator and len(fields) == 4:
                entries[name] = (fields[1], fields[2])
        names = sorted(entries)

        def check_output(arguments, *, timeout, env, input=None):
            self.assertEqual(arguments[:7], [
                "git", "-C", str(self.root), "-c", "core.fsmonitor=false",
                "-c", "core.untrackedCache=false",
            ])
            self.assertEqual(
                {key: value for key, value in env.items() if key.upper().startswith("GIT_")},
                {"GIT_NO_REPLACE_OBJECTS": "1", "GIT_OPTIONAL_LOCKS": "0"},
            )
            operation = tuple(arguments[7:])
            if operation == ("check-attr", "--all", "--stdin", "-z"):
                self.assertEqual(timeout, 30)
                self.assertEqual(input, b"\0".join(names) + b"\0")
                return b""
            if operation == ("ls-tree", "-r", "-z", "--full-tree", "b" * 40):
                self.assertEqual(timeout, 30)
                self.assertIsNone(input)
                return b"".join(entries[name][0] + b" blob " + entries[name][1] + b"\t" + name + b"\0"
                                for name in names)
            self.assertEqual(timeout, 30)
            self.assertIsNone(input)
            return outputs[operation]

        return check_output

    def test_source_inventory_hashes_sorted_regular_tracked_files(self) -> None:
        first = self.root / "src" / "first.cs"
        second = self.root / "src" / "second.cs"
        first.parent.mkdir()
        first.write_bytes(b"first\r\n")
        second.write_bytes(b"second\n")
        index = (self.source_index_entry("src/second.cs", mode=b"100755", object_id=self.blob_id(second.read_bytes()))
                 + self.source_index_entry("src/first.cs", object_id=self.blob_id(first.read_bytes())))
        with patch.dict(os.environ, {"GIT_DIR": "other", "GIT_INDEX_FILE": "other-index"}), \
                patch.object(tool.subprocess, "check_output", side_effect=self.source_git_output(index)):
            actual = tool.source_inventory(self.root)
        files = [
            {"path": "src/first.cs", "sha256": hashlib.sha256(b"first\r\n").hexdigest()},
            {"path": "src/second.cs", "sha256": hashlib.sha256(b"second\n").hexdigest()},
        ]
        encoded = json.dumps(files, ensure_ascii=True, sort_keys=True).encode()
        self.assertEqual(actual, {
            "commit": "b" * 40,
            "sha256": hashlib.sha256(encoded).hexdigest(),
            "files": files,
        })

    def test_source_inventory_allows_build_outputs_but_rejects_ignored_worktree_inputs(self) -> None:
        tracked = self.root / "src" / "project" / "tracked.csproj"
        tracked.parent.mkdir(parents=True)
        tracked.write_bytes(b"<Project />\n")
        name = "src/project/tracked.csproj"
        git = self.source_git_output(self.source_index_entry(
            name, object_id=self.blob_id(tracked.read_bytes())))
        ignored = b"src/project/bin/\0eng/__pycache__/\0TestResults/\0"

        def check_output(arguments, **kwargs):
            if tuple(arguments[7:]) == ("ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z"):
                return ignored
            return git(arguments, **kwargs)

        with patch.object(tool.subprocess, "check_output", side_effect=check_output):
            self.assertEqual(tool.source_inventory(self.root)["files"][0]["path"], name)
            for path in (b"src/project/packages.lock.json", b"src/project/local-settings/", b"src/project/extra/bin/"):
                with self.subTest(path=path):
                    previous = ignored
                    ignored += path + b"\0"
                    with self.assertRaisesRegex(ValueError, "ignored non-output files"):
                        tool.source_inventory(self.root)
                    ignored = previous

    def test_source_inventory_rejects_hidden_index_flags_before_hashing(self) -> None:
        tracked = self.root / "tracked.cs"
        tracked.write_bytes(b"tracked")
        valid = self.source_index_entry("tracked.cs")
        for flag in (b"h", b"S", b"s"):
            with self.subTest(flag=flag):
                index = valid + self.source_index_entry("hidden.cs", flag=flag)
                with patch.object(tool.subprocess, "check_output", side_effect=self.source_git_output(index)), \
                        patch.object(tool, "source_file_digest") as digest:
                    with self.assertRaisesRegex(ValueError, "assume-unchanged or skip-worktree"):
                        tool.source_inventory(self.root)
                digest.assert_not_called()

    def test_source_inventory_rejects_nonregular_or_unmerged_index_entries_before_hashing(self) -> None:
        tracked = self.root / "tracked.cs"
        tracked.write_bytes(b"tracked")
        valid = self.source_index_entry("tracked.cs")
        for mode, stage in ((b"120000", b"0"), (b"160000", b"0"), (b"100644", b"1")):
            with self.subTest(mode=mode, stage=stage):
                index = valid + self.source_index_entry("other.cs", mode=mode, stage=stage)
                with patch.object(tool.subprocess, "check_output", side_effect=self.source_git_output(index)), \
                        patch.object(tool, "source_file_digest") as digest:
                    with self.assertRaisesRegex(ValueError, "regular files without unresolved"):
                        tool.source_inventory(self.root)
                digest.assert_not_called()

    def test_source_inventory_rejects_malformed_indexes_and_object_ids_before_hashing(self) -> None:
        tracked = self.root / "tracked.cs"
        tracked.write_bytes(b"tracked")
        valid = self.source_index_entry("tracked.cs")
        cases = (
            (b"", "empty or malformed"),
            (valid[:-1], "empty or malformed"),
            (b"malformed\0", "index entry is malformed"),
            (valid + self.source_index_entry("other.cs", object_id=b"0" * 40), "object ID is invalid"),
            (valid + self.source_index_entry("other.cs", object_id=b"z" * 40), "object ID is invalid"),
            (valid + self.source_index_entry("other.cs", object_id=b"a" * 39), "object ID is invalid"),
            (valid + self.source_index_entry("other.cs", object_id=b"a" * 64), "object ID is invalid"),
            (valid + valid, "ambiguous or duplicated"),
        )
        for index, message in cases:
            with self.subTest(index=index):
                with patch.object(tool.subprocess, "check_output", side_effect=self.source_git_output(index)), \
                        patch.object(tool, "source_file_digest") as digest:
                    with self.assertRaisesRegex(ValueError, message):
                        tool.source_inventory(self.root)
                digest.assert_not_called()

    def test_source_inventory_rejects_unsafe_missing_or_linked_paths_before_hashing(self) -> None:
        tracked = self.root / "tracked.cs"
        tracked.write_bytes(b"tracked")
        valid = self.source_index_entry("tracked.cs")
        for name, message in (("../outside.cs", "Unsafe relative source path"),
                              ("dir\\file.cs", "ambiguous or duplicated"),
                              ("missing.cs", "tracked source file is missing")):
            with self.subTest(name=name):
                index = valid + self.source_index_entry(name)
                with patch.object(tool.subprocess, "check_output", side_effect=self.source_git_output(index)), \
                        patch.object(tool, "source_file_digest") as digest:
                    with self.assertRaisesRegex(ValueError, message):
                        tool.source_inventory(self.root)
                digest.assert_not_called()
        index = self.source_index_entry("dir/file.cs")
        for method in ("is_symlink", "is_junction"):
            with self.subTest(method=method):
                with patch.object(tool.subprocess, "check_output", side_effect=self.source_git_output(index)), \
                        patch.object(Path, method, return_value=True, create=True), \
                        patch.object(tool, "source_file_digest") as digest:
                    with self.assertRaisesRegex(ValueError, "traverses a link"):
                        tool.source_inventory(self.root)
                digest.assert_not_called()

    def test_source_inventory_rejects_clean_filters_before_status_or_hashing(self) -> None:
        (self.root / "tracked.cs").write_bytes(b"tracked")
        initial = self.source_git_output(self.source_index_entry("tracked.cs"))
        cases = (
            (b"tracked.cs\0filter\0unset\0", "must not use Git clean filters"),
            (b"tracked.cs\0filter\0unspecified\0", "must not use Git clean filters"),
            (b"tracked.cs\0filter\0lfs\0", "must not use Git clean filters"),
            (b"tracked.cs\0text\0auto\0tracked.cs\0filter\0custom\0", "must not use Git clean filters"),
            (b"tracked.cs\0filter\0", "malformed source attributes"),
            (b"tracked.cs\0filter\0lfs", "malformed source attributes"),
            (b"other.cs\0text\0auto\0", "malformed source attributes"),
            (b"tracked.cs\0\0auto\0", "malformed source attributes"),
            (b"tracked.cs\0text\0set\0tracked.cs\0text\0auto\0", "malformed source attributes"),
        )
        for attributes, message in cases:
            with self.subTest(attributes=attributes):
                def check_output(arguments, *, timeout, env, input=None):
                    result = initial(arguments, timeout=timeout, env=env, input=input)
                    if tuple(arguments[7:]) == ("check-attr", "--all", "--stdin", "-z"):
                        return attributes
                    return result

                with patch.object(tool.subprocess, "check_output", side_effect=check_output) as git, \
                        patch.object(tool, "source_file_digest") as digest:
                    with self.assertRaisesRegex(ValueError, message):
                        tool.source_inventory(self.root)
                digest.assert_not_called()
                operations = [tuple(call.args[0][7:]) for call in git.call_args_list]
                self.assertNotIn(("status", "--porcelain", "--untracked-files=normal"), operations)

    def test_source_inventory_accepts_nonfilter_git_attributes(self) -> None:
        (self.root / "tracked.cs").write_bytes(b"tracked")
        initial = self.source_git_output(self.source_index_entry("tracked.cs", object_id=self.blob_id(b"tracked")))

        def check_output(arguments, *, timeout, env, input=None):
            result = initial(arguments, timeout=timeout, env=env, input=input)
            if tuple(arguments[7:]) == ("check-attr", "--all", "--stdin", "-z"):
                return b"tracked.cs\0text\0set\0tracked.cs\0eol\0lf\0"
            return result

        with patch.object(tool.subprocess, "check_output", side_effect=check_output):
            source = tool.source_inventory(self.root)
        self.assertEqual(source["files"], [
            {"path": "tracked.cs", "sha256": hashlib.sha256(b"tracked").hexdigest()},
        ])

    def test_source_inventory_rejects_index_differences_from_committed_tree(self) -> None:
        (self.root / "tracked.cs").write_bytes(b"tracked")
        initial = self.source_git_output(self.source_index_entry("tracked.cs"))
        entry = b"100644 blob " + b"a" * 40 + b"\ttracked.cs\0"
        cases = (
            (b"", "committed source tree is empty or malformed"),
            (entry[:-1], "committed source tree is empty or malformed"),
            (b"100644 blob " + b"c" * 40 + b"\ttracked.cs\0", "index does not match"),
            (b"100755 blob " + b"a" * 40 + b"\ttracked.cs\0", "index does not match"),
            (b"100644 blob " + b"a" * 40 + b"\tother.cs\0", "index does not match"),
            (b"100644 commit " + b"a" * 40 + b"\ttracked.cs\0", "nonregular entries"),
            (entry + entry, "duplicate paths"),
        )
        for tree, message in cases:
            with self.subTest(tree=tree):
                def check_output(arguments, *, timeout, env, input=None):
                    result = initial(arguments, timeout=timeout, env=env, input=input)
                    if tuple(arguments[7:]) == ("ls-tree", "-r", "-z", "--full-tree", "b" * 40):
                        return tree
                    return result

                with patch.object(tool.subprocess, "check_output", side_effect=check_output), \
                        patch.object(tool, "source_file_digest") as digest:
                    with self.assertRaisesRegex(ValueError, message):
                        tool.source_inventory(self.root)
                digest.assert_not_called()

    def test_source_inventory_rejects_worktree_hash_mismatch_even_when_git_status_is_clean(self) -> None:
        tracked = self.root / "tracked.cs"
        index = self.source_index_entry("tracked.cs", object_id=self.blob_id(b"tracked\n"))
        for contents in (b"changed\n", b"tracked\r\n", b"tracked"):
            with self.subTest(contents=contents):
                tracked.write_bytes(contents)
                with patch.object(tool.subprocess, "check_output", side_effect=self.source_git_output(index)):
                    with self.assertRaisesRegex(ValueError, "bytes do not match the committed Git blob"):
                        tool.source_inventory(self.root)

    def test_source_inventory_rejects_changes_during_collection(self) -> None:
        tracked = self.root / "tracked.cs"
        tracked.write_bytes(b"tracked")
        index = self.source_index_entry("tracked.cs", object_id=self.blob_id(b"tracked"))
        cases = (
            (("rev-parse", "--show-toplevel"), str(self.root.parent).encode("utf-8") + b"\n",
             "Git source root changed", 2),
            (("rev-parse", "HEAD"), b"c" * 40 + b"\n", "Source commit changed", 2),
            (("ls-files", "-v", "--stage", "-z"), self.source_index_entry("tracked.cs", flag=b"h"),
             "Tracked source index changed", 2),
            (("status", "--porcelain", "--untracked-files=normal"), b" M tracked.cs",
             "Source inputs changed", 2),
            (("check-attr", "--all", "--stdin", "-z"), b"tracked.cs\0text\0set\0",
             "Git source attributes changed", 2),
            (("check-attr", "--all", "--stdin", "-z"), b"tracked.cs\0text\0set\0",
             "Git source attributes changed", 3),
        )
        for target, changed, message, changed_at in cases:
            with self.subTest(target=target, changed_at=changed_at):
                initial = self.source_git_output(index)
                calls = 0

                def check_output(arguments, *, timeout, env, input=None):
                    nonlocal calls
                    result = initial(arguments, timeout=timeout, env=env, input=input)
                    if tuple(arguments[7:]) == target:
                        calls += 1
                        return changed if calls == changed_at else result
                    return result

                with patch.object(tool.subprocess, "check_output", side_effect=check_output):
                    with self.assertRaisesRegex(ValueError, message):
                        tool.source_inventory(self.root)
                self.assertEqual(calls, changed_at)

    def test_source_inventory_rejects_a_different_git_root_before_hashing(self) -> None:
        index = self.source_index_entry("tracked.cs")
        initial = self.source_git_output(index)

        def check_output(arguments, *, timeout, env, input=None):
            result = initial(arguments, timeout=timeout, env=env, input=input)
            if tuple(arguments[7:]) == ("rev-parse", "--show-toplevel"):
                return str(self.root.parent).encode("utf-8") + b"\n"
            return result

        with patch.object(tool.subprocess, "check_output", side_effect=check_output), \
                patch.object(tool, "source_file_digest") as digest:
            with self.assertRaisesRegex(ValueError, "Git source root does not match"):
                tool.source_inventory(self.root)
        digest.assert_not_called()

    def test_source_inventory_rejects_an_invalid_commit_before_hashing(self) -> None:
        index = self.source_index_entry("tracked.cs")
        for commit in (b"", b"0" * 40, b"z" * 40, b"a" * 39, b"a" * 64):
            with self.subTest(commit=commit):
                initial = self.source_git_output(index)

                def check_output(arguments, *, timeout, env, input=None):
                    result = initial(arguments, timeout=timeout, env=env, input=input)
                    if tuple(arguments[7:]) == ("rev-parse", "HEAD"):
                        return commit + b"\n"
                    return result

                with patch.object(tool.subprocess, "check_output", side_effect=check_output), \
                        patch.object(tool, "source_file_digest") as digest:
                    with self.assertRaisesRegex(ValueError, "Source commit ID is invalid"):
                        tool.source_inventory(self.root)
                digest.assert_not_called()

    def test_source_inventory_requires_windows_junction_detection_before_git(self) -> None:
        with patch.object(tool.os, "name", "nt"), \
                patch.object(Path, "is_junction", None, create=True), \
                patch.object(tool.subprocess, "check_output") as check_output:
            with self.assertRaisesRegex(ValueError, "Windows junction detection"):
                tool.source_inventory(self.root)
        check_output.assert_not_called()

    def test_verify_source_command_requires_the_verified_commit_without_running_suites(self) -> None:
        source = {"commit": "a" * 40, "sha256": "b" * 64}
        proof = self.root / "committed-source.json"
        for expected, exit_code, diagnostic in (
            (source["commit"], 0, source["sha256"]),
            ("c" * 40, 1, "does not match the expected source commit"),
        ):
            with self.subTest(expected=expected), patch.object(tool, "source_inventory", return_value=source), \
                    patch.object(tool, "execute_suite") as execute, \
                    contextlib.redirect_stdout(io.StringIO()) as output, \
                    contextlib.redirect_stderr(io.StringIO()) as errors:
                self.assertEqual(tool.main(["verify-source", "--commit", expected, "--output", str(proof)]), exit_code)
                self.assertIn(diagnostic, (output if exit_code == 0 else errors).getvalue())
                execute.assert_not_called()
                self.assertEqual(json.loads(proof.read_bytes()), source)

    def test_recorded_process_retains_stdout_stderr_and_checks_exit(self) -> None:
        log = self.root / "command.log"
        tool.run_recorded([sys.executable, "-c", "import sys; print('out'); print('err', file=sys.stderr)"],
                          log, dict(os.environ), timeout=30)
        self.assertIn("out", log.read_text())
        self.assertIn("err", log.read_text())
        with self.assertRaisesRegex(ValueError, "exited 7"):
            tool.run_recorded([sys.executable, "-c", "raise SystemExit(7)"], log, dict(os.environ), timeout=30)

    def arguments(self) -> list[str]:
        return ["--framework", "net10.0", "--rid", "win-x64", "--project", tool.SUITES[0],
                "--project", tool.SUITES[1], "--artifacts-root", str(self.root), "--work-root", str(self.root)]

    def test_cross_host_selection_is_rejected_before_running_or_creating_artifacts(self) -> None:
        with patch.object(tool, "native_host", return_value="linux-arm64"), \
                patch.object(tool, "execute_suite") as execute, contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(tool.main(self.arguments()), 1)
        execute.assert_not_called()
        self.assertEqual(list(self.root.glob("native-suites-*")), [])

    def test_missing_external_test_tool_is_rejected_before_creating_artifacts(self) -> None:
        with patch.object(tool, "native_host", return_value="win-x64"), \
                patch.object(tool.shutil, "which", side_effect=lambda name: None if name == "pwsh" else "present"), \
                patch.object(tool, "execute_suite") as execute, contextlib.redirect_stderr(io.StringIO()) as errors:
            self.assertEqual(tool.main(self.arguments()), 1)
        self.assertIn("missing from PATH: pwsh", errors.getvalue())
        execute.assert_not_called()
        self.assertEqual(list(self.root.glob("native-suites-*")), [])

    def test_suite_failure_is_retained_and_does_not_hide_other_selected_suites(self) -> None:
        source = {"commit": "abc", "sha256": "123", "files": []}
        with patch.object(tool, "native_host", return_value="win-x64"), \
                patch.object(tool, "missing_fixture_settings", return_value=[]), \
                patch.object(tool, "source_inventory", return_value=source), \
                patch.object(tool, "validate_suite_inventory"), \
                patch.object(tool, "execute_suite", side_effect=[
                    ValueError("IL diagnostic"),
                    {"project": tool.SUITES[1], "outcome": "passed"},
                ]) as execute, \
                contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(tool.main(self.arguments()), 1)
        self.assertEqual(execute.call_count, 2)
        summaries = list(self.root.glob("native-suites-*/summary.json"))
        self.assertEqual(len(summaries), 1)
        summary = json.loads(summaries[0].read_bytes())
        self.assertEqual(summary["outcome"], "failed")
        self.assertEqual([x["outcome"] for x in summary["suites"]], ["failed", "passed"])
        self.assertEqual(summary["suites"][0]["error"], "IL diagnostic")
        self.assertFalse(summary["releaseQualified"])

    def test_changed_source_aborts_remaining_suites_and_marks_summary_failed(self) -> None:
        before = {"commit": "abc", "sha256": "123", "files": []}
        with patch.object(tool, "native_host", return_value="win-x64"), \
                patch.object(tool, "missing_fixture_settings", return_value=[]), \
                patch.object(tool, "source_inventory", side_effect=[before, before | {"sha256": "456"}]), \
                patch.object(tool, "validate_suite_inventory"), \
                patch.object(tool, "execute_suite", return_value={"project": tool.SUITES[0], "outcome": "passed"}) as execute, \
                contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(tool.main(self.arguments()), 1)
        self.assertEqual(execute.call_count, 1)
        summary = json.loads(next(self.root.glob("native-suites-*/summary.json")).read_bytes())
        self.assertEqual(summary["outcome"], "failed")
        self.assertIn("Source inputs changed", summary["sourceError"])


if __name__ == "__main__":
    unittest.main()
