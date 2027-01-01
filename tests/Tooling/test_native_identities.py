# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

from __future__ import annotations

import contextlib
from copy import deepcopy
import hashlib
import io
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "eng"))
import run_native_suites as runner
from specification import manage, native_identities, native_receipt


def requirement(test_ids: list[str], identifier: str = "requirement") -> dict:
    return {
        "id": identifier,
        "review": {"status": "unreviewed", "note": "", "roles": []},
        "implementation": {"status": "pending", "testIds": test_ids, "nativeEvidence": []},
    }


def method_group(class_name: str, method_name: str, passed_cases: int = 1) -> dict:
    return {"className": class_name, "methodName": method_name, "passedCases": passed_cases}


def candidates_by_id(ledger: dict, inventories: list[dict]) -> dict[str, dict]:
    return {entry["testId"]: entry for entry in native_identities.map_observed_test_ids(ledger, inventories)}


class ObservedIdentityMappingTests(unittest.TestCase):
    def test_exact_matching_preserves_project_and_class_ambiguity(self) -> None:
        ledger = {"requirements": [
            requirement([
                "Same", "First.Same", "Alpha.Zone.First.Same", "Zone.First.Same",
                "Alpha.Zone.First.SAME", "same", "Missing",
            ]),
            requirement(["Same"], "another"),
        ]}
        inventories = [
            {"project": "B.Tests", "methodGroups": [method_group("Alpha.Zone.First", "Same", 4)]},
            {"project": "A.Tests", "methodGroups": [
                method_group("Beta.Zone.First", "Same"),
                method_group("Alpha.Zone.First", "same"),
                method_group("Alpha.Zone.First", "Same", 2),
                method_group("Alpha.Second", "Same", 3),
            ]},
        ]
        result = native_identities.map_observed_test_ids(ledger, inventories)
        self.assertEqual([entry["testId"] for entry in result], sorted({
            test_id for row in ledger["requirements"] for test_id in row["implementation"]["testIds"]
        }))
        mapped = {entry["testId"]: entry for entry in result}
        self.assertEqual(mapped["Same"]["candidateGroups"], [
            {"project": "A.Tests", **method_group("Alpha.Second", "Same", 3)},
            {"project": "A.Tests", **method_group("Alpha.Zone.First", "Same", 2)},
            {"project": "A.Tests", **method_group("Beta.Zone.First", "Same")},
            {"project": "B.Tests", **method_group("Alpha.Zone.First", "Same", 4)},
        ])
        self.assertEqual(mapped["Same"]["observedGroupCount"], 4)
        self.assertFalse(mapped["Same"]["candidatesTruncated"])
        self.assertEqual(mapped["First.Same"]["candidateGroups"], [
            {"project": "A.Tests", **method_group("Alpha.Zone.First", "Same", 2)},
            {"project": "A.Tests", **method_group("Beta.Zone.First", "Same")},
            {"project": "B.Tests", **method_group("Alpha.Zone.First", "Same", 4)},
        ])
        self.assertEqual(mapped["Alpha.Zone.First.Same"]["candidateGroups"], [
            {"project": "A.Tests", **method_group("Alpha.Zone.First", "Same", 2)},
            {"project": "B.Tests", **method_group("Alpha.Zone.First", "Same", 4)},
        ])
        for test_id in ("Zone.First.Same", "Alpha.Zone.First.SAME", "Missing"):
            self.assertEqual(mapped[test_id], {
                "testId": test_id, "observedGroupCount": 0,
                "candidateGroups": [], "candidatesTruncated": False,
            })
        self.assertEqual(mapped["same"]["candidateGroups"], [
            {"project": "A.Tests", **method_group("Alpha.Zone.First", "same")},
        ])

    def test_candidate_limit_keeps_the_total_and_reports_only_actual_truncation(self) -> None:
        groups = [method_group(f"Namespace{i:02}.Values", "Many") for i in range(17)]
        groups += [method_group(f"Namespace{i:02}.Values", "Exact") for i in range(16)]
        ledger = {"requirements": [requirement(["Many", "Exact", "Absent"])]}
        mapped = candidates_by_id(ledger, [{"project": "Project", "methodGroups": list(reversed(groups))}])
        self.assertEqual(mapped["Many"]["observedGroupCount"], 17)
        self.assertEqual(len(mapped["Many"]["candidateGroups"]), 16)
        self.assertTrue(mapped["Many"]["candidatesTruncated"])
        self.assertEqual([item["className"] for item in mapped["Many"]["candidateGroups"]],
                         [f"Namespace{i:02}.Values" for i in range(16)])
        self.assertEqual(mapped["Exact"]["observedGroupCount"], 16)
        self.assertEqual(len(mapped["Exact"]["candidateGroups"]), 16)
        self.assertFalse(mapped["Exact"]["candidatesTruncated"])
        self.assertFalse(mapped["Absent"]["candidatesTruncated"])

    def test_invalid_ledger_and_method_group_shapes_are_rejected(self) -> None:
        valid = {"project": "P", "methodGroups": [method_group("N.C", "M")]}
        ledger = {"requirements": [requirement(["M"])]}
        invalid_inventories = [
            {"project": "", "methodGroups": []},
            {"project": "P", "methodGroups": "invalid"},
            {"project": "P", "methodGroups": [method_group("", "M")]},
            {"project": "P", "methodGroups": [method_group("N.C", "")]},
            {"project": "P", "methodGroups": [method_group("N.C", "M", 0)]},
            {"project": "P", "methodGroups": [method_group("N.C", "M", True)]},
            {"project": "P", "methodGroups": [method_group("N.C", "M", native_receipt.MAX_TRX_BYTES + 1)]},
            {"project": "P", "methodGroups": [method_group("N.C", "M") | {"extra": 1}]},
        ]
        for inventory in invalid_inventories:
            with self.subTest(inventory=inventory):
                with self.assertRaisesRegex(ValueError, "invalid"):
                    native_identities.map_observed_test_ids(ledger, [inventory])
        with self.assertRaisesRegex(ValueError, "duplicate group"):
            native_identities.map_observed_test_ids(ledger, [valid, deepcopy(valid)])
        with self.assertRaisesRegex(ValueError, "Invalid test/evidence"):
            native_identities.map_observed_test_ids({"requirements": [requirement([""])]}, [valid])
        with self.assertRaisesRegex(ValueError, "requirement ledger is invalid"):
            native_identities.map_observed_test_ids({"requirements": {}}, [valid])

    def test_mapping_limits_accept_boundary_and_reject_excess(self) -> None:
        inventory = {"project": "P", "methodGroups": [method_group("N.C", "M")]}
        ledger = {"requirements": [requirement(["M"])]}
        estimate = 256 + 12 * len("M") + 256 + 12 * (len("P") + len("N.C") + len("M"))
        for name, boundary, message in (
            ("MAX_TEST_IDS", 1, "test-ID limit"),
            ("MAX_METHOD_GROUPS", 1, "method-group limit"),
            ("MAX_INDEX_CHARACTERS", 5, "method-name limit"),
            ("MAX_REPORT_ESTIMATE", estimate, "report limit"),
        ):
            with self.subTest(limit=name), patch.object(native_identities, name, boundary):
                self.assertEqual(candidates_by_id(ledger, [inventory])["M"]["observedGroupCount"], 1)
            with self.subTest(limit=name, over=True), patch.object(native_identities, name, boundary - 1):
                with self.assertRaisesRegex(ValueError, message):
                    native_identities.map_observed_test_ids(ledger, [inventory])


class ObservedIdentityReportTests(unittest.TestCase):
    def setUp(self) -> None:
        directory = tempfile.TemporaryDirectory(prefix="xregistry-native-identities-")
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.run = self.root / "run"
        self.run.mkdir()
        self.ledger_path = self.root / manage.LEDGER
        self.ledger_path.parent.mkdir(parents=True)
        scope_path = self.root / manage.SCOPE
        scope_path.parent.mkdir(parents=True)
        scope = {"schemaVersion": 1, "normative": {"core/spec.md": "core"}}
        scope_path.write_bytes(native_receipt.encoded(scope))
        (self.root / manage.LOCK).write_bytes(native_receipt.encoded(scope))
        self.ledger = {"requirements": [
            requirement(["Parameterized", "Values.Parameterized", "Fixture.Values.Parameterized", "Missing"])
            | {"source": {"path": "core/spec.md"}}
        ]}
        self.ledger_path.write_bytes(native_receipt.encoded(self.ledger))
        self.source = {
            "commit": "a" * 40,
            "sha256": "b" * 64,
            "files": [{"path": path.as_posix(),
                       "sha256": hashlib.sha256((self.root / path).read_bytes()).hexdigest()}
                      for path in (manage.LEDGER, manage.SCOPE, manage.LOCK)],
        }

    def make_suite(self, project: str, *, include_proof_case: bool = True) -> dict:
        directory = self.run / project
        directory.mkdir()
        proof_definition = (
            f'<UnitTest id="proof"><TestMethod className="{runner.PROOF_CLASS}" name="{runner.PROOF_METHOD}"/></UnitTest>'
            if include_proof_case else ""
        )
        proof_result = (
            f'<UnitTestResult testId="proof" testName="{runner.PROOF_METHOD}" outcome="Passed"/>'
            if include_proof_case else ""
        )
        exclusions = runner.describe_exclusions(runner.os_exclusions(project, "win-x64"))
        required = runner.os_cases(project, "win")
        required_definitions = "".join(
            f'<UnitTest id="required{i}"><TestMethod className="{class_name}" name="{method}"/></UnitTest>'
            for i, (class_name, method, _) in enumerate(required)
        )
        required_results = "".join(
            f'<UnitTestResult testId="required{i}" testName="{display}" outcome="Passed"/>'
            for i, (_, _, display) in enumerate(required)
        )
        skip_definitions = "".join(
            f'<UnitTest id="skip{i}"><TestMethod className="{case["className"]}" name="{case["methodName"]}"/></UnitTest>'
            for i, case in enumerate(exclusions)
        )
        skip_results = "".join(
            f'<UnitTestResult testId="skip{i}" testName="{case["displayName"]}" outcome="NotExecuted">'
            "<Output><DebugTrace>Skipped: Test is restricted to run on the following operating systems: `Linux`."
            "</DebugTrace></Output></UnitTestResult>"
            for i, case in enumerate(exclusions)
        )
        trx = f"""<TestRun xmlns="{native_receipt.TRX_NAMESPACE}">
          <TestDefinitions>
            <UnitTest id="a"><TestMethod className="Fixture.Values" name="Parameterized"/></UnitTest>
            <UnitTest id="b"><TestMethod className="Fixture.Values" name="Parameterized"/></UnitTest>
            {proof_definition}
            {required_definitions}
            {skip_definitions}
          </TestDefinitions>
          <Results>
            <UnitTestResult testId="a" testName="Parameterized(System.Int32)" outcome="Passed"/>
            <UnitTestResult testId="b" testName="Parameterized(System.String)" outcome="Passed"/>
            {proof_result}
            {required_results}
            {skip_results}
          </Results>
        </TestRun>""".encode()
        process = {"runtimeMajor": 10, "os": "win", "processArchitecture": "x64", "osArchitecture": "x64"}
        artifacts = {
            "trxSha256": ("results/native.trx", trx),
            "proofSha256": ("proof.json", native_receipt.encoded(
                process | {"nativeAot": True, "jitCompiledMethods": 0})),
            "managedTrxSha256": ("control-results/control.trx", trx),
            "managedProofSha256": ("managed-proof.json", native_receipt.encoded(
                process | {"nativeAot": False, "jitCompiledMethods": 1})),
        }
        hashes = {}
        for key, (relative, content) in artifacts.items():
            path = directory / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content)
            hashes[key] = hashlib.sha256(content).hexdigest()
        groups = [method_group("Fixture.Values", "Parameterized", 2)]
        for class_name, method in sorted({(class_name, method) for class_name, method, _ in required}):
            groups.append(method_group(class_name, method, sum(
                count for key, count in required.items() if key[:2] == (class_name, method))))
        if include_proof_case:
            groups.append(method_group(runner.PROOF_CLASS, runner.PROOF_METHOD))
        inventory = {
            "schemaVersion": 1,
            "kind": "development-native-tunit-method-inventory",
            "releaseQualified": False,
            "project": project,
            "framework": "net10.0",
            "rid": "win-x64",
            **hashes,
            "methodGroups": groups,
        }
        inventory_path = directory / "method-inventory.json"
        inventory_path.write_bytes(native_receipt.encoded(inventory))
        binaries = {
            "executableSha256": (f"native/{project}.exe", b"native test image"),
            "managedSha256": (f"build/bin/{project}/net10.0/{project}.dll", b"managed test image"),
        }
        for key, (relative, content) in binaries.items():
            path = directory / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content)
            hashes[key] = hashlib.sha256(content).hexdigest()
        publish_log = directory / "publish.log"
        publish_log.write_bytes(b"Generating native code\n")
        hashes["publishLogSha256"] = hashlib.sha256(publish_log.read_bytes()).hexdigest()
        return {
            "project": project,
            "outcome": "passed",
            "cases": sum(group["passedCases"] for group in groups),
            "observedMethodGroups": len(groups),
            **hashes,
            "methodInventorySha256": hashlib.sha256(inventory_path.read_bytes()).hexdigest(),
            **({"platformExcludedCases": exclusions} if exclusions else {}),
        }

    def write_report(self, suites: list[dict]) -> dict:
        with patch.object(runner, "ROOT", self.root):
            return runner.write_observed_test_id_report(
                self.run, self.source, [suite["project"] for suite in suites], suites, "net10.0", "win-x64"
            )

    def test_retained_run_rebuilds_evidence_instead_of_trusting_digest_consistent_reports(self) -> None:
        project = runner.SUITES[0]
        suite = self.make_suite(project)
        directory = self.run / project
        publish_log = directory / "publish.log"
        original_log = publish_log.read_bytes()
        proof = runner.verify_run(directory / "results" / "native.trx", directory / "proof.json", "net10.0", "win-x64")
        receipt = native_receipt.encoded(proof.receipt)
        receipt_path = directory / "receipt.json"
        receipt_path.write_bytes(receipt)
        suite["receiptSha256"] = hashlib.sha256(receipt).hexdigest()
        report = self.write_report([suite])
        summary = {
            "schemaVersion": 1, "scope": "development-native-tunit-suites", "releaseQualified": False,
            "outcome": "passed", "framework": "net10.0", "rid": "win-x64",
            "sourceCommit": self.source["commit"], "sourceSha256": self.source["sha256"],
            "selectedProjects": [project], "excludedProjects": runner.EXCLUDED,
            "suites": [suite], "observedTestIdReport": report,
        }
        for name in ("source-before.json", "source-after.json"):
            runner.write_json(self.run / name, self.source)
        path = self.run / "summary.json"
        runner.write_json(path, summary)
        with patch.object(runner, "ROOT", self.root):
            verified = runner.verify_observed_run(self.run, self.source, "net10.0", "win-x64")
            self.assertEqual(verified.summary_sha256, hashlib.sha256(path.read_bytes()).hexdigest())
            self.assertEqual(verified.observed_report_sha256, report["sha256"])
            self.assertEqual(verified.test_ids["Fixture.Values.Parameterized"], ("unchecked", None))
            self.assertEqual(verified.test_ids["Missing"], ("not-observed", None))
            self.assertEqual(verified.requirement_test_ids, {
                "requirement": ("Fixture.Values.Parameterized", "Missing", "Parameterized", "Values.Parameterized"),
            })
            verify_control = runner.verify_control
            original_summary = path.read_bytes()

            def replace_summary_during_control(*args, **kwargs):
                result = verify_control(*args, **kwargs)
                path.write_bytes(original_summary + b"\n")
                return result

            with patch.object(runner, "verify_control", side_effect=replace_summary_during_control):
                with self.assertRaisesRegex(ValueError, "Retained native run summary changed"):
                    runner.verify_observed_run(self.run, self.source, "net10.0", "win-x64")
            path.write_bytes(original_summary)
            def incorrect_control_diagnostic(_args, *, _managed_control_proof):
                print("Native receipt error: unrelated failure", file=sys.stderr)
                return 1

            with patch.object(native_receipt, "main", side_effect=incorrect_control_diagnostic):
                with self.assertRaisesRegex(ValueError, "did not reject the managed control as non-native"):
                    runner.verify_observed_run(self.run, self.source, "net10.0", "win-x64")
            publish_log.write_text("Generating native code\nwarning IL2026: simulated diagnostic", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "publication emitted IL diagnostics"):
                runner.verify_observed_run(self.run, self.source, "net10.0", "win-x64")
            publish_log.write_bytes(original_log + b"Different successful build\n")
            with self.assertRaisesRegex(ValueError, "retained native publish log differs"):
                runner.verify_observed_run(self.run, self.source, "net10.0", "win-x64")
            publish_log.write_bytes(original_log)
            receipt_path.write_bytes(receipt + b"\n")
            suite["receiptSha256"] = hashlib.sha256(receipt_path.read_bytes()).hexdigest()
            runner.write_json(path, summary)
            with self.assertRaisesRegex(ValueError, "does not match the rebuilt native receipt"):
                runner.verify_observed_run(self.run, self.source, "net10.0", "win-x64")
            receipt_path.write_bytes(receipt)
            suite["receiptSha256"] = hashlib.sha256(receipt).hexdigest()
            runner.write_json(path, summary)
            with self.assertRaisesRegex(ValueError, "requires all generic suites"):
                runner.verify_observed_run(self.run, self.source, "net10.0", "win-x64", require_complete=True)
            wrong_source = self.source | {"commit": "f" * 40}
            with self.assertRaisesRegex(ValueError, "do not match the verified checkout"):
                runner.verify_observed_run(self.run, wrong_source, "net10.0", "win-x64")
            report_path = self.run / report["file"]
            report_path.write_bytes(report_path.read_bytes() + b"\n")
            report["sha256"] = hashlib.sha256(report_path.read_bytes()).hexdigest()
            runner.write_json(path, summary)
            with self.assertRaisesRegex(ValueError, "does not match the rebuilt report"):
                runner.verify_observed_run(self.run, self.source, "net10.0", "win-x64")

    def test_retained_native_matrix_rejects_unclassified_projects_before_reading_cells(self) -> None:
        cells = [(framework, rid, self.root / "run")
                 for framework in runner.native_receipt.FRAMEWORKS for rid in runner.native_receipt.RIDS]
        with patch.object(runner, "validate_suite_inventory", side_effect=ValueError("Unclassified test project.")), \
                patch.object(runner, "verify_observed_run") as verify:
            with self.assertRaisesRegex(ValueError, "Unclassified test project"):
                runner.verify_observed_matrix(cells, self.source)
            verify.assert_not_called()

    def test_retained_native_matrix_requires_matching_discovery_on_every_host_per_framework(self) -> None:
        self.enterContext(patch.object(runner, "validate_suite_inventory"))
        cells = [(framework, rid, self.run / framework / rid)
                 for framework in native_receipt.FRAMEWORKS for rid in native_receipt.RIDS]

        def verify(run, source, framework, rid, *, require_complete):
            self.assertEqual(run, self.run / framework / rid)
            self.assertIs(source, self.source)
            self.assertTrue(require_complete)
            digest = "a" * 64 if framework == "net8.0" else "b" * 64
            summary_digest = hashlib.sha256(f"{framework}/{rid}".encode()).hexdigest()
            return runner.ObservedRunIdentity(dict.fromkeys(runner.SUITES, (10, digest)), summary_digest, digest, {
                "Consistent": ("matched", "d" * 64),
                "FrameworkDrift": ("matched", digest),
                "Unavailable": ("platform-excluded" if rid.startswith("linux") else "matched", "e" * 64),
            }, {
                "covered": ("Consistent",),
                "partial": ("Consistent", "FrameworkDrift", "Unavailable"),
                "unmapped": (),
                "with-portable-test": ("Consistent", "Unavailable"),
                "with-only-os-specific-test": ("Unavailable",),
            })

        with patch.object(runner, "verify_observed_run", side_effect=verify) as verify_run:
            report = runner.verify_observed_matrix(cells, self.source)
            self.assertEqual(verify_run.call_count, 12)
            self.assertEqual(report, runner.verify_observed_matrix(list(reversed(cells)), self.source))
            self.assertEqual(report["sourceCommit"], self.source["commit"])
            self.assertEqual(report["sourceSha256"], self.source["sha256"])
            self.assertIs(report["releaseQualified"], False)
            self.assertEqual(len(report["cells"]), 12)
            self.assertEqual(report["cells"][0], {
                "framework": "net10.0", "rid": "linux-arm64",
                "summarySha256": hashlib.sha256(b"net10.0/linux-arm64").hexdigest(),
                "observedReportSha256": "b" * 64,
            })
            self.assertEqual(report["frameworks"][0]["suites"], [
                {"project": project, "discoveredCases": 10, "identitySha256": "b" * 64}
                for project in sorted(runner.SUITES)
            ])
            coverage = report["testIdCoverage"]
            self.assertEqual(coverage["mappedTestIds"], 3)
            self.assertEqual(coverage["consistentPassingTestIds"], 1)
            self.assertEqual(coverage["consistentPassingTestIdsWithVerifiedExclusions"], 1)
            drift, unavailable = coverage["gaps"]
            self.assertEqual(drift["testId"], "FrameworkDrift")
            self.assertEqual(drift["unresolvedCells"], [])
            self.assertEqual([item["sha256"] for item in drift["signatures"]], ["a" * 64, "b" * 64])
            self.assertEqual(unavailable["testId"], "Unavailable")
            self.assertIs(unavailable["allApplicableCellsPassed"], True)
            self.assertEqual(len(unavailable["unresolvedCells"]), 6)
            self.assertTrue(all(cell["rid"].startswith("linux") and cell["status"] == "platform-excluded"
                                for cell in unavailable["unresolvedCells"]))
            self.assertEqual(report["requirementCoverage"], {
                "applicableRequirements": 5,
                "requirementsWithConsistentPassingTestIds": 1,
                "withoutTestIds": ["unmapped"],
                "withUnresolvedTestIds": [
                    {"requirementId": "partial", "testIds": ["FrameworkDrift", "Unavailable"]},
                    {"requirementId": "with-only-os-specific-test", "testIds": ["Unavailable"]},
                    {"requirementId": "with-portable-test", "testIds": ["Unavailable"]},
                ],
                "withOnlyVerifiedExclusions": [
                    {"requirementId": "with-only-os-specific-test", "testIds": ["Unavailable"],
                     "cellsWithoutPassingTests": [
                         {"framework": framework, "rid": rid}
                         for framework in sorted(runner.native_receipt.FRAMEWORKS)
                         for rid in ("linux-arm64", "linux-x64")
                     ]},
                    {"requirementId": "with-portable-test", "testIds": ["Unavailable"],
                     "cellsWithoutPassingTests": []},
                ],
            })
            verify_run.reset_mock()
            for invalid in (cells[:-1], [*cells[:-1], cells[0]]):
                with self.assertRaisesRegex(ValueError, "exactly one retained run"):
                    runner.verify_observed_matrix(invalid, self.source)
            verify_run.assert_not_called()

        def drift(run, source, framework, rid, *, require_complete):
            identities = verify(run, source, framework, rid, require_complete=require_complete)
            if framework == "net10.0" and rid == "linux-arm64":
                identities.discovery[runner.SUITES[0]] = (10, "c" * 64)
            return identities

        with patch.object(runner, "verify_observed_run", side_effect=drift):
            with self.assertRaisesRegex(ValueError, r"Discovery differs for XRegistry\.Core\.Tests on net10\.0"):
                runner.verify_observed_matrix(cells, self.source)

        def changed_mapping(run, source, framework, rid, *, require_complete):
            identities = verify(run, source, framework, rid, require_complete=require_complete)
            if framework == "net10.0" and rid == "linux-arm64":
                identities.requirement_test_ids["unmapped"] = ("Consistent",)
            return identities

        with patch.object(runner, "verify_observed_run", side_effect=changed_mapping):
            with self.assertRaisesRegex(ValueError, "same source-bound requirement mappings"):
                runner.verify_observed_matrix(cells, self.source)

        def omitted_test_id(run, source, framework, rid, *, require_complete):
            identities = verify(run, source, framework, rid, require_complete=require_complete)
            del identities.test_ids["Unavailable"]
            return identities

        with patch.object(runner, "verify_observed_run", side_effect=omitted_test_id):
            with self.assertRaisesRegex(ValueError, "omit test IDs from the source-bound requirement mappings"):
                runner.verify_observed_matrix(cells, self.source)

    def test_supplemental_runs_supply_only_their_own_applicable_methods(self) -> None:
        self.enterContext(patch.object(runner, "validate_suite_inventory"))
        cells = [(framework, rid, self.run / framework / rid)
                 for framework in native_receipt.FRAMEWORKS for rid in native_receipt.RIDS]
        extras = [(framework, rid, path / "extra") for framework, rid, path in cells]
        methods = {"core": ("Core", "Bridge"), "binding": ("OpcUa",)}
        absent = ("not-observed", None)
        observed = {"Core": ("matched", "a" * 64), "Bridge": absent, "OpcUa": absent}
        duplicate = drift = False

        def verify(run, source, framework, rid, *, require_complete, supplemental=False):
            self.assertIs(source, self.source)
            self.assertTrue(require_complete)
            self.assertEqual(run.name == "extra", supplemental)
            if not supplemental:
                return runner.ObservedRunIdentity(dict.fromkeys(runner.SUITES, (1, "1" * 64)),
                                                  "2" * 64, "3" * 64, observed, methods)
            discovery = {"XRegistry.OpcUa.Tests": (3, "1" * 64)}
            project = {"OpcUa": "XRegistry.OpcUa.Tests"}
            results = {"Core": absent, "Bridge": absent, "OpcUa": ("matched", "b" * 64)}
            if framework != "net8.0":
                discovery["XRegistry.Bridge.Tests"] = (4, "2" * 64)
                discovery["XRegistry.SampleHosting.Tests"] = (5, "3" * 64)
                project["Bridge"] = "XRegistry.Bridge.Tests"
                results["Bridge"] = ("matched", "c" * 64)
            if duplicate:
                results["Core"] = ("matched", "f" * 64)
            if drift and rid == "linux-arm64":
                discovery["XRegistry.OpcUa.Tests"] = (4, "9" * 64)
            return runner.ObservedRunIdentity(discovery, "4" * 64, "5" * 64, results, methods, project)

        with patch.object(runner, "verify_observed_run", side_effect=verify):
            report = runner.verify_observed_matrix(cells, self.source, extras)
            runner.require_matrix_requirement_coverage(report["requirementCoverage"])
            self.assertEqual(len(report["cells"]), 12)
            self.assertEqual(report["cells"][0]["supplementalSummarySha256"], "4" * 64)
            self.assertEqual(report["testIdCoverage"]["gaps"][0]["testId"], "Bridge")
            self.assertEqual({cell["framework"] for cell in report["testIdCoverage"]["gaps"][0]["unresolvedCells"]},
                             {"net8.0"})
            with self.assertRaisesRegex(ValueError, "supplemental"):
                runner.verify_observed_matrix(cells, self.source, extras[:-1])
            with self.assertRaisesRegex(ValueError, "supplemental"):
                runner.verify_observed_matrix(cells, self.source, [*extras[:-1], extras[0]])
            duplicate = True
            with self.assertRaisesRegex(ValueError, "both"):
                runner.verify_observed_matrix(cells, self.source, extras)
            duplicate, drift = False, True
            with self.assertRaisesRegex(ValueError, "Discovery differs"):
                runner.verify_observed_matrix(cells, self.source, extras)

    def test_missing_sample_case_on_a_supported_framework_cannot_be_excluded(self) -> None:
        observations = {
            (framework, rid): {
                "Bridge": ("not-observed", None) if framework == "net8.0" else ("matched", "b" * 64),
                "Core": ("matched", "c" * 64),
            }
            for framework in native_receipt.FRAMEWORKS for rid in native_receipt.RIDS
        }
        samples = frozenset({"Bridge"})
        methods = {"projection": ("Core", "Bridge")}
        coverage = runner.matrix_test_id_coverage(observations, samples)
        runner.require_matrix_requirement_coverage(runner.matrix_requirement_coverage(methods, coverage))
        with self.assertRaisesRegex(ValueError, "no passing test"):
            runner.require_matrix_requirement_coverage(
                runner.matrix_requirement_coverage({"projection": ("Bridge",)}, coverage))
        observations["net11.0", "win-x64"]["Bridge"] = ("not-observed", None)
        with self.assertRaisesRegex(ValueError, "1 with unresolved"):
            runner.require_matrix_requirement_coverage(
                runner.matrix_requirement_coverage(methods, runner.matrix_test_id_coverage(observations, samples)))
        observations["net8.0", "linux-x64"]["Bridge"] = ("matched", "b" * 64)
        with self.assertRaisesRegex(ValueError, "unsupported framework"):
            runner.matrix_test_id_coverage(observations, samples)

    def test_supplemental_run_requires_all_applicable_projects_and_rejects_generic_evidence(self) -> None:
        projects = list(runner.supplemental_suites("net10.0"))
        suites = [self.make_suite(project) for project in projects]
        report = self.write_report(suites)
        for name in ("source-before.json", "source-after.json"):
            runner.write_json(self.run / name, self.source)
        summary = {
            "schemaVersion": 1, "scope": "development-native-tunit-suites", "releaseQualified": False,
            "outcome": "passed", "framework": "net10.0", "rid": "win-x64",
            "sourceCommit": self.source["commit"], "sourceSha256": self.source["sha256"],
            "selectedProjects": projects, "excludedProjects": runner.excluded_projects(projects),
            "suites": suites, "observedTestIdReport": report,
        }
        path = self.run / "summary.json"
        runner.write_json(path, summary)
        with self.assertRaisesRegex(ValueError, "all generic suites"):
            runner.verify_observed_run(self.run, self.source, "net10.0", "win-x64", require_complete=True)
        with self.assertRaisesRegex(ValueError, "requires discovery"):
            runner.verify_observed_run(self.run, self.source, "net10.0", "win-x64", require_complete=True, supplemental=True)
        summary["selectedProjects"] = projects[:-1]
        summary["excludedProjects"] = runner.excluded_projects(projects[:-1])
        runner.write_json(path, summary)
        with self.assertRaisesRegex(ValueError, "all binding and sample suites"):
            runner.verify_observed_run(self.run, self.source, "net10.0", "win-x64", require_complete=True, supplemental=True)

    def test_platform_exclusion_requires_one_checked_signature_and_passing_evidence(self) -> None:
        fingerprint = "e" * 64
        excluded = {
            "observedGroupCount": 0, "discoveredOnlyGroupCount": 1,
            "candidateGroups": [{"discoveredSignatures": 1, "singleDiscoveredSignatureSha256": fingerprint}],
        }
        self.assertEqual(runner.native_identities.test_id_resolution(excluded), ("platform-excluded", fingerprint))
        self.assertEqual(runner.native_identities.test_id_resolution(excluded | {"discoveredOnlyGroupCount": 2}),
                         ("ambiguous", None))

        def coverage(net8_exclusion, net10_pass):
            return runner.matrix_test_id_coverage({
                ("net8.0", "linux-x64"): {"OnlyWindows": net8_exclusion},
                ("net8.0", "win-x64"): {"OnlyWindows": ("matched", fingerprint)},
                ("net10.0", "linux-x64"): {"OnlyWindows": ("platform-excluded", fingerprint)},
                ("net10.0", "win-x64"): {"OnlyWindows": net10_pass},
            })

        for exclusion, passing in (
            (("platform-excluded", "f" * 64), ("matched", fingerprint)),
            (("not-observed", None), ("matched", fingerprint)),
            (("platform-excluded", fingerprint), ("platform-excluded", fingerprint)),
        ):
            result = coverage(exclusion, passing)
            self.assertEqual(result["consistentPassingTestIdsWithVerifiedExclusions"], 0)
            self.assertNotIn("allApplicableCellsPassed", result["gaps"][0])

    def test_complementary_os_tests_leave_no_cell_without_a_pass(self) -> None:
        coverage = runner.matrix_test_id_coverage({
            (framework, rid): {
                "OnlyLinux": ("matched" if rid.startswith("linux") else "platform-excluded", "a" * 64),
                "OnlyWindows": ("matched" if rid.startswith("win") else "platform-excluded", "b" * 64),
            }
            for framework in runner.native_receipt.FRAMEWORKS for rid in runner.native_receipt.RIDS
        })
        requirements = runner.matrix_requirement_coverage({"platform-behavior": ("OnlyLinux", "OnlyWindows")}, coverage)
        self.assertEqual(requirements["requirementsWithConsistentPassingTestIds"], 0)
        self.assertEqual(requirements["withOnlyVerifiedExclusions"], [{
            "requirementId": "platform-behavior",
            "testIds": ["OnlyLinux", "OnlyWindows"],
            "cellsWithoutPassingTests": [],
        }])

    def test_require_matrix_coverage_rejects_gaps_without_counting_exclusions_as_passes(self) -> None:
        coverage = runner.matrix_test_id_coverage({
            (framework, rid): {
                "OnlyLinux": ("matched" if rid.startswith("linux") else "platform-excluded", "a" * 64),
                "OnlyWindows": ("matched" if rid.startswith("win") else "platform-excluded", "b" * 64),
                "Unresolved": ("ambiguous", None),
            }
            for framework in runner.native_receipt.FRAMEWORKS for rid in runner.native_receipt.RIDS
        })
        passing = {"portable-via-alternatives": ("OnlyLinux", "OnlyWindows")}
        runner.require_matrix_requirement_coverage(runner.matrix_requirement_coverage(passing, coverage))
        with self.assertRaisesRegex(ValueError, "no applicable requirements"):
            runner.require_matrix_requirement_coverage(runner.matrix_requirement_coverage({}, coverage))

        mixed = passing | {"os-specific": ("OnlyLinux",), "unresolved": ("Unresolved",), "unmapped": ()}
        with self.assertRaisesRegex(ValueError, "1 requirements without mappings, 1 with unresolved.*1 with no passing"):
            runner.require_matrix_requirement_coverage(runner.matrix_requirement_coverage(mixed, coverage))

    def test_matrix_command_requires_coverage_after_checking_evidence_and_does_not_write_on_failure(self) -> None:
        output = self.root / "strict-matrix.json"
        arguments = ["verify-observed-matrix", "--cell", "net10.0", "win-x64", str(self.run),
                     "--require-requirement-coverage", "--output", str(output)]
        coverage = runner.matrix_requirement_coverage({"unmapped": ()}, {"gaps": []})
        report = {"requirementCoverage": coverage, "releaseQualified": False}
        with patch.object(runner, "source_inventory", return_value=self.source) as inventory, \
                patch.object(runner, "verify_observed_matrix", return_value=report) as verify, \
                patch("sys.stderr", new_callable=io.StringIO) as errors:
            self.assertEqual(runner.main(arguments), 1)
            self.assertIn("Native requirement coverage is incomplete", errors.getvalue())
            self.assertEqual(inventory.call_count, 2)
            verify.assert_called_once_with([("net10.0", "win-x64", self.run.resolve())], self.source, None)
            self.assertFalse(output.exists())

    def test_embedding_matrix_command_checks_expected_commit_and_source_stability(self) -> None:
        output = self.root / "embedding-matrix.json"
        producer = self.root / "producer-run"
        summary = self.root / "summary.json"
        arguments = ["verify-embedding-matrix", "--cell", "net10.0", "win-x64", str(summary),
                     "--producer-run", str(producer), "--output", str(output), "--commit", self.source["commit"]]
        report = {"scope": "development-native-embedding-matrix", "releaseQualified": False}
        changed = self.source | {"commit": "f" * 40}
        with patch.object(runner, "verify_embedding_matrix", return_value=report) as verify, \
                patch("sys.stderr", new_callable=io.StringIO) as errors, patch("sys.stdout", new_callable=io.StringIO):
            with patch.object(runner, "source_inventory", return_value=changed):
                self.assertEqual(runner.main(arguments), 1)
                self.assertIn("does not match the expected source commit", errors.getvalue())
                verify.assert_not_called()
                self.assertFalse(output.exists())

            with patch.object(runner, "source_inventory", side_effect=[self.source, changed]):
                self.assertEqual(runner.main(arguments), 1)
                self.assertIn("Source inputs changed", errors.getvalue())
                self.assertFalse(output.exists())

            verify.reset_mock()
            with patch.object(runner, "source_inventory", return_value=self.source):
                self.assertEqual(runner.main(arguments), 0)
            verify.assert_called_once_with([("net10.0", "win-x64", summary.resolve())], producer.resolve(), self.source)
            self.assertEqual(json.loads(output.read_bytes()), report)

    def test_candidate_joins_verified_inputs_once_and_writes_only_for_unchanged_source(self) -> None:
        output = self.root / "candidate.json"
        producer = self.root / "producer-run"
        summary = self.root / "embedding-summary.json"
        arguments = ["verify-candidate", "--suite-cell", "net10.0", "win-x64", str(self.run),
                     "--embedding-cell", "net10.0", "win-x64", str(summary),
                     "--producer-run", str(producer), "--output", str(output)]
        sample_cells = [(sample, rid, (self.root / f"{sample}-{rid}").resolve())
                        for sample in ("bridge", "client", "file-server") for rid in sorted(runner.native_receipt.RIDS)]
        for sample, rid, path in sample_cells:
            arguments.extend(("--sample-cell", sample, rid, str(path)))
        suites = {"requirementCoverage": runner.matrix_requirement_coverage({"unmapped": ()}, {"gaps": []})}
        embedding = {"sourceSha256": "c" * 64, "packages": [
            {"id": "XRegistry", "version": "1.2.3", "sha256": "e" * 64},
            {"id": "XRegistry.Client", "version": "1.2.3", "sha256": "d" * 64},
        ]}
        samples = {"scope": "development-native-sample-reports"}
        with patch.object(runner, "verify_observed_matrix", return_value=suites) as verify_suites, \
                patch.object(runner, "verify_embedding_matrix", return_value=embedding) as verify_embedding, \
                patch("verify_native_samples.verify_sample_matrix", return_value=samples) as verify_samples, \
                patch("sys.stderr", new_callable=io.StringIO) as errors, \
                patch("sys.stdout", new_callable=io.StringIO):
            with patch.object(runner, "source_inventory", return_value=self.source):
                self.assertEqual(runner.main([*arguments, "--require-requirement-coverage"]), 1)
                verify_embedding.assert_not_called()
                verify_samples.assert_not_called()
                self.assertFalse(output.exists())

            embedding["packages"][1]["version"] = "1.2.3-dev"
            with patch.object(runner, "source_inventory", return_value=self.source):
                self.assertEqual(runner.main([*arguments, "--expected-package-version", "1.2.3"]), 1)
                self.assertIn("expected release package version", errors.getvalue())
                verify_samples.assert_not_called()
                self.assertFalse(output.exists())
            embedding["packages"][1]["version"] = "1.2.3"

            verify_samples.side_effect = ValueError("sample matrix is incomplete")
            with patch.object(runner, "source_inventory", return_value=self.source):
                self.assertEqual(runner.main(arguments), 1)
                self.assertIn("sample matrix is incomplete", errors.getvalue())
                self.assertFalse(output.exists())
            verify_samples.side_effect = None

            with patch.object(runner, "source_inventory",
                              side_effect=[self.source, self.source | {"sha256": "f" * 64}]):
                self.assertEqual(runner.main(arguments), 1)
                self.assertIn("Source inputs changed", errors.getvalue())
                self.assertFalse(output.exists())

            verify_suites.reset_mock()
            verify_embedding.reset_mock()
            with patch.object(runner, "source_inventory", return_value=self.source):
                self.assertEqual(runner.main([*arguments, "--expected-package-version", "1.2.3"]), 0)
                self.assertEqual(runner.main(arguments), 1)
            self.assertEqual(verify_suites.call_args.args,
                             ([("net10.0", "win-x64", self.run.resolve())], self.source, None))
            self.assertEqual(verify_embedding.call_args.args,
                             ([("net10.0", "win-x64", summary.resolve())], producer.resolve(), self.source))
            self.assertEqual(verify_samples.call_args.args, (sample_cells, self.source))
            report = json.loads(output.read_bytes())
            self.assertEqual(report["suiteMatrix"], suites)
            self.assertEqual(report["embeddingMatrix"], embedding)
            self.assertEqual(report["sampleMatrix"], samples)
            self.assertEqual(report["trackedSourceSha256"], self.source["sha256"])
            self.assertEqual(report["producerSourceManifestSha256"], embedding["sourceSha256"])
            self.assertIs(report["releaseQualified"], False)

    def test_native_matrix_command_rejects_a_different_committed_ledger_before_checking_runs(self) -> None:
        output = self.root / "wrong-ledger-matrix.json"
        arguments = ["verify-observed-matrix", "--cell", "net10.0", "win-x64", str(self.run),
                     "--expected-ledger-sha256", "d" * 64, "--output", str(output)]
        source = self.source | {"files": [{"path": runner.manage.LEDGER.as_posix(), "sha256": "e" * 64}]}
        with patch.object(runner, "source_inventory", return_value=source), \
                patch.object(runner, "verify_observed_matrix") as verify, patch("sys.stderr", new_callable=io.StringIO) as errors:
            self.assertEqual(runner.main(arguments), 1)
            self.assertIn("does not contain the expected requirement ledger", errors.getvalue())
            verify.assert_not_called()
            self.assertFalse(output.exists())

    def test_native_matrix_command_does_not_write_a_report_if_source_changes(self) -> None:
        output = self.root / "matrix.json"
        arguments = ["verify-observed-matrix", "--cell", "net10.0", "win-x64", str(self.run),
                     "--output", str(output)]
        report = {"scope": "development-native-tunit-matrix", "releaseQualified": False}
        with patch.object(runner, "verify_observed_matrix", return_value=report):
            with patch.object(runner, "source_inventory", side_effect=[self.source, self.source | {"commit": "f" * 40}]), \
                    patch("sys.stderr", new_callable=io.StringIO) as errors:
                self.assertEqual(runner.main(arguments), 1)
                self.assertIn("Source inputs changed", errors.getvalue())
                self.assertFalse(output.exists())
            with patch.object(runner, "source_inventory", return_value=self.source), \
                    patch("sys.stdout", new_callable=io.StringIO):
                self.assertEqual(runner.main(arguments), 0)
                self.assertEqual(json.loads(output.read_bytes()), report)

    def test_report_binds_each_inventory_and_records_diagnostic_limits(self) -> None:
        suites = [self.make_suite(project) for project in runner.SUITES[:2]]
        result = self.write_report(suites)
        report_path = self.run / result["file"]
        report = json.loads(report_path.read_bytes())
        self.assertEqual(result["sha256"], hashlib.sha256(report_path.read_bytes()).hexdigest())
        self.assertEqual((result["testIds"], result["withoutObservedGroups"],
                          result["withMultipleObservedGroups"]), (4, 1, 3))
        self.assertEqual(result["truncatedTestIds"], 0)
        self.assertEqual(report["kind"], "development-observed-ledger-method-groups")
        self.assertEqual(report["requirementScope"], "selected-release-sources")
        self.assertEqual(report["selectedRequirements"], 1)
        self.assertEqual(report["supersededRequirementsExcluded"], 0)
        self.assertIs(report["releaseQualified"], False)
        self.assertIs(report["discoveryCompletenessEstablished"], False)
        self.assertIs(report["overloadIdentityAvailable"], False)
        self.assertEqual((report["sourceCommit"], report["sourceSha256"], report["ledgerSha256"]),
                         (self.source["commit"], self.source["sha256"], self.source["files"][0]["sha256"]))
        self.assertEqual(report["scopeSha256"], self.source["files"][1]["sha256"])
        self.assertEqual(report["lockSha256"], self.source["files"][2]["sha256"])
        self.assertEqual(report["selectedProjects"], list(runner.SUITES[:2]))
        self.assertIs(report["allGenericProjectsSelected"], False)
        self.assertEqual(report["excludedProjects"], sorted(runner.EXCLUDED))
        self.assertEqual(report["candidateLimitPerTestId"], native_identities.MAX_CANDIDATES_PER_ID)
        self.assertEqual(report["methodInventories"], [
            {"project": suite["project"], "sha256": suite["methodInventorySha256"],
             "executableSha256": suite["executableSha256"], "managedSha256": suite["managedSha256"],
             "publishLogSha256": suite["publishLogSha256"]}
            for suite in suites
        ])
        mapped = {item["testId"]: item for item in report["testIds"]}
        self.assertEqual(mapped["Parameterized"]["observedGroupCount"], 2)
        self.assertEqual([item["project"] for item in mapped["Parameterized"]["candidateGroups"]],
                         list(runner.SUITES[:2]))
        self.assertEqual(mapped["Missing"]["observedGroupCount"], 0)
        self.assertEqual(report["requirementDiagnostics"], [{
            "requirementId": "requirement", "mappedTestIds": 4,
            "withoutObservedGroups": ["Missing"],
            "ambiguousTestIds": ["Parameterized", "Values.Parameterized", "Fixture.Values.Parameterized"],
            "withoutCheckedSignatures": [],
        }])

    def test_report_distinguishes_missing_unchecked_and_unmapped_requirements(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        self.ledger["requirements"].append(requirement([], "unmapped") | {"source": {"path": "core/spec.md"}})
        contents = native_receipt.encoded(self.ledger)
        self.ledger_path.write_bytes(contents)
        self.source["files"][0]["sha256"] = hashlib.sha256(contents).hexdigest()

        result = self.write_report([suite])
        report = json.loads((self.run / result["file"]).read_bytes())
        self.assertEqual(report["requirementDiagnostics"], [
            {"requirementId": "requirement", "mappedTestIds": 4, "withoutObservedGroups": ["Missing"],
             "ambiguousTestIds": [],
             "withoutCheckedSignatures": ["Parameterized", "Values.Parameterized", "Fixture.Values.Parameterized"]},
            {"requirementId": "unmapped", "mappedTestIds": 0, "withoutObservedGroups": [],
             "ambiguousTestIds": [], "withoutCheckedSignatures": []},
        ])

    def test_selected_successor_replaces_historical_test_ids_in_report(self) -> None:
        self.ledger["requirements"].append(requirement(["NewCase"], "successor") |
            {"source": {"path": "tests/Conformance/Successors/draft/core/spec.md", "sourceId": "draft"}})
        contents = native_receipt.encoded(self.ledger)
        self.ledger_path.write_bytes(contents)
        self.source["files"][0]["sha256"] = hashlib.sha256(contents).hexdigest()
        with patch.object(manage, "successor_sources", return_value=[
            {"path": "core/spec.md", "role": "normative"}
        ]):
            result = self.write_report([self.make_suite(runner.SUITES[0])])
        report = json.loads((self.run / result["file"]).read_bytes())
        self.assertEqual(report["selectedRequirements"], 1)
        self.assertEqual(report["supersededRequirementsExcluded"], 1)
        self.assertEqual([entry["testId"] for entry in report["testIds"]], ["NewCase"])

    def test_selecting_all_generic_projects_does_not_claim_discovery_completeness(self) -> None:
        suites = [self.make_suite(project) for project in runner.SUITES]
        result = self.write_report(suites)
        report = json.loads((self.run / result["file"]).read_bytes())
        self.assertIs(report["allGenericProjectsSelected"], True)
        self.assertIs(report["discoveryCompletenessEstablished"], False)
        self.assertIs(report["releaseQualified"], False)
        self.assertEqual(report["excludedProjects"], sorted(runner.EXCLUDED))

    def test_report_binds_checked_discovery_files_without_claiming_completeness(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        folder = self.run / suite["project"]
        discovery = {"cases": suite["cases"]}
        listing = native_receipt.encoded({"schemaVersion": 1, "tests": [
            {"uid": parameter, "displayName": f"Parameterized({parameter})", "type": {
                "assemblyFullName": suite["project"], "namespace": "Fixture", "typeName": "Values",
                "methodName": "Parameterized", "methodArity": 0, "returnTypeFullName": "System.Void",
                "parameterTypeFullNames": [parameter],
            }} for parameter in ("System.Int32", "System.String")
        ] + [
            {"uid": "proof", "displayName": runner.PROOF_METHOD, "type": {
                "assemblyFullName": suite["project"], "namespace": "XRegistry.Tests",
                "typeName": "NativeExecutionProofTests", "methodName": runner.PROOF_METHOD,
                "methodArity": 0, "returnTypeFullName": "System.Void", "parameterTypeFullNames": [],
            }}
        ]})
        for flavor in ("native", "managed"):
            path = folder / f"{flavor}-discovery.json"
            path.write_bytes(listing)
            discovery[f"{flavor}Sha256"] = hashlib.sha256(path.read_bytes()).hexdigest()
        discovery["identitySha256"] = runner.discovery_identity_digest(runner.read_discovery(path, suite["project"])[0])
        suite["discovery"] = discovery
        path.write_bytes(listing + b"\n")
        with self.assertRaisesRegex(ValueError, "managed-discovery.json changed"):
            self.write_report([suite])
        self.assertFalse((self.run / "observed-test-ids.json").exists())
        path.write_bytes(listing)
        discovery["cases"] += 1
        with self.assertRaisesRegex(ValueError, "discovery summary is invalid"):
            self.write_report([suite])
        self.assertFalse((self.run / "observed-test-ids.json").exists())
        discovery["cases"] -= 1

        mismatched = listing.replace(b'"System.String"', b'"System.Int64"')
        path.write_bytes(mismatched)
        discovery["managedSha256"] = hashlib.sha256(mismatched).hexdigest()
        with self.assertRaisesRegex(ValueError, "checked discovery identities differ"):
            self.write_report([suite])
        self.assertFalse((self.run / "observed-test-ids.json").exists())
        path.write_bytes(listing)
        discovery["managedSha256"] = hashlib.sha256(listing).hexdigest()

        wrong_name = listing.replace(b"Parameterized(System.String)", b"Parameterized(other)")
        for flavor in ("native", "managed"):
            (folder / f"{flavor}-discovery.json").write_bytes(wrong_name)
            discovery[f"{flavor}Sha256"] = hashlib.sha256(wrong_name).hexdigest()
        with self.assertRaisesRegex(ValueError, "does not match the passing TRX cases"):
            self.write_report([suite])
        self.assertFalse((self.run / "observed-test-ids.json").exists())
        for flavor in ("native", "managed"):
            (folder / f"{flavor}-discovery.json").write_bytes(listing)
            discovery[f"{flavor}Sha256"] = hashlib.sha256(listing).hexdigest()
        expected_digest = discovery["identitySha256"]
        discovery["identitySha256"] = "0" * 64
        with self.assertRaisesRegex(ValueError, "retained discovery identity digest does not match"):
            self.write_report([suite])
        discovery["identitySha256"] = expected_digest

        result = self.write_report([suite])
        report = json.loads((self.run / result["file"]).read_bytes())
        self.assertEqual(report["checkedDiscoveries"], [{"project": suite["project"], **discovery}])
        mapped = {item["testId"]: item for item in report["testIds"]}
        self.assertEqual(mapped["Values.Parameterized"]["observedGroupCount"], 1)
        self.assertEqual(mapped["Values.Parameterized"]["candidateGroups"][0]["discoveredSignatures"], 2)
        self.assertNotIn("singleDiscoveredSignatureSha256", mapped["Values.Parameterized"]["candidateGroups"][0])
        self.assertEqual(report["requirementDiagnostics"][0]["ambiguousTestIds"],
                         ["Parameterized", "Values.Parameterized", "Fixture.Values.Parameterized"])
        self.assertEqual(report["requirementDiagnostics"][0]["withoutCheckedSignatures"], [])
        self.assertIs(report["discoveryCompletenessEstablished"], False)
        self.assertIs(report["overloadIdentityAvailable"], False)
        self.assertIs(report["releaseQualified"], False)

        (self.run / result["file"]).unlink()
        single = json.loads(listing)
        single["tests"][1]["type"]["parameterTypeFullNames"] = ["System.Int32"]
        for flavor in ("native", "managed"):
            contents = native_receipt.encoded(single)
            (folder / f"{flavor}-discovery.json").write_bytes(contents)
            discovery[f"{flavor}Sha256"] = hashlib.sha256(contents).hexdigest()
            single["tests"].reverse()
        discovery["identitySha256"] = runner.discovery_identity_digest(
            runner.read_discovery(folder / "native-discovery.json", suite["project"])[0])
        result = self.write_report([suite])
        report = json.loads((self.run / result["file"]).read_bytes())
        mapped = {item["testId"]: item for item in report["testIds"]}
        group = mapped["Values.Parameterized"]["candidateGroups"][0]
        self.assertEqual(group["passedCases"], 2)
        self.assertEqual(group["discoveredSignatures"], 1)
        identity = {
            "project": suite["project"], "className": "Fixture.Values", "methodName": "Parameterized",
            "assemblyFullName": suite["project"], "methodArity": 0,
            "parameterTypeFullNames": ["System.Int32"], "returnTypeFullName": "System.Void",
        }
        self.assertEqual(group["singleDiscoveredSignatureSha256"],
                         hashlib.sha256(native_receipt.encoded(identity)).hexdigest())
        self.assertEqual(report["requirementDiagnostics"][0]["ambiguousTestIds"], [])
        self.assertIs(report["releaseQualified"], False)

    def test_platform_excluded_cases_still_contribute_to_method_id_ambiguity(self) -> None:
        project = runner.SUITES[0]

        def exact_id(parameter):
            identity = {
                "project": project, "className": "Fixture.Values", "methodName": "Parameterized",
                "assemblyFullName": project, "methodArity": 0, "returnTypeFullName": "System.Void",
                "parameterTypeFullNames": [parameter],
            }
            return "signature:" + hashlib.sha256(native_receipt.encoded(identity)).hexdigest()

        applicable, excluded = exact_id("System.Int32"), exact_id("System.Int64")
        self.ledger["requirements"][0]["implementation"]["testIds"] += [applicable, excluded]
        raw_ledger = native_receipt.encoded(self.ledger)
        self.ledger_path.write_bytes(raw_ledger)
        ledger_entry = next(item for item in self.source["files"] if item["path"] == manage.LEDGER.as_posix())
        ledger_entry["sha256"] = hashlib.sha256(raw_ledger).hexdigest()
        with patch.object(runner, "os_cases", side_effect=lambda _, os_name: runner.Counter(
                {("Fixture.Values", "Parameterized", "Parameterized(System.Int64)"): 1,
                 ("Other.Values", "Parameterized", r"Parameterized(\u0001)"): 1}
                if os_name == "linux" else {})):
            suite = self.make_suite(project)
            folder = self.run / project
            tests = [
                {"uid": parameter, "displayName": f"Parameterized({parameter})", "type": {
                    "assemblyFullName": project, "namespace": "Fixture", "typeName": "Values",
                    "methodName": "Parameterized", "methodArity": 0, "returnTypeFullName": "System.Void",
                    "parameterTypeFullNames": [signature],
                }} for parameter, signature in (("System.Int32", "System.Int32"),
                                                ("System.String", "System.Int32"),
                                                ("System.Int64", "System.Int64"))
            ]
            tests.append({"uid": "proof", "displayName": runner.PROOF_METHOD, "type": {
                "assemblyFullName": project, "namespace": "XRegistry.Tests", "typeName": "NativeExecutionProofTests",
                "methodName": runner.PROOF_METHOD, "methodArity": 0, "returnTypeFullName": "System.Void",
                "parameterTypeFullNames": [],
            }})
            tests.append({"uid": "other", "displayName": "Parameterized(\x01)", "type": {
                **tests[0]["type"], "namespace": "Other", "parameterTypeFullNames": ["System.Boolean"],
            }})
            listing = native_receipt.encoded({"schemaVersion": 1, "tests": tests})
            discovery = {"cases": len(tests)}
            for flavor in ("native", "managed"):
                path = folder / f"{flavor}-discovery.json"
                path.write_bytes(listing)
                discovery[f"{flavor}Sha256"] = hashlib.sha256(listing).hexdigest()
            discovery["identitySha256"] = runner.discovery_identity_digest(runner.read_discovery(path, project)[0])
            suite["discovery"] = discovery
            result = self.write_report([suite])

        report = json.loads((self.run / result["file"]).read_bytes())
        mapped = {item["testId"]: item for item in report["testIds"]}
        group, = mapped["Fixture.Values.Parameterized"]["candidateGroups"]
        self.assertEqual(group["passedCases"], 2)
        self.assertEqual(group["discoveredSignatures"], 2)
        self.assertNotIn("singleDiscoveredSignatureSha256", group)
        short = mapped["Values.Parameterized"]
        self.assertEqual(short["observedGroupCount"], 1)
        self.assertEqual(short["discoveredOnlyGroupCount"], 1)
        self.assertEqual([(group["className"], group["passedCases"]) for group in short["candidateGroups"]],
                         [("Fixture.Values", 2), ("Other.Values", 0)])
        self.assertIn("Values.Parameterized", report["requirementDiagnostics"][0]["ambiguousTestIds"])
        self.assertNotIn(applicable, report["requirementDiagnostics"][0]["ambiguousTestIds"])
        self.assertNotIn(applicable, report["requirementDiagnostics"][0]["withoutObservedGroups"])
        self.assertIn(excluded, report["requirementDiagnostics"][0]["withoutObservedGroups"])
        self.assertEqual(mapped[applicable]["candidateGroups"][0]["passedCases"], 2)
        self.assertEqual(mapped[excluded]["candidateGroups"][0]["passedCases"], 0)
        self.assertEqual(runner.native_identities.test_id_resolution(mapped[excluded]),
                         ("platform-excluded", excluded.removeprefix("signature:")))

    def test_report_rejects_replaced_ledger_and_method_inventory(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        original_ledger = self.ledger_path.read_bytes()
        self.ledger_path.write_bytes(b"{}")
        with self.assertRaisesRegex(ValueError, "requirement ledger changed"):
            self.write_report([suite])
        self.assertFalse((self.run / "observed-test-ids.json").exists())
        self.ledger_path.write_bytes(original_ledger)
        inventory = self.run / suite["project"] / "method-inventory.json"
        inventory.write_bytes(b"{}")
        with self.assertRaisesRegex(ValueError, "method inventory changed"):
            self.write_report([suite])
        self.assertFalse((self.run / "observed-test-ids.json").exists())

    def test_report_detects_inventory_replacement_during_and_after_read(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        path = self.run / suite["project"] / "method-inventory.json"
        original = path.read_bytes()
        read = manage.read_json_bytes
        replaced = False

        def replace_during_read(candidate):
            nonlocal replaced
            data = read(candidate)
            if candidate == path and not replaced:
                replaced = True
                path.write_bytes(b"changed")
            return data

        with patch.object(manage, "read_json_bytes", side_effect=replace_during_read):
            with self.assertRaisesRegex(ValueError, "method inventory changed"):
                self.write_report([suite])
        self.assertFalse((self.run / "observed-test-ids.json").exists())
        path.write_bytes(original)
        mapping = native_identities.map_observed_test_ids

        def replace_after_read(ledger, inventories):
            result = mapping(ledger, inventories)
            path.write_bytes(b"changed")
            return result

        with patch.object(native_identities, "map_observed_test_ids", side_effect=replace_after_read):
            with self.assertRaisesRegex(ValueError, "Observed method input .* changed"):
                self.write_report([suite])
        self.assertFalse((self.run / "observed-test-ids.json").exists())

    def test_report_rechecks_native_and_managed_inputs_before_publication(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        for relative in (
            "results/native.trx", "proof.json", "control-results/control.trx", "managed-proof.json"
        ):
            with self.subTest(path=relative):
                path = self.run / suite["project"] / relative
                original = path.read_bytes()
                path.write_bytes(b"changed")
                with self.assertRaisesRegex(ValueError, "Observed method input .* changed"):
                    self.write_report([suite])
                self.assertFalse((self.run / "observed-test-ids.json").exists())
                path.write_bytes(original)

    def test_report_rejects_replaced_native_executable_or_managed_assembly(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        project = suite["project"]
        directory = self.run / project
        for relative in (
            f"native/{project}.exe",
            f"build/bin/{project}/net10.0/{project}.dll",
        ):
            with self.subTest(path=relative):
                path = directory / relative
                original = path.read_bytes()
                path.write_bytes(original + b"changed")
                try:
                    with self.assertRaisesRegex(ValueError, "Observed method input .* changed"):
                        self.write_report([suite])
                    self.assertFalse((self.run / "observed-test-ids.json").exists())
                finally:
                    path.write_bytes(original)
                    (self.run / "observed-test-ids.json").unlink(missing_ok=True)

    def test_report_rejects_invalid_inventory_even_when_its_digest_is_updated(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        path = self.run / suite["project"] / "method-inventory.json"
        inventory = json.loads(path.read_bytes())
        inventory["releaseQualified"] = True
        path.write_bytes(native_receipt.encoded(inventory))
        suite["methodInventorySha256"] = hashlib.sha256(path.read_bytes()).hexdigest()
        with self.assertRaisesRegex(ValueError, "method inventory is invalid"):
            self.write_report([suite])
        self.assertFalse((self.run / "observed-test-ids.json").exists())

    def test_report_requires_retained_trx_to_support_method_inventory_without_discovery(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        path = self.run / suite["project"] / "method-inventory.json"
        inventory = json.loads(path.read_bytes())
        inventory["methodGroups"][0]["methodName"] = "Missing"
        contents = native_receipt.encoded(inventory)
        path.write_bytes(contents)
        suite["methodInventorySha256"] = hashlib.sha256(contents).hexdigest()

        with self.assertRaisesRegex(ValueError, "TRX does not match the observed method inventory"):
            self.write_report([suite])
        self.assertFalse((self.run / "observed-test-ids.json").exists())

    def test_report_rechecks_process_proof_even_when_artifact_digests_agree(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        directory = self.run / suite["project"]
        method_inventory = directory / "method-inventory.json"
        original_inventory = json.loads(method_inventory.read_bytes())
        cases = (
            ("proof.json", "proofSha256", {"runtimeMajor": 8}, "selected .NET runtime"),
            ("proof.json", "proofSha256", {"jitCompiledMethods": 1}, "zero JIT-compiled methods"),
            ("managed-proof.json", "managedProofSha256", {"osArchitecture": "arm64"}, "selected native OS/architecture"),
            ("managed-proof.json", "managedProofSha256", {"jitCompiledMethods": 0}, "positive JIT count"),
        )
        for relative, key, updates, message in cases:
            with self.subTest(relative=relative, updates=updates):
                path = directory / relative
                original = path.read_bytes()
                try:
                    contents = native_receipt.encoded(json.loads(original) | updates)
                    modified = suite | {key: hashlib.sha256(contents).hexdigest()}
                    path.write_bytes(contents)
                    inventory = native_receipt.encoded(original_inventory | {key: modified[key]})
                    method_inventory.write_bytes(inventory)
                    modified["methodInventorySha256"] = hashlib.sha256(inventory).hexdigest()
                    with self.assertRaisesRegex(ValueError, message):
                        self.write_report([modified])
                    self.assertFalse((self.run / "observed-test-ids.json").exists())
                finally:
                    path.write_bytes(original)

    def test_report_requires_the_same_process_proof_case_in_retained_results(self) -> None:
        suite = self.make_suite(runner.SUITES[0], include_proof_case=False)
        with self.assertRaisesRegex(ValueError, "TRX is missing the same-process proof case"):
            self.write_report([suite])
        self.assertFalse((self.run / "observed-test-ids.json").exists())

    def test_report_does_not_replace_an_existing_file(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        path = self.run / "observed-test-ids.json"
        path.write_bytes(b"existing")
        with self.assertRaises(FileExistsError):
            self.write_report([suite])
        self.assertEqual(path.read_bytes(), b"existing")

    def test_report_rejects_replacement_after_publication(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        verify = runner.require_retained_digest

        def replace_report(path, expected, limit, label):
            if label == "Observed test-ID report":
                path.write_bytes(b"changed")
            return verify(path, expected, limit, label)

        with patch.object(runner, "require_retained_digest", side_effect=replace_report):
            with self.assertRaisesRegex(ValueError, "Observed test-ID report changed"):
                self.write_report([suite])
        self.assertEqual((self.run / "observed-test-ids.json").read_bytes(), b"changed")

    def test_report_rechecks_ledger_before_publication(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        mapping = native_identities.map_observed_test_ids

        def replace_ledger(ledger, inventories):
            result = mapping(ledger, inventories)
            self.ledger_path.write_bytes(b"changed")
            return result

        with patch.object(native_identities, "map_observed_test_ids", side_effect=replace_ledger):
            with self.assertRaisesRegex(ValueError, "Requirement ledger changed"):
                self.write_report([suite])
        self.assertFalse((self.run / "observed-test-ids.json").exists())

    def test_report_rejects_source_selection_bytes_that_drifted_after_capture(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        for relative in (manage.SCOPE, manage.LOCK):
            with self.subTest(path=relative):
                path = self.root / relative
                contents = path.read_bytes()
                path.write_bytes(contents + b"\n")
                try:
                    with self.assertRaisesRegex(ValueError, "Specification (scope|lock) changed"):
                        self.write_report([suite])
                    self.assertFalse((self.run / "observed-test-ids.json").exists())
                finally:
                    path.write_bytes(contents)
                    (self.run / "observed-test-ids.json").unlink(missing_ok=True)

    def test_report_rejects_missing_or_inconsistent_suite_selection(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        with self.assertRaisesRegex(ValueError, "distinct classified projects"):
            self.write_report([])
        with self.assertRaisesRegex(ValueError, "distinct classified projects"):
            self.write_report([suite, suite])
        suite["cases"] += 1
        with self.assertRaisesRegex(ValueError, "counts do not match"):
            self.write_report([suite])
        self.assertFalse((self.run / "observed-test-ids.json").exists())

    def test_report_rejects_missing_duplicate_or_invalid_source_inventory_entries(self) -> None:
        suite = self.make_suite(runner.SUITES[0])
        valid = deepcopy(self.source)
        invalid_sources = [
            valid | {"commit": "bad"},
            valid | {"sha256": "bad"},
            valid | {"files": []},
            valid | {"files": [valid["files"][0], valid["files"][0]]},
            valid | {"files": [{"path": manage.LEDGER.as_posix(), "sha256": "bad"}]},
        ]
        for source in invalid_sources:
            with self.subTest(source=source):
                self.source = source
                with self.assertRaisesRegex(ValueError, "source inventory"):
                    self.write_report([suite])
                self.assertFalse((self.run / "observed-test-ids.json").exists())

    def test_main_generates_the_report_only_when_opted_in_and_all_suites_pass(self) -> None:
        project = runner.SUITES[0]
        source = {"commit": "a" * 40, "sha256": "b" * 64, "files": []}
        base_arguments = [
            "--framework", "net10.0", "--rid", "win-x64", "--project", project,
            "--artifacts-root", str(self.root), "--work-root", str(self.root),
        ]
        for enabled, passed in ((False, True), (True, True), (True, False)):
            with self.subTest(enabled=enabled, passed=passed):
                existing = set(self.root.glob("native-suites-*"))
                suite = {"project": project, "outcome": "passed"}
                arguments = base_arguments + (["--report-observed-test-ids"] if enabled else [])
                with patch.object(runner, "native_host", return_value="win-x64"), \
                        patch.object(runner.shutil, "which", return_value="fixture-program"), \
                        patch.object(runner, "validate_suite_inventory"), \
                        patch.object(runner, "source_inventory", return_value=source) as inventory, \
                        patch.object(runner, "execute_suite",
                                     side_effect=[suite if passed else ValueError("suite failed")]), \
                        patch.object(runner, "write_observed_test_id_report",
                                     return_value={"file": "fixture"}) as report, \
                        contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
                    self.assertEqual(runner.main(arguments), 0 if passed else 1)
                created = set(self.root.glob("native-suites-*")) - existing
                self.assertEqual(len(created), 1)
                summary = json.loads((created.pop() / "summary.json").read_bytes())
                should_report = enabled and passed
                self.assertEqual(report.call_count, int(should_report))
                self.assertEqual(inventory.call_count, 3 if should_report else 2)
                self.assertEqual("observedTestIdReport" in summary, should_report)
                self.assertIs(summary["releaseQualified"], False)

    def test_main_keeps_a_failed_source_recheck_in_the_summary(self) -> None:
        project = runner.SUITES[0]
        source = {"commit": "a" * 40, "sha256": "b" * 64, "files": []}
        arguments = [
            "--framework", "net10.0", "--rid", "win-x64", "--project", project,
            "--artifacts-root", str(self.root), "--work-root", str(self.root), "--report-observed-test-ids",
        ]
        with patch.object(runner, "native_host", return_value="win-x64"), \
                patch.object(runner.shutil, "which", return_value="fixture-program"), \
                patch.object(runner, "validate_suite_inventory"), \
                patch.object(runner, "source_inventory", side_effect=[
                    source, source, subprocess.CalledProcessError(1, "git")
                ]), \
                patch.object(runner, "execute_suite", return_value={"project": project, "outcome": "passed"}), \
                patch.object(runner, "write_observed_test_id_report", return_value={"file": "fixture"}), \
                contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(runner.main(arguments), 1)
        summary = json.loads(next(self.root.glob("native-suites-*/summary.json")).read_bytes())
        self.assertEqual(summary["outcome"], "failed")
        self.assertIn("git", summary["identityReportError"])
        self.assertIs(summary["releaseQualified"], False)


if __name__ == "__main__":
    unittest.main()
