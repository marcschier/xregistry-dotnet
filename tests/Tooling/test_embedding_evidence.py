# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

from __future__ import annotations

import copy
import hashlib
import importlib.util
import json
from pathlib import Path, PurePosixPath, PureWindowsPath
import shutil
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest import mock
import zipfile


ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location(
    "embedding_evidence", ROOT / "tests" / "PackageSmoke" / "EmbeddingEvidence.py"
)
assert SPEC is not None and SPEC.loader is not None
tool = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = tool
SPEC.loader.exec_module(tool)
CASES = json.loads((ROOT / "tests" / "PackageSmoke" / "EmbeddingCases.json").read_bytes())


class EmbeddingEvidenceTests(unittest.TestCase):
    def test_root_legal_files_have_stable_checkout_endings_without_changing_captured_license(self) -> None:
        captured = str(Path("tests") / "Conformance" / "Vectors" / "WotResolution" / "LICENSE")
        result = subprocess.run(
            ["git", "check-attr", "-z", "--stdin", "text", "eol"],
            cwd=ROOT, input="\0".join(("LICENSE", "NOTICE", captured)) + "\0",
            capture_output=True, text=True, check=True,
        )
        values = result.stdout.split("\0")
        self.assertEqual(values.pop(), "")
        self.assertEqual(len(values) % 3, 0)
        actual = {}
        for index in range(0, len(values), 3):
            path, attribute, value = values[index:index + 3]
            actual.setdefault(path.replace("\\", "/"), {})[attribute] = value
        self.assertEqual(actual, {
            "LICENSE": {"text": "set", "eol": "lf"},
            "NOTICE": {"text": "set", "eol": "lf"},
            "tests/Conformance/Vectors/WotResolution/LICENSE": {"text": "unset", "eol": "unspecified"},
        })

    def test_native_workflow_uploads_inventory_referenced_evidence(self) -> None:
        workflow = (ROOT / ".github" / "workflows" / "aot.yml").read_text(encoding="utf-8")
        upload = workflow.split("- name: Retain package, source, native and JIT-control evidence", 1)[1]
        upload = upload.split("- name:", 1)[0]
        for path in ("artifacts/embedding/*/*.json", "artifacts/embedding/*/feed/*",
                     "artifacts/embedding/*/fixtures/**", "artifacts/embedding/*/package-assemblies/**",
                     "artifacts/embedding/*/consumer-build/*/bin/**", "artifacts/embedding/*/native/**"):
            with self.subTest(path=path):
                self.assertIn(path, upload)
        self.assertIn("include-hidden-files: true", upload)

    def test_native_workflow_downloads_and_checks_the_same_artifact(self) -> None:
        workflow = (ROOT / ".github" / "workflows" / "aot.yml").read_text(encoding="utf-8")
        upload = workflow.split("- name: Retain package, source, native and JIT-control evidence", 1)[1]
        upload = upload.split("- name:", 1)[0]
        download = workflow.split("- name: Download the retained embedding evidence", 1)[1]
        download = download.split("- name:", 1)[0]
        verify = workflow.split("- name: Verify the downloaded embedding evidence", 1)[1]
        verify = verify.split("- name:", 1)[0]
        self.assertIn("id: embedding-artifact", upload)
        self.assertIn("artifact-ids: ${{ steps.embedding-artifact.outputs.artifact-id }}", download)
        self.assertIn("merge-multiple: true", download)
        self.assertIn("digest-mismatch: error", download)
        self.assertIn("Get-ChildItem -LiteralPath $download -Force", verify)
        self.assertIn("$entries.Count -ne 1 -or -not $entries[0].PSIsContainer", verify)
        self.assertIn("verify-artifact --summary", verify)
        self.assertIn("--framework '${{ matrix.framework }}' --rid '${{ matrix.rid }}'", verify)
        self.assertIn("if ($LASTEXITCODE -ne 0)", verify)
        self.assertIn("inventory-artifact --summary", workflow)
        self.assertLess(workflow.index("- name: Inventory the embedding artifact payload"),
                        workflow.index("- name: Retain package, source, native and JIT-control evidence"))
        self.assertLess(workflow.index("- name: Retain package, source, native and JIT-control evidence"),
                        workflow.index("- name: Download the retained embedding evidence"))
        self.assertLess(workflow.index("- name: Download the retained embedding evidence"),
                        workflow.index("- name: Verify the downloaded embedding evidence"))

    def test_native_workflow_shares_one_feed_and_checks_all_consumer_artifacts(self) -> None:
        workflow = (ROOT / ".github" / "workflows" / "aot.yml").read_text(encoding="utf-8")
        producer = workflow.split("  native-embedding-feed:\n", 1)[1].split("  native-all-package-consumers:\n", 1)[0]
        consumer = workflow.split("  native-all-package-consumers:\n", 1)[1].split("  native-embedding-matrix:\n", 1)[0]
        matrix = workflow.split("  native-embedding-matrix:\n", 1)[1].split("  native-model-consumers:\n", 1)[0]
        self.assertIn("-PackOnly", producer)
        check = "verify-source --commit $env:GITHUB_SHA"
        for job, invocation in ((producer, "-PackOnly"), (consumer, "-PackageSourceRun")):
            self.assertLess(job.index(check), job.index(invocation))
            self.assertLess(job.index(invocation), job.rindex(check))
        self.assertIn("verify-feed --run $stage.FullName --source-commit $env:GITHUB_SHA", producer)
        self.assertIn("artifact-id: ${{ steps.shared-feed.outputs.artifact-id }}", producer)
        self.assertIn("needs: native-embedding-feed", consumer)
        self.assertIn("artifact-ids: ${{ needs.native-embedding-feed.outputs.artifact-id }}", consumer)
        self.assertIn("-PackageSourceRun $feed", consumer)
        self.assertNotIn("-PackOnly", consumer)
        self.assertIn("needs: [native-all-package-consumers, native-embedding-feed]", matrix)
        self.assertIn("artifact-ids: ${{ needs.native-embedding-feed.outputs.artifact-id }}", matrix)
        self.assertIn("pattern: native-all-packages-*", matrix)
        self.assertIn("digest-mismatch: error", matrix)
        self.assertIn("./eng/run_native_suites.py verify-embedding-matrix --producer-run $feed --commit $env:GITHUB_SHA @cells", matrix)

    def test_every_runtime_package_in_the_declared_manifest_is_required(self) -> None:
        declared = json.loads((ROOT / "eng" / "packages.json").read_bytes())
        classified = set(tool.PACKAGE_IDS) | set(tool.NATIVE_AOT_EXCLUDED_PACKAGE_IDS)
        self.assertEqual({package["id"] for package in declared["packages"]}, classified)

    def test_original_fifteen_cases_remain_intact_before_new_runtime_cases(self) -> None:
        self.assertEqual([
            "package-assets-no-opc", "model-path-and-header-codec", "packaged-model-and-validator",
            "anonymous-and-header-identity-denied", "arbitrary-metadata-and-caller-identity",
            "single-dispatch-single-publication", "exact-document-and-upload-ownership",
            "metadata-document-separation", "authenticated-reader-write-denied",
            "unsupported-mutation-before-preparation", "readonly-provider-before-access",
            "direct-operation-caller-stream-ownership", "staged-publication-conflict-and-cancellation",
            "snapshot-lease-lifetimes", "results-outlive-host-and-store"
        ], CASES[:15])
        self.assertEqual(29, len(CASES))
        self.assertEqual([
            "federation-escaped-identities", "publication-channel-retained-replay",
            "wot-retained-view-cloudevent", "rtsp-playback-control-and-interleaved-packet",
            "native-dependencies-no-git-backend",
        ], CASES[-5:])

    def test_runtime_module_snapshot_follows_every_runtime_case(self) -> None:
        consumer = (ROOT / "tests" / "PackageSmoke" / "EmbeddingRuntimeCases.cs").read_text(encoding="utf-8")
        runtime = consumer.split("internal static async Task RunAsync", 1)[1]
        runtime = runtime.split("private static FileStoreLimits", 1)[0]
        cases = [call.split('"', 2)[1] for call in runtime.split("await report.CaseAsync(")[1:]]
        self.assertEqual(CASES[15:], cases)
        self.assertEqual("native-dependencies-no-git-backend", cases[-1])

    def native_report(self) -> dict:
        return {
            "schemaVersion": 2,
            "scope": "development-package-embedding",
            "releaseQualified": False,
            "outcome": "passed",
            "framework": "net8.0",
            "runtimeMajor": 8,
            "os": "win",
            "runtimeIdentifier": "win-x64",
            "dynamicCodeSupported": False,
            "dynamicCodeCompiled": False,
            "jitCompiledMethodsAtStart": 0,
            "jitCompiledMethodsAtEnd": 0,
            "processArchitecture": "X64",
            "osArchitecture": "X64",
            "cases": [{"name": name, "outcome": "passed"} for name in CASES],
            "httpRequests": 18,
            "requests": ["GET /.well-known/xregistry", "GET /registry/.xregistry"] + ["GET /registry/"] * 16,
            "committedBatches": 5,
            "documentBytesVerified": 100,
            "runtimeEvidence": dict(tool.RUNTIME_MEASUREMENTS, federationHttpRequests=10,
                                    federationEscapedHttpRequests=25, sqliteNativeModules=1),
            "runtimeFacts": {"federationEscapedWireVersionXid":
                             "/workspaces/group%3Aone/artifacts/item%40stable/versions/v%3A1",
                             "sqliteModuleSha256": "b" * 64},
            "nativeModules": ["EmbeddingConsumer.exe", "e_sqlite3.dll"],
            "sqliteModules": [{"name": "e_sqlite3.dll", "sha256": "b" * 64}],
            "assemblies": [
                {"name": "XRegistry.Client", "sha256": "a" * 64, "references": ["XRegistry", "System.Runtime"]}
            ],
        }

    def test_exact_native_behavior_report_is_accepted(self) -> None:
        tool.validate_report(self.native_report(), "net8.0", "win-x64", "native")

    def test_startup_only_zero_or_partial_cases_cannot_qualify(self) -> None:
        for cases in ([], self.native_report()["cases"][:-1]):
            report = self.native_report()
            report["cases"] = cases
            with self.subTest(cases=len(cases)), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_case_identity_order_and_outcome_are_enforced(self) -> None:
        for change in ("duplicate", "rename", "reverse", "failed"):
            report = self.native_report()
            if change == "duplicate":
                report["cases"][-1] = report["cases"][0]
            elif change == "rename":
                report["cases"][0]["name"] = "startup-only"
            elif change == "reverse":
                report["cases"].reverse()
            else:
                report["cases"][0]["outcome"] = "failed"
            with self.subTest(change=change), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_each_runtime_feature_and_jit_counter_can_independently_fail_native(self) -> None:
        for field, value in (
            ("dynamicCodeSupported", True), ("dynamicCodeCompiled", True),
            ("jitCompiledMethodsAtStart", 1), ("jitCompiledMethodsAtEnd", 1)
        ):
            report = self.native_report()
            report[field] = value
            with self.subTest(field=field), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_native_report_requires_packet_body_and_publication_evidence(self) -> None:
        for field in ("httpRequests", "committedBatches", "documentBytesVerified"):
            report = self.native_report()
            report[field] = 0
            with self.subTest(field=field), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_native_report_requires_both_distinct_discovery_dispatches(self) -> None:
        for observed, different in (
            ("GET /.well-known/xregistry", "GET /registry/.well-known/xregistry"),
            ("GET /registry/.xregistry", "GET /.xregistry"),
        ):
            report = self.native_report()
            report["requests"][report["requests"].index(observed)] = different
            with self.subTest(observed=observed), self.assertRaisesRegex(tool.EvidenceError, "discovery dispatch"):
                tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_other_framework_architecture_and_release_claims_are_rejected(self) -> None:
        for field, value in (
            ("framework", "net10.0"), ("runtimeIdentifier", "linux-x64"),
            ("processArchitecture", "Arm64"), ("osArchitecture", "Arm64"),
            ("releaseQualified", True), ("scope", "full-conformance")
        ):
            report = self.native_report()
            report[field] = value
            with self.subTest(field=field), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_feature_masked_jit_requires_positive_jit_evidence_and_no_dispatch(self) -> None:
        report = self.native_report()
        report.update(outcome="jit-rejected", cases=[], requests=[], httpRequests=0, committedBatches=0,
                      documentBytesVerified=0, assemblies=[],
                      runtimeEvidence={}, runtimeFacts={}, nativeModules=[], sqliteModules=[],
                      jitCompiledMethodsAtStart=7, jitCompiledMethodsAtEnd=7)
        tool.validate_report(report, "net8.0", "win-x64", "masked-jit")
        for field, value in (("jitCompiledMethodsAtStart", 0), ("httpRequests", 1),
                             ("dynamicCodeSupported", True)):
            altered = copy.deepcopy(report)
            altered[field] = value
            with self.subTest(field=field), self.assertRaises(tool.EvidenceError):
                tool.validate_report(altered, "net8.0", "win-x64", "masked-jit")

    def test_native_report_rejects_forged_numeric_and_structural_types(self) -> None:
        for field in ("httpRequests", "committedBatches", "documentBytesVerified",
                      "jitCompiledMethodsAtStart", "jitCompiledMethodsAtEnd"):
            for value in (True, float(self.native_report()[field]), -1, 1 << 63):
                report = self.native_report()
                report[field] = value
                with self.subTest(field=field, value=value), self.assertRaises(tool.EvidenceError):
                    tool.validate_report(report, "net8.0", "win-x64", "native")
        for value in (True, 2.0, 1):
            report = self.native_report()
            report["schemaVersion"] = value
            with self.subTest(field="schemaVersion", value=value), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")
        for field, expected in tool.RUNTIME_MEASUREMENTS.items():
            report = self.native_report()
            report["runtimeEvidence"][field] = bool(expected) if expected in (0, 1) else float(expected)
            with self.subTest(measurement=field), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")
        for field, value in (("federationHttpRequests", 10.0),
                             ("federationEscapedHttpRequests", 25.0),
                             ("sqliteNativeModules", True)):
            report = self.native_report()
            report["runtimeEvidence"][field] = value
            with self.subTest(measurement=field), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")
        for field in ("requests", "runtimeEvidence", "runtimeFacts", "cases", "nativeModules", "sqliteModules",
                      "assemblies"):
            report = self.native_report()
            report[field] = None
            with self.subTest(field=field), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")
        changes = (
            lambda value: value["requests"].__setitem__(0, None),
            lambda value: value["cases"].__setitem__(0, None),
            lambda value: value["nativeModules"].__setitem__(0, ""),
            lambda value: value["assemblies"][0].update(name=""),
            lambda value: value["assemblies"][0].update(sha256="z" * 64),
            lambda value: value["assemblies"][0].update(references=[None]),
            lambda value: value["runtimeFacts"].update(unexpected=1),
        )
        for index, alter in enumerate(changes):
            report = self.native_report()
            alter(report)
            with self.subTest(change=index), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")
        for framework, rid in (("net9.0", "win-x64"), ("net8.0", "invalid")):
            with self.subTest(framework=framework, rid=rid), self.assertRaises(tool.EvidenceError):
                tool.validate_report(self.native_report(), framework, rid, "native")

    def test_native_report_accepts_inclusive_int64_count_boundaries(self) -> None:
        report = self.native_report()
        limit = (1 << 63) - 1
        report["committedBatches"] = limit
        report["documentBytesVerified"] = limit
        report["runtimeEvidence"]["federationHttpRequests"] = limit
        self.assertTrue(tool.is_nonnegative_int64(0))
        self.assertTrue(tool.is_nonnegative_int64(limit))
        tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_jit_report_requires_integer_zero_counts_and_empty_runtime_facts(self) -> None:
        report = self.native_report()
        report.update(outcome="jit-rejected", cases=[], requests=[], httpRequests=0, committedBatches=0,
                      documentBytesVerified=0, assemblies=[], runtimeEvidence={}, runtimeFacts={}, nativeModules=[],
                      sqliteModules=[],
                      dynamicCodeSupported=True, dynamicCodeCompiled=True,
                      jitCompiledMethodsAtStart=7, jitCompiledMethodsAtEnd=7)
        tool.validate_report(report, "net8.0", "win-x64", "jit")
        for field in ("httpRequests", "committedBatches", "documentBytesVerified"):
            for value in (False, 0.0):
                altered = copy.deepcopy(report)
                altered[field] = value
                with self.subTest(field=field, value=value), self.assertRaises(tool.EvidenceError):
                    tool.validate_report(altered, "net8.0", "win-x64", "jit")
        report["runtimeFacts"]["unexpected"] = "case ran"
        with self.assertRaises(tool.EvidenceError):
            tool.validate_report(report, "net8.0", "win-x64", "jit")

    def test_jit_controls_require_empty_sqlite_module_records(self) -> None:
        report = self.native_report()
        report.update(outcome="jit-rejected", cases=[], requests=[], httpRequests=0, committedBatches=0,
                      documentBytesVerified=0, assemblies=[], runtimeEvidence={}, runtimeFacts={}, nativeModules=[],
                      sqliteModules=[], jitCompiledMethodsAtStart=7, jitCompiledMethodsAtEnd=7)
        for mode, dynamic in (("jit", True), ("masked-jit", False)):
            report["dynamicCodeSupported"] = report["dynamicCodeCompiled"] = dynamic
            with self.subTest(mode=mode):
                tool.validate_report(report, "net8.0", "win-x64", mode)
                altered = copy.deepcopy(report)
                altered["sqliteModules"].append({"name": "e_sqlite3.dll", "sha256": "b" * 64})
                with self.assertRaisesRegex(tool.EvidenceError, "JIT control exercised"):
                    tool.validate_report(altered, "net8.0", "win-x64", mode)

    def test_prohibited_runtime_references_cannot_hide_in_a_native_report(self) -> None:
        for reference in ("Opc.Ua.Core", "Newtonsoft.Json", "dotNetRdf"):
            report = self.native_report()
            report["assemblies"][0]["references"].append(reference)
            with self.subTest(reference=reference), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_native_report_must_inspect_every_inventory_assembly_occurrence(self) -> None:
        report = self.native_report()
        report["runtimeFacts"]["sqliteModuleSha256"] = "b" * 64
        assembly = {"name": "XRegistry.Client", "sha256": "a" * 64}
        manifest = {"schemaVersion": 2, "framework": "net8.0", "runtimeIdentifier": "win-x64",
                    "assemblies": [assembly, dict(assembly)],
                    "nativeAssets": [{"name": "e_sqlite3.dll", "sha256": "b" * 64}]}
        with self.assertRaisesRegex(tool.EvidenceError, "exact packaged runtime assets"):
            tool.validate_report_inventory(report, manifest)
        report["assemblies"].append(copy.deepcopy(report["assemblies"][0]))
        tool.validate_report_inventory(report, manifest)
        report["assemblies"].append(copy.deepcopy(report["assemblies"][0]))
        with self.assertRaisesRegex(tool.EvidenceError, "exact packaged runtime assets"):
            tool.validate_report_inventory(report, manifest)

    def test_native_report_inventory_requires_a_lowercase_sqlite_hash(self) -> None:
        report = self.native_report()
        assembly = {"name": "XRegistry.Client", "sha256": "a" * 64}
        for value in (None, "z" * 64, "A" * 64, "a" * 63):
            with self.subTest(value=value):
                report["runtimeFacts"]["sqliteModuleSha256"] = value
                manifest = {"schemaVersion": 2, "framework": "net8.0", "runtimeIdentifier": "win-x64",
                            "assemblies": [assembly],
                            "nativeAssets": [{"name": "e_sqlite3.dll", "sha256": value}]}
                with self.assertRaisesRegex(tool.EvidenceError, "actually loaded SQLite"):
                    tool.validate_report_inventory(report, manifest)

    def test_native_report_inventory_requires_the_reported_framework_and_rid(self) -> None:
        report = self.native_report()
        report["runtimeFacts"]["sqliteModuleSha256"] = "b" * 64
        manifest = {"schemaVersion": 2, "framework": "net8.0", "runtimeIdentifier": "win-x64",
                    "assemblies": [{"name": "XRegistry.Client", "sha256": "a" * 64}],
                    "nativeAssets": [{"name": "e_sqlite3.dll", "sha256": "b" * 64}]}
        tool.validate_report_inventory(report, manifest)
        for field, value in (("schemaVersion", 1), ("schemaVersion", True),
                             ("framework", "net10.0"), ("runtimeIdentifier", "linux-x64")):
            altered = dict(manifest, **{field: value})
            with self.subTest(field=field, value=value), self.assertRaises(tool.EvidenceError):
                tool.validate_report_inventory(report, altered)

    def test_native_report_inventory_checks_every_loaded_sqlite_hash(self) -> None:
        report = self.native_report()
        report["nativeModules"].append("extra_SQLITE3.dll")
        report["runtimeEvidence"]["sqliteNativeModules"] = 2
        report["sqliteModules"].append({"name": "extra_SQLITE3.dll", "sha256": "c" * 64})
        report["runtimeFacts"]["sqliteModuleSha256"] = "c" * 64
        manifest = {"schemaVersion": 2, "framework": "net8.0", "runtimeIdentifier": "win-x64",
                    "assemblies": [{"name": "XRegistry.Client", "sha256": "a" * 64}],
                    "nativeAssets": [{"name": "e_sqlite3.dll", "sha256": "b" * 64},
                                     {"name": "extra_sqlite3.dll", "sha256": "c" * 64}]}
        tool.validate_report(report, "net8.0", "win-x64", "native")
        tool.validate_report_inventory(report, manifest)
        for index in (0, 1):
            altered = copy.deepcopy(report)
            altered["sqliteModules"][index]["sha256"] = "d" * 64
            if index == 1:
                altered["runtimeFacts"]["sqliteModuleSha256"] = "d" * 64
            with self.subTest(module=index):
                tool.validate_report(altered, "net8.0", "win-x64", "native")
                with self.assertRaisesRegex(tool.EvidenceError, "actually loaded SQLite"):
                    tool.validate_report_inventory(altered, manifest)

    def test_native_consumer_checks_inventory_target_before_opening_assets(self) -> None:
        consumer = (ROOT / "tests" / "PackageSmoke" / "EmbeddingReport.cs").read_text(encoding="utf-8")
        inspect = consumer.split("internal void InspectAssemblies", 1)[1]
        framework = inspect.index('GetProperty("framework").GetString() == Framework')
        rid = inspect.index('GetProperty("runtimeIdentifier").GetString() == runtimeIdentifier')
        assets = inspect.index('GetProperty("assemblies").EnumerateArray()')
        self.assertLess(framework, assets)
        self.assertLess(rid, assets)

    def test_native_report_command_requires_an_inventory(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "report.json"
            path.write_text(json.dumps(self.native_report()), encoding="utf-8")
            arguments = ["embedding-evidence", "report", "--input", str(path),
                         "--framework", "net8.0", "--rid", "win-x64", "--mode", "native"]
            with mock.patch.object(sys, "argv", arguments):
                with self.assertRaisesRegex(tool.EvidenceError, "requires a package inventory"):
                    tool.main()

    def test_references_alone_cannot_substitute_for_each_new_runtime_operation(self) -> None:
        for field in tool.RUNTIME_MEASUREMENTS:
            report = self.native_report()
            del report["runtimeEvidence"][field]
            with self.subTest(field=field), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_native_git_backends_and_missing_sqlite_execution_are_rejected(self) -> None:
        for module in ("libgit2.dll", "git2.dll", "git.exe"):
            report = self.native_report()
            report["nativeModules"].append(module)
            with self.subTest(module=module), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")
        report = self.native_report()
        report["runtimeEvidence"]["sqliteNativeModules"] = 0
        with self.assertRaises(tool.EvidenceError):
            tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_native_report_reconciles_sqlite_counts_with_ascii_module_names(self) -> None:
        cases = (
            (["EmbeddingConsumer.exe"], 1),
            (["EmbeddingConsumer.exe", "e_sqlite3.dll"], 2),
            (["EmbeddingConsumer.exe", "e_sqlite3.dll", "libSQLITE3.so"], 1),
            (["EmbeddingConsumer.exe", "e_sqlite3_\u00e9.dll"], 2),
        )
        for modules, count in cases:
            report = self.native_report()
            report["nativeModules"] = modules
            report["runtimeEvidence"]["sqliteNativeModules"] = count
            report["sqliteModules"] = [{"name": name, "sha256": "b" * 64}
                                       for name in modules if tool.ASCII_SQLITE.search(name) is not None]
            with self.subTest(modules=modules, count=count), \
                    self.assertRaisesRegex(tool.EvidenceError, "SQLite module count"):
                tool.validate_report(report, "net8.0", "win-x64", "native")
        for modules, count in (
            (["EmbeddingConsumer.exe", "e_SQLite3.dll"], 1),
            (["EmbeddingConsumer.exe", "e_sqlite3.dll", "libSQLITE3.so"], 2),
            (["EmbeddingConsumer.exe", "e_sqlite3_\u00e9.dll"], 1),
        ):
            report = self.native_report()
            report["nativeModules"] = modules
            report["runtimeEvidence"]["sqliteNativeModules"] = count
            report["sqliteModules"] = [{"name": name, "sha256": "b" * 64}
                                       for name in modules if tool.ASCII_SQLITE.search(name) is not None]
            with self.subTest(modules=modules, count=count):
                tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_native_report_preserves_uncertain_non_ascii_module_classification(self) -> None:
        report = self.native_report()
        report["nativeModules"] = ["EmbeddingConsumer.exe", "e_\u017fqlite3.dll"]
        report["runtimeEvidence"]["sqliteNativeModules"] = 1
        report["sqliteModules"] = [{"name": "e_\u017fqlite3.dll", "sha256": "b" * 64}]
        tool.validate_report(report, "net8.0", "win-x64", "native")
        report["runtimeEvidence"]["sqliteNativeModules"] = 2
        with self.assertRaisesRegex(tool.EvidenceError, "SQLite module count"):
            tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_native_report_sqlite_records_match_observed_occurrences_and_order(self) -> None:
        report = self.native_report()
        report["nativeModules"].extend(["unrelated.dll", "libSQLITE3.so"])
        report["runtimeEvidence"]["sqliteNativeModules"] = 2
        report["sqliteModules"].append({"name": "libSQLITE3.so", "sha256": "b" * 64})
        tool.validate_report(report, "net8.0", "win-x64", "native")
        changes = (
            lambda value: value["sqliteModules"].pop(),
            lambda value: value["sqliteModules"][1].update(name="other_sqlite.dll"),
            lambda value: value["sqliteModules"].reverse(),
            lambda value: value["sqliteModules"][0].update(sha256="Z" * 64),
            lambda value: value["runtimeFacts"].update(sqliteModuleSha256="a" * 64),
        )
        for index, alter in enumerate(changes):
            altered = copy.deepcopy(report)
            alter(altered)
            with self.subTest(change=index), self.assertRaises(tool.EvidenceError):
                tool.validate_report(altered, "net8.0", "win-x64", "native")
        duplicate = self.native_report()
        duplicate["nativeModules"].append("e_sqlite3.dll")
        duplicate["runtimeEvidence"]["sqliteNativeModules"] = 2
        duplicate["sqliteModules"].append(dict(duplicate["sqliteModules"][0]))
        tool.validate_report(duplicate, "net8.0", "win-x64", "native")
        duplicate["nativeModules"].pop()
        with self.assertRaises(tool.EvidenceError):
            tool.validate_report(duplicate, "net8.0", "win-x64", "native")

    def test_native_report_rejects_malformed_sqlite_module_records(self) -> None:
        for records in (
            [],
            [{}],
            [{"name": "", "sha256": "b" * 64}],
            [{"name": "e_sqlite3.dll", "sha256": "B" * 64}],
            [{"name": "e_sqlite3.dll", "sha256": "b" * 64, "extra": True}],
        ):
            report = self.native_report()
            report["sqliteModules"] = records
            with self.subTest(records=records), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_escaped_identity_case_must_preserve_wire_metadata_and_cover_each_form(self) -> None:
        report = self.native_report()
        report["runtimeFacts"]["federationEscapedWireVersionXid"] = "/workspaces/group:one/artifacts/item@stable/versions/v:1"
        with self.assertRaises(tool.EvidenceError):
            tool.validate_report(report, "net8.0", "win-x64", "native")
        for name in ("federationEscapedMetadataForms", "federationEscapedDocumentForms", "federationEscapedInvalidTargets"):
            report = self.native_report()
            report["runtimeEvidence"][name] -= 1
            with self.subTest(name=name), self.assertRaises(tool.EvidenceError):
                tool.validate_report(report, "net8.0", "win-x64", "native")

    def test_frozen_fixture_inputs_are_copied_and_independently_hashed(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            destination = Path(directory) / "fixtures"
            result = tool.stage_fixtures(ROOT, destination)
            self.assertEqual(2, result["schemaVersion"])
            self.assertEqual("fixtures", result["root"])
            self.assertEqual(163, len(result["files"]))
            self.assertTrue({"mapping/.gitattributes", "oci/.gitattributes"}.issubset(
                {item["path"] for item in result["files"]}))
            tool.validate_retained_fixtures(result, destination.parent)
            for item in result["files"]:
                self.assertNotIn("\\", item["path"])
                self.assertEqual(item["sha256"], tool.sha256(destination / item["path"]))
            expected = json.loads((destination / "oci" / "expected.json").read_bytes())
            self.assertEqual(99, expected["roots"]["offline"]["objects"])
            self.assertEqual(98, expected["roots"]["linked"]["objects"])
            for reference, digest in (
                ("offline", "e614a981e2c52d9e4cb40b7765ee5c59333b3efa34094911dd08ec0bf76aa118"),
                ("linked", "dde0a57e2af30a9cb7d068e0053b7f7ac4f713b1cc98772a5dbcc5e704a13eb4"),
            ):
                self.assertEqual("sha256:" + digest, expected["roots"][reference]["digest"])
                layout = destination / "oci" / "layout"
                self.assertEqual(digest, tool.sha256(layout / "blobs" / "sha256" / digest))

    def test_retained_fixtures_can_be_verified_after_artifact_relocation(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "source"
            root.mkdir()
            self.create_fixture_inventory(root)
            produced = root / "produced"
            result = tool.stage_fixtures(root, produced / "fixtures", produced)
            downloaded = Path(directory) / "downloaded"
            downloaded.mkdir()
            shutil.copytree(produced / "fixtures", downloaded / "fixtures")
            tool.validate_retained_fixtures(result, downloaded)
            inventory = downloaded / "fixture-inventory.json"
            inventory.write_text(json.dumps(result), encoding="utf-8")
            arguments = ["embedding-evidence", "verify-fixtures", "--inventory", str(inventory)]
            with mock.patch.object(sys, "argv", arguments), mock.patch("builtins.print"):
                tool.main()
                (downloaded / "fixtures" / "single.bin").write_bytes(b"changed")
                with self.assertRaisesRegex(tool.EvidenceError, "fixture has changed"):
                    tool.main()

    def test_retained_fixtures_reject_missing_changed_and_unlisted_files(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_fixture_inventory(root)
            result = tool.stage_fixtures(root, root / "fixtures")
            target = root / "fixtures" / "single.bin"
            original = target.read_bytes()
            target.write_bytes(b"other bytes!")
            with self.assertRaisesRegex(tool.EvidenceError, "fixture has changed"):
                tool.validate_retained_fixtures(result, root)
            target.write_bytes(original)
            target.unlink()
            with self.assertRaisesRegex(tool.EvidenceError, "fixture is missing"):
                tool.validate_retained_fixtures(result, root)
            target.write_bytes(original)
            extra = root / "fixtures" / "unlisted.bin"
            extra.write_bytes(b"unexpected")
            with self.assertRaisesRegex(tool.EvidenceError, "do not match their inventory"):
                tool.validate_retained_fixtures(result, root)

    def test_retained_fixture_inventory_rejects_bad_metadata_and_paths(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            self.create_fixture_inventory(root)
            result = tool.stage_fixtures(root, root / "fixtures")
            cases = (
                ("schema", lambda item: item.update(schemaVersion=True)),
                ("root", lambda item: item.update(root="../outside")),
                ("file list", lambda item: item.update(files={})),
                ("duplicate", lambda item: item["files"].append(dict(item["files"][0]))),
                ("path", lambda item: item["files"][0].update(path="../outside")),
                ("windows path", lambda item: item["files"][0].update(path="C:\\outside")),
                ("non-string path", lambda item: item["files"][0].update(path=None)),
                ("boolean size", lambda item: item["files"][0].update(bytes=True)),
                ("invalid hash", lambda item: item["files"][0].update(sha256="A" * 64)),
            )
            for name, alter in cases:
                altered = copy.deepcopy(result)
                alter(altered)
                with self.subTest(case=name), self.assertRaises(tool.EvidenceError):
                    tool.validate_retained_fixtures(altered, root)
            linked = root / "fixtures" / "single.bin"
            with mock.patch.object(Path, "is_symlink", lambda path: path == linked):
                with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                    tool.validate_retained_fixtures(result, root)

    def test_gate_checks_retained_fixtures_after_consumers_before_success(self) -> None:
        gate = (ROOT / "eng" / "test-embedding-packages.ps1").read_text(encoding="utf-8")
        consumers = gate.index("foreach ($tfm in $Framework)")
        verification = gate.index("verify-fixtures --inventory", consumers)
        final_snapshot = gate.index("'source-after-execution.json'", verification)
        success = gate.index("$summary.outcome = 'passed'", final_snapshot)
        self.assertLess(consumers, verification)
        self.assertLess(verification, final_snapshot)
        self.assertLess(final_snapshot, success)

    def test_gate_serializes_retained_binary_paths_relative_to_the_summary(self) -> None:
        gate = (ROOT / "eng" / "test-embedding-packages.ps1").read_text(encoding="utf-8")
        summary = gate.split("$summary = [ordered]@{", 1)[1].split("}", 1)[0]
        self.assertIn("schemaVersion = 2", summary)
        self.assertIn("nativeBinary = ([IO.Path]::GetRelativePath($run, $executable)).Replace('\\', '/')", gate)
        self.assertIn(
            "managedControlBinary = ([IO.Path]::GetRelativePath($run, $managedAssembly)).Replace('\\', '/')",
            gate,
        )

    def test_changed_fixture_pin_is_not_silently_regenerated(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            manifest = root / "tests" / "PackageSmoke" / "EmbeddingFixtureInputs.json"
            manifest.parent.mkdir(parents=True)
            fixture = root / "independent"
            fixture.mkdir()
            (fixture / "bytes.bin").write_bytes(b"changed bytes")
            manifest.write_text(json.dumps({"schemaVersion": 1, "directories": [{
                "name": "mapping", "source": "independent", "files": 1, "bytes": 13, "treeSha256": "0" * 64
            }], "files": []}), encoding="utf-8")
            with self.assertRaisesRegex(tool.EvidenceError, "Independent frozen fixture bytes changed"):
                tool.stage_fixtures(root, root / "copied")
            self.assertFalse((root / "copied").exists())

    @staticmethod
    def create_fixture_inventory(root: Path) -> tuple[Path, dict]:
        tree = root / "independent" / "tree"
        tree.mkdir(parents=True)
        (tree / "data.bin").write_bytes(b"tree bytes")
        single = root / "independent" / "single.bin"
        single.write_bytes(b"single bytes")
        entries = [{"path": "data.bin", "bytes": 10, "sha256": hashlib.sha256(b"tree bytes").hexdigest()}]
        tree_hash = hashlib.sha256(json.dumps(entries, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
        specification = {
            "schemaVersion": 1,
            "directories": [{"name": "mapping", "source": "independent\\tree", "files": 1,
                             "bytes": 10, "treeSha256": tree_hash}],
            "files": [{"name": "single.bin", "source": "independent/single.bin", "bytes": 12,
                       "sha256": hashlib.sha256(b"single bytes").hexdigest()}],
        }
        manifest = root / "tests" / "PackageSmoke" / "EmbeddingFixtureInputs.json"
        manifest.parent.mkdir(parents=True, exist_ok=True)
        manifest.write_text(json.dumps(specification), encoding="utf-8")
        return manifest, specification

    def test_fixture_sources_are_contained_staged_and_fingerprinted(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            self.create_fixture_inventory(root)
            before = tool.source_manifest(root)
            entries = {item["path"]: item["sha256"] for item in before["files"]}
            self.assertEqual(entries["independent/tree/data.bin"], hashlib.sha256(b"tree bytes").hexdigest())
            self.assertEqual(entries["independent/single.bin"], hashlib.sha256(b"single bytes").hexdigest())
            destination = root / "copied"
            staged = tool.stage_fixtures(root, destination)
            self.assertEqual((destination / "mapping" / "data.bin").read_bytes(), b"tree bytes")
            self.assertEqual((destination / "single.bin").read_bytes(), b"single bytes")
            self.assertEqual(len(staged["files"]), 2)
            (root / "independent" / "single.bin").write_bytes(b"changed")
            self.assertNotEqual(before["sha256"], tool.source_manifest(root)["sha256"])

    def test_fixture_source_paths_cannot_escape_or_use_nonportable_components(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            outer = Path(directory)
            root = outer / "workspace"
            root.mkdir()
            self.create_source_fixture(root)
            manifest, specification = self.create_fixture_inventory(root)
            outside = outer / "outside.bin"
            outside.write_bytes(b"outside")
            for kind in ("directories", "files"):
                for value in ("../outside.bin", "..\\outside.bin", "/outside.bin", "\\\\server\\share",
                              "C:\\outside.bin", "D:outside.bin", "independent\\..\\outside.bin",
                              "independent//single.bin", "independent/CON", "independent/bad:name"):
                    altered = copy.deepcopy(specification)
                    altered[kind][0]["source"] = value
                    manifest.write_text(json.dumps(altered), encoding="utf-8")
                    with self.subTest(kind=kind, source=value):
                        with mock.patch.object(tool.shutil, "copyfile", wraps=tool.shutil.copyfile) as copyfile:
                            with self.assertRaisesRegex(tool.EvidenceError, "fixture source path is unsafe"):
                                tool.stage_fixtures(root, root / "copied")
                            with self.assertRaisesRegex(tool.EvidenceError, "fixture source path is unsafe"):
                                tool.source_manifest(root)
                            copyfile.assert_not_called()
                        self.assertFalse((root / "copied").exists())
                        self.assertEqual(outside.read_bytes(), b"outside")

    def test_fixture_destination_names_cannot_escape_or_collide(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            outer = Path(directory)
            root = outer / "workspace"
            root.mkdir()
            self.create_source_fixture(root)
            manifest, specification = self.create_fixture_inventory(root)
            outside = outer / "outside.bin"
            outside.write_bytes(b"outside")
            for kind in ("directories", "files"):
                collision = "SINGLE.BIN" if kind == "directories" else "MAPPING"
                for value in ("", ".", "..", "../outside.bin", "..\\outside.bin", "/outside.bin",
                              "C:\\outside.bin", "NUL", "bad:name", "name.", "name ", "bad\x00name",
                              collision):
                    altered = copy.deepcopy(specification)
                    altered[kind][0]["name"] = value
                    manifest.write_text(json.dumps(altered), encoding="utf-8")
                    with self.subTest(kind=kind, name=value):
                        with self.assertRaises(tool.EvidenceError):
                            tool.stage_fixtures(root, root / "copied")
                        with self.assertRaises(tool.EvidenceError):
                            tool.source_manifest(root)
                        self.assertFalse((root / "copied").exists())
                        self.assertEqual(outside.read_bytes(), b"outside")

    def test_fixture_path_component_portability_boundaries(self) -> None:
        self.assertTrue(tool.safe_component("a" * 255))
        self.assertFalse(tool.safe_component("a" * 256))
        for value in ("CON.txt", "conin$", "COM\u00b9", "lpt\u00b3.log", "AUX", "bad\x1fname"):
            with self.subTest(value=value):
                self.assertFalse(tool.safe_component(value))
        for value in ("config", "COM10", "report.v1", "fixture name"):
            with self.subTest(value=value):
                self.assertTrue(tool.safe_component(value))

    def test_fixture_inputs_reject_linked_manifests_roots_ancestors_and_descendants(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            manifest, _ = self.create_fixture_inventory(root)
            nested = root / "independent" / "tree" / "nested"
            nested.mkdir()
            (nested / "data.bin").write_bytes(b"must not be read")
            linked_paths = (manifest, root / "independent", root / "independent" / "tree", nested,
                            root / "independent" / "single.bin")
            for attribute in ("is_symlink", "is_junction"):
                for linked in linked_paths:
                    with self.subTest(attribute=attribute, linked=linked):
                        with mock.patch.object(Path, attribute, lambda path: path == linked, create=True):
                            with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                                tool.stage_fixtures(root, root / "copied")
                            with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                                tool.source_manifest(root)
                        self.assertFalse((root / "copied").exists())

    def test_fixture_source_symlink_to_outside_repository_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            outer = Path(directory)
            root = outer / "workspace"
            root.mkdir()
            self.create_source_fixture(root)
            manifest, specification = self.create_fixture_inventory(root)
            outside = outer / "outside.bin"
            outside.write_bytes(b"outside")
            link = root / "external.bin"
            try:
                link.symlink_to(outside)
            except (OSError, NotImplementedError) as error:
                self.skipTest(f"Creating a symbolic link is unavailable: {error}")
            specification["files"][0]["source"] = "external.bin"
            manifest.write_text(json.dumps(specification), encoding="utf-8")
            with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                tool.stage_fixtures(root, root / "copied")
            with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                tool.source_manifest(root)
            self.assertFalse((root / "copied").exists())
            self.assertEqual(outside.read_bytes(), b"outside")

    def test_fixture_source_reparse_tags_are_rejected_without_junction_api(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            self.create_fixture_inventory(root)
            linked = root / "independent"
            original_lstat = Path.lstat
            for tag in tool.LINK_REPARSE_TAGS:
                def lstat(path: Path):
                    result = original_lstat(path)
                    if path == linked:
                        return SimpleNamespace(st_mode=result.st_mode, st_reparse_tag=tag)
                    return result

                with self.subTest(tag=tag):
                    with mock.patch.object(Path, "is_junction", None, create=True), mock.patch.object(Path, "lstat", lstat):
                        with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                            tool.stage_fixtures(root, root / "copied")
                        with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                            tool.source_manifest(root)
                    self.assertFalse((root / "copied").exists())

    def test_fingerprint_fixed_paths_reject_links_and_junctions(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            linked_paths = (root / "src", root / "src" / "XRegistry", root / "LICENSE",
                            root / "eng" / "packages.json", root / "tests" / "PackageSmoke")
            for attribute in ("is_symlink", "is_junction"):
                for linked in linked_paths:
                    with self.subTest(attribute=attribute, linked=linked):
                        with mock.patch.object(Path, attribute, lambda path: path == linked, create=True):
                            with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                                tool.source_manifest(root)

    def test_fingerprint_rechecks_each_input_before_hashing(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            linked = root / "src" / "XRegistry" / "Source.cs"
            original_sha256 = tool.sha256
            switched = False

            def is_symlink(path: Path) -> bool:
                return switched and path == linked

            def sha256(path: Path) -> str:
                nonlocal switched
                self.assertNotEqual(path, linked, "The newly linked input must not be read.")
                switched = True
                return original_sha256(path)

            with mock.patch.object(Path, "is_symlink", is_symlink), mock.patch.object(tool, "sha256", sha256):
                with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                    tool.source_manifest(root)

    def test_fingerprint_rejects_a_missing_runtime_source_directory(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            source = root / "src" / "XRegistry"
            (source / "Source.cs").unlink()
            source.rmdir()
            with self.assertRaisesRegex(tool.EvidenceError, "Input directory is missing"):
                tool.source_manifest(root)

    def test_fixture_inventory_rejects_bad_metadata_and_missing_sources_before_writing(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            manifest, specification = self.create_fixture_inventory(root)
            cases = (
                ("schema", lambda item: item.update(schemaVersion=True)),
                ("directory list", lambda item: item.update(directories={})),
                ("missing source", lambda item: item["files"][0].update(source="independent/missing.bin")),
                ("wrong source type", lambda item: item["directories"][0].update(source="independent/single.bin")),
                ("negative size", lambda item: item["files"][0].update(bytes=-1)),
                ("boolean size", lambda item: item["files"][0].update(bytes=True)),
                ("short hash", lambda item: item["files"][0].update(sha256="0" * 63)),
                ("uppercase hash", lambda item: item["files"][0].update(sha256="A" * 64)),
                ("boolean count", lambda item: item["directories"][0].update(files=True)),
            )
            for name, alter in cases:
                altered = copy.deepcopy(specification)
                alter(altered)
                manifest.write_text(json.dumps(altered), encoding="utf-8")
                with self.subTest(case=name):
                    with self.assertRaises(tool.EvidenceError):
                        tool.stage_fixtures(root, root / "copied")
                    with self.assertRaises(tool.EvidenceError):
                        tool.source_manifest(root)
                    self.assertFalse((root / "copied").exists())
            manifest.write_text(
                '{"schemaVersion":1,"schemaVersion":1,"directories":[],"files":[]}', encoding="utf-8"
            )
            with self.assertRaisesRegex(tool.EvidenceError, "duplicate keys"):
                tool.stage_fixtures(root, root / "copied")
            with self.assertRaisesRegex(tool.EvidenceError, "duplicate keys"):
                tool.source_manifest(root)
            self.assertFalse((root / "copied").exists())

    def test_missing_fixture_inventory_cannot_produce_a_fingerprint_or_staged_files(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            (root / "tests" / "PackageSmoke" / "EmbeddingFixtureInputs.json").unlink()
            with self.assertRaisesRegex(tool.EvidenceError, "fixture inventory is missing"):
                tool.source_manifest(root)
            with self.assertRaisesRegex(tool.EvidenceError, "fixture inventory is missing"):
                tool.stage_fixtures(root, root / "copied")
            self.assertFalse((root / "copied").exists())

    def test_all_fixture_pins_are_checked_before_destination_creation(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            manifest, specification = self.create_fixture_inventory(root)
            specification["files"][0]["sha256"] = "0" * 64
            manifest.write_text(json.dumps(specification), encoding="utf-8")
            with mock.patch.object(tool.shutil, "copyfile", wraps=tool.shutil.copyfile) as copyfile:
                with self.assertRaisesRegex(tool.EvidenceError, "independently pinned fixture input changed"):
                    tool.stage_fixtures(root, root / "copied")
                copyfile.assert_not_called()
            self.assertFalse((root / "copied").exists())

    def test_consumer_assets_require_exact_packages_without_source_projects(self) -> None:
        versions = {name: "0.1.0-fixture" for name in tool.PACKAGE_IDS}
        assets = {"libraries": {f"{name}/0.1.0-fixture": {"type": "package"} for name in versions}}
        tool.validate_assets(assets, versions)
        for additional in ({"Opc.Ua.Core/1.0": {"type": "package"}},
                           {"Local.Application/1.0": {"type": "project"}},
                           {"TUnit/1.0": {"type": "package"}},
                           {"Newtonsoft.Json/13.0.4": {"type": "package"}},
                           {"dotNetRdf.Core/3.5.2": {"type": "package"}}):
            altered = copy.deepcopy(assets)
            altered["libraries"].update(additional)
            with self.subTest(additional=additional), self.assertRaises(tool.EvidenceError):
                tool.validate_assets(altered, versions)
        altered = copy.deepcopy(assets)
        del altered["libraries"]["XRegistry.Client/0.1.0-fixture"]
        with self.assertRaises(tool.EvidenceError):
            tool.validate_assets(altered, versions)

    def package_fixture(self, root: Path, framework: str = "net8.0") -> tuple[Path, Path, Path, Path]:
        feed, cache = root / "feed", root / "cache"
        feed.mkdir()
        cache.mkdir()
        versions = {name: "1.0.0-fixture" for name in tool.PACKAGE_IDS}
        target_name = f"{framework}/win-x64"
        assets = {"libraries": {}, "targets": {target_name: {}}}
        for name, version in versions.items():
            identity = f"{name}/{version}"
            asset = f"lib/{framework}/{name}.dll"
            package_path = f"{name.lower()}/{version}"
            content = ("independent-fixture:" + name).encode()
            assets["libraries"][identity] = {"type": "package", "path": package_path}
            assets["targets"][target_name][identity] = {"runtime": {asset: {}}}
            target = cache / package_path / asset
            target.parent.mkdir(parents=True)
            target.write_bytes(content)
            with zipfile.ZipFile(feed / f"{name}.{version}.nupkg", "w") as package:
                package.writestr(asset, content)
                package.writestr(f"{name}.nuspec",
                    f"<package><metadata><id>{name}</id><version>{version}</version>"
                    f'<repository url="{tool.package_build.REPOSITORY_URL}" commit="{"a" * 40}"/>'
                    "</metadata></package>")
        assets_path, versions_path = root / "assets.json", root / "versions.json"
        assets_path.write_text(json.dumps(assets), encoding="utf-8")
        versions_path.write_text(json.dumps(versions), encoding="utf-8")
        return assets_path, versions_path, feed, cache

    def add_package_asset(self, assets_path: Path, feed: Path, cache: Path, asset: str,
                          content: bytes, section: str, properties: dict | None = None,
                          target_name: str = "net8.0/win-x64") -> None:
        identity = "XRegistry/1.0.0-fixture"
        assets = json.loads(assets_path.read_bytes())
        target = assets["targets"][target_name][identity]
        target.setdefault(section, {})[asset] = properties or {}
        assets_path.write_text(json.dumps(assets), encoding="utf-8")
        restored = cache / "xregistry" / "1.0.0-fixture" / asset
        restored.parent.mkdir(parents=True, exist_ok=True)
        restored.write_bytes(content)
        with zipfile.ZipFile(feed / "XRegistry.1.0.0-fixture.nupkg", "a") as package:
            package.writestr(asset, content)

    def test_staged_shared_feed_checks_source_and_bytes_before_copying(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            producer, consumer = root / "producer", root / "consumer"
            producer.mkdir()
            consumer.mkdir()
            (consumer / "feed").mkdir()
            _, _, feed, _ = self.package_fixture(producer)
            (feed / "XRegistry.1.0.0-fixture.snupkg").write_bytes(b"symbol companion")

            def source_manifest(value):
                entries = [{"path": "src/XRegistry.cs", "sha256": value * 64}]
                digest = hashlib.sha256(json.dumps(entries, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
                return {"schemaVersion": 2, "sha256": digest, "files": entries}

            snapshot = source_manifest("a")
            for name in ("source-before.json", "source-after-pack.json"):
                tool.write_json(producer / name, snapshot)
            tool.write_json(producer / "feed-hashes.json", tool.pack_feed_hashes(producer))
            self.assertEqual(tool.checked_pack_feed(producer, source_commit="a" * 40)[0], snapshot)
            with self.assertRaisesRegex(tool.EvidenceError, "source provenance does not match"):
                tool.checked_pack_feed(producer, source_commit="b" * 40)
            tool.write_json(consumer / "source-before.json", source_manifest("b"))
            with self.assertRaisesRegex(tool.EvidenceError, "different source fingerprint"):
                tool.stage_pack_feed(producer, consumer)
            self.assertFalse(any((consumer / "feed").iterdir()))

            tool.write_json(consumer / "source-before.json", snapshot)
            package = feed / "XRegistry.1.0.0-fixture.nupkg"
            original = package.read_bytes()
            package.write_bytes(original + b"changed")
            with self.assertRaisesRegex(tool.EvidenceError, "recorded package hashes"):
                tool.stage_pack_feed(producer, consumer)
            self.assertFalse(any((consumer / "feed").iterdir()))
            package.write_bytes(original)

            with zipfile.ZipFile(package, "w") as archive:
                archive.writestr("XRegistry.nuspec", "<package><metadata><id>XRegistry</id>"
                                 "<version>2.0</version><repository/></metadata></package>")
            recorded = tool.read_retained_json(producer, "feed-hashes.json")
            tool.write_json(producer / "feed-hashes.json",
                            recorded | {package.name: hashlib.sha256(package.read_bytes()).hexdigest()})
            with self.assertRaisesRegex(tool.EvidenceError, "nuspec identity does not match its filename"):
                tool.stage_pack_feed(producer, consumer)
            self.assertFalse(any((consumer / "feed").iterdir()))
            tool.write_json(producer / "feed-hashes.json", recorded)
            package.write_bytes(original)

            tool.stage_pack_feed(producer, consumer)
            self.assertEqual((consumer / "feed" / package.name).read_bytes(), original)
            self.assertFalse(any((consumer / "feed").glob("*.snupkg")))
            self.assertEqual(tool.read_retained_json(consumer, "source-after-pack.json"), snapshot)
            self.assertEqual(tool.read_retained_json(consumer, "feed-hashes.json"), tool.pack_feed_hashes(producer))

    def test_inventory_retains_exact_packaged_assets_and_hashes(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            result = tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", root / "retained")
            self.assertEqual(len(tool.PACKAGE_IDS), len(result["packages"]))
            self.assertEqual(set(tool.PACKAGE_IDS), {item["name"] for item in result["assemblies"]})
            for item in result["assemblies"]:
                retained = root / item["path"]
                self.assertTrue(retained.is_relative_to(root / "retained"))
                self.assertEqual(item["sha256"], tool.sha256(retained))
                self.assertEqual("managed", retained.parent.name)
                self.assertRegex(retained.name, r"^[0-9a-f]{64}$")

    def test_inventory_command_retains_and_validates_packaged_assets(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            manifest = root / "inventory.json"
            with mock.patch.object(sys, "argv", [
                "embedding-evidence", "inventory", "--assets", str(assets), "--versions", str(versions),
                "--feed", str(feed), "--cache", str(cache), "--framework", "net8.0",
                "--rid", "win-x64", "--destination", str(root / "retained"), "--output", str(manifest),
            ]):
                tool.main()
            result = json.loads(manifest.read_bytes())
            self.assertEqual(set(tool.PACKAGE_IDS), {item["name"] for item in result["assemblies"]})
            tool.validate_retained_inventory(result, root)

    def test_retained_inventory_can_be_verified_after_artifact_relocation(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "producer"
            root.mkdir()
            assets, versions, feed, cache = self.package_fixture(root)
            result = tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64",
                                    root / "package-assemblies" / "net8.0", root)
            self.assertEqual(2, result["schemaVersion"])
            for item in result["packages"] + result["assemblies"]:
                self.assertFalse(Path(item["path"]).is_absolute())
                self.assertNotIn("\\", item["path"])
                self.assertTrue((root / item["path"]).is_file())
            downloaded = Path(directory) / "downloaded"
            downloaded.mkdir()
            shutil.copytree(root / "feed", downloaded / "feed")
            shutil.copytree(root / "package-assemblies", downloaded / "package-assemblies")
            tool.validate_retained_inventory(result, downloaded)

    def test_retained_inventory_rejects_missing_or_changed_artifacts(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            self.add_package_asset(assets, feed, cache, "runtimes/win-x64/native/e_sqlite3.dll",
                                   b"native bytes", "native")
            result = tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", root / "retained")
            tool.validate_retained_inventory(result, root)
            for section in ("packages", "assemblies", "nativeAssets"):
                with self.subTest(section=section):
                    target = root / result[section][0]["path"]
                    original = target.read_bytes()
                    target.write_bytes(b"changed")
                    with self.assertRaisesRegex(tool.EvidenceError, "artifact has changed"):
                        tool.validate_retained_inventory(result, root)
                    target.write_bytes(original)
                    target.unlink()
                    with self.assertRaisesRegex(tool.EvidenceError, "artifact is missing"):
                        tool.validate_retained_inventory(result, root)
                    target.write_bytes(original)

    def test_retained_inventory_rejects_escaping_and_nonportable_paths(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            result = tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", root / "retained")
            for path in ("../outside.dll", "/outside.dll", "C:\\outside.dll", "a//b.dll",
                         "a/./b.dll", "a\\b.dll", ""):
                altered = copy.deepcopy(result)
                altered["assemblies"][0]["path"] = path
                with self.subTest(path=path), self.assertRaisesRegex(tool.EvidenceError, "unsafe path"):
                    tool.validate_retained_inventory(altered, root)

    def test_retained_inventory_requires_complete_identities_and_valid_hashes(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            result = tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", root / "retained")
            for problem in ("missing-package", "duplicate-package", "missing-assembly", "invalid-hash",
                            "invalid-package-id"):
                altered = copy.deepcopy(result)
                if problem == "missing-package":
                    altered["packages"].pop()
                elif problem == "duplicate-package":
                    altered["packages"][-1]["id"] = altered["packages"][0]["id"]
                elif problem == "missing-assembly":
                    altered["assemblies"] = [item for item in altered["assemblies"] if item["name"] != "XRegistry"]
                elif problem == "invalid-package-id":
                    altered["packages"][0]["id"] = []
                else:
                    altered["assemblies"][0]["sha256"] = "z" * 64
                with self.subTest(problem=problem), self.assertRaises(tool.EvidenceError):
                    tool.validate_retained_inventory(altered, root)

    def test_retained_first_party_asset_must_match_its_archive_even_if_its_digest_is_updated(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            result = tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", root / "retained")
            asset = next(item for item in result["assemblies"] if item["name"] == "XRegistry")
            path = root / asset["path"]
            original = path.read_bytes()
            changed = bytes([original[0] ^ 1]) + original[1:]
            path.write_bytes(changed)
            asset["sha256"] = hashlib.sha256(changed).hexdigest()

            with self.assertRaisesRegex(tool.EvidenceError, "differs from the corresponding nupkg entry"):
                tool.validate_retained_inventory(result, root)

    def test_retained_inventory_rejects_an_exact_archive_asset_for_the_wrong_target_framework(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            result = tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", root / "retained")
            asset = next(item for item in result["assemblies"] if item["name"] == "XRegistry")
            archive = next(item for item in result["packages"] if item["id"] == "XRegistry")
            archive_path = root / archive["path"]
            asset["asset"] = "lib/net10.0/XRegistry.dll"
            with zipfile.ZipFile(archive_path, "a") as package:
                package.writestr(asset["asset"], (root / asset["path"]).read_bytes())
            archive["sha256"] = hashlib.sha256(archive_path.read_bytes()).hexdigest()

            with self.assertRaisesRegex(tool.EvidenceError, "does not match the reported target framework"):
                tool.validate_retained_inventory(result, root)

    def test_inventory_rejects_an_evidence_root_that_excludes_the_feed(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            artifact_root = root / "evidence"
            with self.assertRaisesRegex(tool.EvidenceError, "escapes its evidence directory"):
                tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64",
                               artifact_root / "retained", artifact_root)
            self.assertFalse(artifact_root.exists())

    def test_native_report_command_rechecks_retained_package_artifacts(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            self.add_package_asset(assets, feed, cache, "runtimes/win-x64/native/e_sqlite3.dll",
                                   b"native bytes", "native")
            inventory = tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64",
                                       root / "retained")
            report = self.native_report()
            report["assemblies"] = [{"name": item["name"], "sha256": item["sha256"], "references": []}
                                    for item in inventory["assemblies"]]
            report["runtimeFacts"]["sqliteModuleSha256"] = inventory["nativeAssets"][0]["sha256"]
            report["sqliteModules"][0]["sha256"] = inventory["nativeAssets"][0]["sha256"]
            inventory_path = root / "inventory.json"
            report_path = root / "native.json"
            inventory_path.write_text(json.dumps(inventory), encoding="utf-8")
            report_path.write_text(json.dumps(report), encoding="utf-8")
            arguments = ["embedding-evidence", "report", "--input", str(report_path),
                         "--framework", "net8.0", "--rid", "win-x64", "--mode", "native",
                         "--inventory", str(inventory_path)]
            with mock.patch.object(sys, "argv", arguments), mock.patch("builtins.print"):
                tool.main()
                (root / inventory["nativeAssets"][0]["path"]).write_bytes(b"changed")
                with self.assertRaisesRegex(tool.EvidenceError, "artifact has changed"):
                    tool.main()

    def create_downloaded_embedding_artifact(self, root: Path, framework: str = "net8.0",
                                             rid: str = "win-x64") -> tuple[Path, dict]:
        root = root.resolve()
        produced = root / "produced"
        produced.mkdir()
        assets, versions_path, feed, cache = self.package_fixture(produced, framework)
        target_name = f"{framework}/{rid}"
        if rid != "win-x64":
            asset_data = json.loads(assets.read_bytes())
            asset_data["targets"][target_name] = asset_data["targets"].pop(f"{framework}/win-x64")
            tool.write_json(assets, asset_data)
        sqlite = "e_sqlite3.dll" if rid.startswith("win-") else "libe_sqlite3.so"
        self.add_package_asset(assets, feed, cache, f"runtimes/{rid}/native/{sqlite}",
                               b"native bytes", "native", target_name=target_name)
        inventory = tool.inventory(assets, versions_path, feed, cache, framework, rid,
                                   produced / "package-assemblies" / framework, produced)
        tool.write_json(produced / f"inventory-{framework}.json", inventory)

        fixture_source = root / "fixture-source"
        fixture_source.mkdir()
        self.create_fixture_inventory(fixture_source)
        fixtures = tool.stage_fixtures(fixture_source, produced / "fixtures", produced)
        tool.write_json(produced / "fixture-inventory.json", fixtures)

        entries = [{"path": "src/XRegistry.cs", "sha256": "a" * 64},
                   {"path": "tests/PackageSmoke/EmbeddingConsumer.cs", "sha256": "b" * 64}]
        digest = hashlib.sha256(json.dumps(entries, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
        snapshot = {"schemaVersion": 2, "sha256": digest, "files": entries}
        for name in ("source-before.json", "source-after-pack.json", "source-after-execution.json"):
            tool.write_json(produced / name, snapshot)

        executable = "EmbeddingConsumer.exe" if rid.startswith("win-") else "EmbeddingConsumer"
        report = self.native_report()
        report["framework"] = framework
        report["runtimeIdentifier"] = rid
        report["runtimeMajor"] = {"net8.0": 8, "net10.0": 10, "net11.0": 11}[framework]
        report["os"] = rid.partition("-")[0]
        report["processArchitecture"] = report["osArchitecture"] = "Arm64" if rid.endswith("-arm64") else "X64"
        report["nativeModules"] = [executable, sqlite]
        report["assemblies"] = [{"name": item["name"], "sha256": item["sha256"], "references": []}
                                for item in inventory["assemblies"]]
        report["runtimeFacts"]["sqliteModuleSha256"] = inventory["nativeAssets"][0]["sha256"]
        report["sqliteModules"] = [{"name": sqlite, "sha256": inventory["nativeAssets"][0]["sha256"]}]
        tool.write_json(produced / f"native-{framework}.json", report)
        jit = copy.deepcopy(report)
        jit.update(outcome="jit-rejected", cases=[], requests=[], httpRequests=0, committedBatches=0,
                   documentBytesVerified=0, assemblies=[], runtimeEvidence={}, runtimeFacts={}, nativeModules=[],
                   sqliteModules=[],
                   dynamicCodeSupported=True, dynamicCodeCompiled=True,
                   jitCompiledMethodsAtStart=7, jitCompiledMethodsAtEnd=7)
        tool.write_json(produced / f"jit-{framework}.json", jit)
        jit.update(dynamicCodeSupported=False, dynamicCodeCompiled=False)
        tool.write_json(produced / f"masked-jit-{framework}.json", jit)

        binaries = {
            f"native/{framework}-{rid}/{executable}": b"native binary",
            f"consumer-build/{framework}/bin/EmbeddingConsumer/release/EmbeddingConsumer.dll": b"managed control",
        }
        for name, content in binaries.items():
            path = produced / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content)
        native, managed = tuple(binaries)
        for name in (f"native/{framework}-{rid}/support.dll",
                     f"consumer-build/{framework}/bin/EmbeddingConsumer/release/dependency.dll",
                     f"native-{framework}.log"):
            path = produced / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"additional artifact content")
        summary = {
            "schemaVersion": 2, "scope": "development-package-embedding", "releaseQualified": False,
            "outcome": "passed", "runtimeIdentifier": rid,
            "sourceManifest": "source-before.json", "sourceAfterExecutionManifest": "source-after-execution.json",
            "sourceSha256": digest, "fixtureInventory": "fixture-inventory.json", "packageVersions": "versions.json",
            "frameworks": [{"framework": framework, "nativeCases": len(CASES),
                            "packageInventory": f"inventory-{framework}.json",
                            "nativeReport": f"native-{framework}.json", "jitReport": f"jit-{framework}.json",
                            "maskedJitReport": f"masked-jit-{framework}.json", "nativeBinary": native,
                            "nativeSha256": hashlib.sha256(binaries[native]).hexdigest(),
                            "managedControlBinary": managed,
                            "managedControlSha256": hashlib.sha256(binaries[managed]).hexdigest()}],
        }
        (produced / f"publish-{framework}.log").write_text("Generating native code\n", encoding="utf-8")
        tool.write_json(produced / "summary.json", summary)
        tool.write_json(produced / "artifact-inventory.json", tool.embedding_artifact_inventory(produced))

        downloaded = root / "downloaded"
        downloaded.mkdir()
        for name in ("feed", "package-assemblies", "fixtures", "native", "consumer-build"):
            shutil.copytree(produced / name, downloaded / name)
        for pattern in ("*.json", "*.log"):
            for path in produced.glob(pattern):
                shutil.copy2(path, downloaded / path.name)
        return downloaded, inventory

    def test_downloaded_embedding_artifact_requires_the_expected_checkout_when_requested(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            summary = downloaded / "summary.json"
            proof = {"commit": "a" * 40, "sha256": "b" * 64}
            with self.assertRaisesRegex(tool.EvidenceError, "evidence document is missing"):
                tool.validate_downloaded_artifact(summary, "net8.0", "win-x64", expected_checkout=proof)
            tool.write_json(downloaded / "committed-source.json", proof)
            tool.write_json(downloaded / "artifact-inventory.json", tool.embedding_artifact_inventory(downloaded))
            tool.validate_downloaded_artifact(summary, "net8.0", "win-x64", expected_checkout=proof)
            with self.assertRaisesRegex(tool.EvidenceError, "consumer checkout proof differs"):
                tool.validate_downloaded_artifact(summary, "net8.0", "win-x64",
                                                  expected_checkout=proof | {"sha256": "c" * 64})

    def test_downloaded_embedding_artifact_is_checked_after_relocation(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            summary = downloaded / "summary.json"
            tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")
            arguments = ["embedding-evidence", "verify-artifact", "--summary", str(summary),
                         "--framework", "net8.0", "--rid", "win-x64"]
            with mock.patch.object(sys, "argv", arguments), mock.patch("builtins.print"):
                tool.main()

    def test_downloaded_artifact_rechecks_every_reported_sqlite_hash(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, inventory = self.create_downloaded_embedding_artifact(Path(directory))
            report_path = downloaded / "native-net8.0.json"
            summary_path = downloaded / "summary.json"
            artifact_inventory = downloaded / "artifact-inventory.json"
            report = json.loads(report_path.read_bytes())
            digest = inventory["nativeAssets"][0]["sha256"]
            report["nativeModules"].append("extra_sqlite3.dll")
            report["runtimeEvidence"]["sqliteNativeModules"] = 2
            report["sqliteModules"].append({"name": "extra_sqlite3.dll", "sha256": digest})
            tool.write_json(report_path, report)
            tool.write_json(artifact_inventory, tool.embedding_artifact_inventory(downloaded))
            tool.validate_downloaded_artifact(summary_path, "net8.0", "win-x64")
            report["sqliteModules"][0]["sha256"] = "0" * 64
            tool.write_json(report_path, report)
            tool.write_json(artifact_inventory, tool.embedding_artifact_inventory(downloaded))
            with self.assertRaisesRegex(tool.EvidenceError, "actually loaded SQLite"):
                tool.validate_downloaded_artifact(summary_path, "net8.0", "win-x64")

    def test_downloaded_embedding_artifact_supports_every_framework_and_rid(self) -> None:
        for framework in ("net8.0", "net10.0", "net11.0"):
            for rid in ("win-x64", "win-arm64", "linux-x64", "linux-arm64"):
                with self.subTest(framework=framework, rid=rid), tempfile.TemporaryDirectory() as directory:
                    downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory), framework, rid)
                    verified = tool.validate_downloaded_artifact(downloaded / "summary.json", framework, rid)
                    self.assertEqual(verified.summary_sha256, tool.sha256(downloaded / "summary.json"))
                    self.assertEqual(verified.inventory_sha256, tool.sha256(downloaded / "artifact-inventory.json"))

    def test_downloaded_embedding_artifact_checks_the_retained_nuspec_identity(self) -> None:
        for field in ("version", "commit"):
            with self.subTest(field=field), tempfile.TemporaryDirectory() as directory:
                root, inventory = self.create_downloaded_embedding_artifact(Path(directory))
                package = next(item for item in inventory["packages"] if item["id"] == "XRegistry")
                path = root / package["path"]
                with zipfile.ZipFile(path) as archive:
                    entries = {name: archive.read(name) for name in archive.namelist()}
                original, changed = ((b"1.0.0-fixture", b"2.0.0-fixture") if field == "version"
                                     else (b"a" * 40, b"b" * 40))
                entries["XRegistry.nuspec"] = entries["XRegistry.nuspec"].replace(original, changed)
                with zipfile.ZipFile(path, "w") as archive:
                    for name, content in entries.items():
                        archive.writestr(name, content)
                package["sha256"] = tool.sha256(path)
                tool.write_json(root / "inventory-net8.0.json", inventory)
                proof = {"commit": "a" * 40, "sha256": "b" * 64}
                tool.write_json(root / "committed-source.json", proof)
                tool.write_json(root / "artifact-inventory.json", tool.embedding_artifact_inventory(root))
                with self.assertRaisesRegex(tool.EvidenceError, "nuspec identity|package source provenance"):
                    tool.validate_downloaded_artifact(root / "summary.json", "net8.0", "win-x64",
                                                      expected_checkout=proof)

    def test_embedding_matrix_requires_all_cells_to_use_the_same_source_and_package_bytes(self) -> None:
        cells = [(framework, rid, Path(f"{framework}-{rid}") / "summary.json")
                 for framework in ("net8.0", "net10.0", "net11.0")
                 for rid in ("win-x64", "win-arm64", "linux-x64", "linux-arm64")]
        packages = {name: ("1.0", "a" * 64) for name in tool.PACKAGE_IDS}
        identity = tool.VerifiedEmbeddingCell("b" * 64, packages, "e" * 64, "f" * 64)
        with mock.patch.object(tool, "validate_downloaded_artifact", return_value=identity) as verify:
            report = tool.validate_downloaded_matrix(list(reversed(cells)))
            self.assertEqual(verify.call_args_list, [mock.call(summary, tfm, rid, expected_checkout=None)
                                                    for tfm, rid, summary in reversed(cells)])
            self.assertEqual(report, tool.validate_downloaded_matrix(cells))
            self.assertIs(report["releaseQualified"], False)
            self.assertEqual(report["cells"][0], {
                "framework": "net10.0", "rid": "linux-arm64",
                "summarySha256": "e" * 64, "artifactInventorySha256": "f" * 64,
            })
            self.assertEqual(len(report["packages"]), len(tool.PACKAGE_IDS))
        with mock.patch.object(tool, "validate_downloaded_artifact") as verify:
            for invalid in (cells[:-1], [*cells[:-1], cells[0]]):
                with self.assertRaisesRegex(tool.EvidenceError, "exactly one artifact"):
                    tool.validate_downloaded_matrix(invalid)
            verify.assert_not_called()
        for mismatch, diagnostic in (
            (identity._replace(source_sha256="c" * 64), "source differs for net10.0/linux-arm64"),
            (identity._replace(packages=packages | {"XRegistry": ("1.0", "d" * 64)}),
             "package differs for net10.0/linux-arm64: XRegistry"),
        ):
            with self.subTest(diagnostic=diagnostic), \
                    mock.patch.object(tool, "validate_downloaded_artifact", side_effect=[identity] * 7 + [mismatch]):
                with self.assertRaisesRegex(tool.EvidenceError, diagnostic):
                    tool.validate_downloaded_matrix(cells)
        versions = dict.fromkeys(tool.PACKAGE_IDS, "1.0")
        hashes = {f"{package}.1.0.nupkg": "a" * 64 for package in tool.PACKAGE_IDS}
        with mock.patch.object(tool, "checked_pack_feed", return_value=({"sha256": identity[0]}, versions, hashes)), \
                mock.patch.object(tool, "validate_downloaded_artifact", return_value=identity) as verify:
            tool.validate_downloaded_matrix(cells, Path("producer"))
            verify.return_value = identity._replace(packages=packages | {"XRegistry": ("1.0", "d" * 64)})
            with self.assertRaisesRegex(tool.EvidenceError, "package differs for net8.0/win-x64: XRegistry"):
                tool.validate_downloaded_matrix(cells, Path("producer"))
        with tempfile.TemporaryDirectory() as directory:
            producer = Path(directory)
            proof = {"commit": "a" * 40, "sha256": "c" * 64}
            tool.write_json(producer / "committed-source.json", proof)
            with mock.patch.object(tool, "checked_pack_feed", return_value=({"sha256": identity[0]}, versions, hashes)), \
                    mock.patch.object(tool, "validate_downloaded_artifact", return_value=identity) as verify:
                report = tool.validate_downloaded_matrix(cells, producer, source_commit=proof["commit"],
                                                         tracked_source_sha256=proof["sha256"],
                                                         expected_source_manifest_sha256=identity.source_sha256)
                self.assertEqual(report["sourceCommit"], proof["commit"])
                self.assertEqual(report["trackedSourceSha256"], proof["sha256"])
                self.assertEqual(verify.call_args_list, [mock.call(summary, tfm, rid, expected_checkout=proof)
                                                        for tfm, rid, summary in cells])
                with self.assertRaisesRegex(tool.EvidenceError, "producer checkout proof differs"):
                    tool.validate_downloaded_matrix(cells, producer, source_commit=proof["commit"],
                                                    tracked_source_sha256="d" * 64)
                verify.reset_mock()
                with self.assertRaisesRegex(tool.EvidenceError, "producer embedding inputs differ from the verified checkout"):
                    tool.validate_downloaded_matrix(cells, producer, source_commit=proof["commit"],
                                                    tracked_source_sha256=proof["sha256"],
                                                    expected_source_manifest_sha256="d" * 64)
                verify.assert_not_called()

    def test_embedding_matrix_rejects_producer_feed_changes_during_cell_verification(self) -> None:
        cells = [(framework, rid, Path(f"{framework}-{rid}") / "summary.json")
                 for framework in ("net8.0", "net10.0", "net11.0")
                 for rid in ("win-x64", "win-arm64", "linux-x64", "linux-arm64")]
        producer = Path("producer")
        versions = dict.fromkeys(tool.PACKAGE_IDS, "1.0")
        hashes = {f"{package}.1.0.nupkg": "a" * 64 for package in tool.PACKAGE_IDS}
        source = {"sha256": "b" * 64}
        cell = tool.VerifiedEmbeddingCell(source["sha256"],
            {name: ("1.0", "a" * 64) for name in versions}, "c" * 64, "d" * 64)
        with mock.patch.object(tool, "checked_pack_feed",
                               side_effect=[(source, versions, hashes),
                                            (source, versions, hashes | {"XRegistry.1.0.nupkg": "e" * 64})]), \
                mock.patch.object(tool, "validate_downloaded_artifact", return_value=cell) as verify:
            with self.assertRaisesRegex(tool.EvidenceError, "producer feed changed"):
                tool.validate_downloaded_matrix(cells, producer)
            self.assertEqual(verify.call_count, 12)

    def test_embedding_matrix_command_retains_a_report_only_after_verification(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "matrix.json"
            arguments = ["embedding-evidence", "verify-matrix", "--cell", "net8.0", "win-x64",
                         "summary.json", "--output", str(output)]
            report = {"scope": "development-native-embedding-matrix", "releaseQualified": False}
            with mock.patch.object(sys, "argv", arguments), mock.patch("builtins.print"), \
                    mock.patch.object(tool, "validate_downloaded_matrix") as verify:
                verify.side_effect = tool.EvidenceError("Unverified matrix.")
                with self.assertRaisesRegex(tool.EvidenceError, "Unverified matrix"):
                    tool.main()
                self.assertFalse(output.exists())
                verify.side_effect = None
                verify.return_value = report
                tool.main()
                self.assertEqual(tool.read_retained_json(output.parent, output.name), report)
                verify.return_value = {}
                with self.assertRaises(FileExistsError):
                    tool.main()
                self.assertEqual(tool.read_retained_json(output.parent, output.name), report)

    def test_downloaded_embedding_artifact_rejects_linker_warning_even_with_matching_inventory(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            (downloaded / "publish-net8.0.log").write_text(
                "Generating native code\nLINK : warning LNK4099: fixture\n", encoding="utf-8")
            tool.write_json(downloaded / "artifact-inventory.json", tool.embedding_artifact_inventory(downloaded))
            with self.assertRaisesRegex(ValueError, "linker diagnostics"):
                tool.validate_downloaded_artifact(downloaded / "summary.json", "net8.0", "win-x64")

    def test_downloaded_embedding_artifact_rechecks_all_retained_binary_and_fixture_classes(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, inventory = self.create_downloaded_embedding_artifact(Path(directory))
            summary = downloaded / "summary.json"
            paths = [inventory["packages"][0]["path"], inventory["assemblies"][0]["path"],
                     inventory["nativeAssets"][0]["path"], "fixtures/single.bin",
                     "native/net8.0-win-x64/EmbeddingConsumer.exe",
                     "consumer-build/net8.0/bin/EmbeddingConsumer/release/EmbeddingConsumer.dll",
                     "native/net8.0-win-x64/support.dll",
                     "consumer-build/net8.0/bin/EmbeddingConsumer/release/dependency.dll",
                     "native-net8.0.log"]
            for name in paths:
                path = downloaded / name
                original = path.read_bytes()
                path.unlink()
                with self.subTest(path=name, problem="missing"), self.assertRaises(tool.EvidenceError):
                    tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")
                path.write_bytes(b"changed")
                with self.subTest(path=name, problem="changed"), self.assertRaises(tool.EvidenceError):
                    tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")
                path.write_bytes(original)
            tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")

    def test_downloaded_embedding_artifact_rejects_files_outside_the_upload_selection(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            summary = downloaded / "summary.json"
            cases = (
                ("unexpected.txt", "files do not match"),
                (".unexpected", "files do not match"),
                ("fixtures/unlisted.bin", "files do not match"),
                ("consumer-build/net8.0/bin/unlisted.dll", "files do not match"),
                ("unlisted/payload.bin", "directories do not match"),
                ("fixtures/mapping-unlisted/payload.bin", "directories do not match"),
                ("consumer-build/net8.0/obj/injected.dll", "directories do not match"),
            )
            for name, diagnostic in cases:
                path = downloaded / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"unexpected content")
                with self.subTest(path=name), self.assertRaisesRegex(tool.EvidenceError, diagnostic):
                    tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")
                path.unlink()
                parent = path.parent
                while parent != downloaded and not any(parent.iterdir()):
                    parent.rmdir()
                    parent = parent.parent
            tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")

    def test_downloaded_embedding_artifact_does_not_traverse_uninventoried_directories(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            downloaded = downloaded.resolve()
            summary = downloaded / "summary.json"
            original_scandir = tool.os.scandir
            for name in ("unlisted", "consumer-build/net8.0/obj"):
                path = downloaded / name
                path.mkdir()
                (path / "nested").mkdir()

                def guarded_scandir(current):
                    if Path(current) == path:
                        self.fail("An unlisted directory was traversed.")
                    return original_scandir(current)

                with self.subTest(path=name), mock.patch.object(tool.os, "scandir", guarded_scandir):
                    with self.assertRaisesRegex(tool.EvidenceError, "directories do not match"):
                        tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")
                (path / "nested").rmdir()
                path.rmdir()
            tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")

    def test_downloaded_embedding_artifact_stops_enumerating_after_an_unlisted_entry(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            downloaded = downloaded.resolve()
            unexpected = downloaded / "unlisted"
            unexpected.mkdir()
            original_scandir = tool.os.scandir
            test = self

            class FirstUnlisted:
                def __enter__(self):
                    return self

                def __exit__(self, exc_type, exc_value, traceback):
                    return False

                def __iter__(self):
                    yield SimpleNamespace(name=unexpected.name)
                    test.fail("Enumeration continued after an unlisted entry.")

            def guarded_scandir(current):
                if Path(current) == downloaded:
                    return FirstUnlisted()
                return original_scandir(current)

            with mock.patch.object(tool.os, "scandir", guarded_scandir):
                with self.assertRaisesRegex(tool.EvidenceError, "directories do not match"):
                    tool.validate_downloaded_artifact(downloaded / "summary.json", "net8.0", "win-x64")
            unexpected.rmdir()
            tool.validate_downloaded_artifact(downloaded / "summary.json", "net8.0", "win-x64")

    def test_downloaded_embedding_artifact_rejects_uninventoried_empty_directories(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            summary = downloaded / "summary.json"
            for name in ("unlisted", "consumer-build/net8.0/obj"):
                path = downloaded / name
                path.mkdir()
                with self.subTest(path=name), self.assertRaisesRegex(tool.EvidenceError, "directories do not match"):
                    tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")
                with mock.patch.object(Path, "is_symlink", lambda current: current == path):
                    with self.subTest(path=name), self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                        tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")
                path.rmdir()
            tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")

    def test_downloaded_embedding_artifact_rejects_mismatched_metadata_and_reports(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            summary = downloaded / "summary.json"
            for framework, rid in (("net10.0", "win-x64"), ("net8.0", "linux-x64")):
                with self.subTest(framework=framework, rid=rid), self.assertRaises(tool.EvidenceError):
                    tool.validate_downloaded_artifact(summary, framework, rid)

            changes = (
                ("summary.json", lambda value: value.update(sourceSha256="0" * 64)),
                ("summary.json", lambda value: value.update(sourceManifest="../source-before.json")),
                ("summary.json", lambda value: value.update(sourceManifest="source-after-pack.json")),
                ("summary.json", lambda value: value.update(sourceAfterExecutionManifest="source-before.json")),
                ("summary.json", lambda value: value["frameworks"][0].update(nativeCases=len(CASES) - 1)),
                ("source-before.json", lambda value: value["files"][0].update(sha256="0" * 64)),
                ("source-after-pack.json", lambda value: value["files"][0].update(sha256="0" * 64)),
                ("source-after-execution.json", lambda value: value["files"][0].update(sha256="0" * 64)),
                ("versions.json", lambda value: value.update(XRegistry="2.0.0")),
                ("inventory-net8.0.json", lambda value: value.update(runtimeIdentifier="linux-x64")),
                ("native-net8.0.json", lambda value: value["assemblies"].pop()),
                ("native-net8.0.json", lambda value: value.update(runtimeMajor=10)),
                ("jit-net8.0.json", lambda value: value.update(os="linux")),
                ("masked-jit-net8.0.json", lambda value: value.pop("runtimeMajor")),
                ("jit-net8.0.json", lambda value: value.update(outcome="passed")),
                ("jit-net8.0.json", lambda value: value.update(
                    dynamicCodeSupported=False, dynamicCodeCompiled=False)),
                ("summary.json", lambda value: value["frameworks"][0].update(jitReport="masked-jit-net8.0.json")),
                ("masked-jit-net8.0.json", lambda value: value.update(dynamicCodeSupported=True)),
            )
            for name, alter in changes:
                path = downloaded / name
                original = path.read_bytes()
                value = json.loads(original)
                alter(value)
                tool.write_json(path, value)
                tool.write_json(downloaded / "artifact-inventory.json",
                                tool.embedding_artifact_inventory(downloaded))
                with self.subTest(document=name), self.assertRaises(tool.EvidenceError):
                    tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")
                path.write_bytes(original)
                tool.write_json(downloaded / "artifact-inventory.json",
                                tool.embedding_artifact_inventory(downloaded))
            tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")

    def test_downloaded_evidence_checks_the_json_bytes_it_actually_parses(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            verify_inventory = tool.validate_embedding_artifact_inventory
            for name in ("summary.json", "native-net8.0.json"):
                with self.subTest(name=name):
                    path = downloaded / name
                    original = path.read_bytes()

                    def replace_after_inventory(manifest, root):
                        records = verify_inventory(manifest, root)
                        path.write_bytes(original + b"\n")
                        return records

                    try:
                        with mock.patch.object(tool, "validate_embedding_artifact_inventory", replace_after_inventory):
                            with self.assertRaisesRegex(tool.EvidenceError, "document differs from its inventory"):
                                tool.validate_downloaded_artifact(downloaded / "summary.json", "net8.0", "win-x64")
                    finally:
                        path.write_bytes(original)
            tool.validate_downloaded_artifact(downloaded / "summary.json", "net8.0", "win-x64")

    def test_downloaded_embedding_artifact_rejects_duplicate_json_keys_and_linked_summary(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            summary = downloaded / "summary.json"
            inventory = downloaded / "inventory-net8.0.json"
            original = inventory.read_bytes()
            inventory.write_text('{"schemaVersion":2,"schemaVersion":2}', encoding="utf-8")
            tool.write_json(downloaded / "artifact-inventory.json", tool.embedding_artifact_inventory(downloaded))
            with self.assertRaisesRegex(tool.EvidenceError, "duplicate keys"):
                tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")
            inventory.write_bytes(original)
            tool.write_json(downloaded / "artifact-inventory.json", tool.embedding_artifact_inventory(downloaded))
            with mock.patch.object(Path, "is_symlink", lambda path: path == summary):
                with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                    tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")
            with mock.patch.object(Path, "is_symlink", lambda path: path == downloaded):
                with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                    tool.validate_downloaded_artifact(summary, "net8.0", "win-x64")

    def test_retained_json_enforces_the_inclusive_byte_limit_and_utf8(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = root / "evidence.json"
            valid = b'{"value":1}'
            path.write_bytes(valid)
            with mock.patch.object(tool, "MAX_RETAINED_JSON_BYTES", len(valid)):
                self.assertEqual(tool.read_retained_json(root, path.name), {"value": 1})
            with mock.patch.object(tool, "MAX_RETAINED_JSON_BYTES", len(valid) - 1):
                with self.assertRaisesRegex(tool.EvidenceError, "JSON byte limit"):
                    tool.read_retained_json(root, path.name)
            for content in (b"\xff", '{"value":1}'.encode("utf-16")):
                path.write_bytes(content)
                with self.subTest(content=content), self.assertRaisesRegex(tool.EvidenceError, "not valid JSON"):
                    tool.read_retained_json(root, path.name)

    def test_retained_json_reports_ambiguous_and_invalid_documents(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = root / "evidence.json"
            cases = (
                (b'{"value":1,"value":2}', "duplicate keys"),
                (b'{"nested":{"value":1,"value":2}}', "duplicate keys"),
                (b'{"value":NaN}', "invalid JSON constant"),
                (b'{"value":Infinity}', "invalid JSON constant"),
                (b'{"value":-Infinity}', "invalid JSON constant"),
                (b'{"value":}', "not valid JSON"),
                (b"[]", "must be an object"),
            )
            for content, diagnostic in cases:
                path.write_bytes(content)
                with self.subTest(content=content), self.assertRaisesRegex(tool.EvidenceError, diagnostic):
                    tool.read_retained_json(root, path.name)
            path.write_bytes(b"{}")
            for error, diagnostic in ((RecursionError("nesting"), "JSON nesting limit"),
                                      (ValueError("integer"), "JSON number exceeds")):
                with self.subTest(error=type(error).__name__), mock.patch.object(tool.json, "loads", side_effect=error):
                    with self.assertRaisesRegex(tool.EvidenceError, diagnostic):
                        tool.read_retained_json(root, path.name)

    def test_retained_evidence_commands_reject_duplicate_json_keys(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            summary = downloaded / "summary.json"
            fixtures = downloaded / "fixture-inventory.json"
            report = downloaded / "native-net8.0.json"
            inventory = downloaded / "inventory-net8.0.json"
            report_args = ["report", "--input", str(report), "--framework", "net8.0", "--rid", "win-x64",
                           "--mode", "native", "--inventory", str(inventory)]
            jit = downloaded / "jit-net8.0.json"
            masked_jit = downloaded / "masked-jit-net8.0.json"
            cases = (
                (fixtures, ["verify-fixtures", "--inventory", str(fixtures)]),
                (summary, ["verify-binaries", "--summary", str(summary)]),
                (report, report_args),
                (inventory, report_args),
                (jit, ["report", "--input", str(jit), "--framework", "net8.0", "--rid", "win-x64",
                       "--mode", "jit"]),
                (masked_jit, ["report", "--input", str(masked_jit), "--framework", "net8.0", "--rid", "win-x64",
                              "--mode", "masked-jit"]),
                (summary, ["inventory-artifact", "--summary", str(summary)]),
                (summary, ["verify-artifact", "--summary", str(summary), "--framework", "net8.0",
                           "--rid", "win-x64"]),
            )
            for path, arguments in cases:
                original = path.read_bytes()
                path.write_bytes(b'{"duplicate":1,"duplicate":2}')
                artifact_inventory = downloaded / "artifact-inventory.json"
                if arguments[0] == "verify-artifact":
                    tool.write_json(artifact_inventory, tool.embedding_artifact_inventory(downloaded))
                with self.subTest(command=arguments[0], path=path.name), \
                        mock.patch.object(sys, "argv", ["embedding-evidence", *arguments]), \
                        mock.patch("builtins.print"):
                    with self.assertRaisesRegex(tool.EvidenceError, "duplicate keys"):
                        tool.main()
                path.write_bytes(original)
                if arguments[0] == "verify-artifact":
                    tool.write_json(artifact_inventory, tool.embedding_artifact_inventory(downloaded))

    def test_retained_evidence_commands_reject_linked_json_inputs(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            summary = downloaded / "summary.json"
            fixtures = downloaded / "fixture-inventory.json"
            report = downloaded / "native-net8.0.json"
            inventory = downloaded / "inventory-net8.0.json"
            report_args = ["report", "--input", str(report), "--framework", "net8.0", "--rid", "win-x64",
                           "--mode", "native", "--inventory", str(inventory)]
            cases = (
                (fixtures, ["verify-fixtures", "--inventory", str(fixtures)]),
                (summary, ["verify-binaries", "--summary", str(summary)]),
                (report, report_args),
                (inventory, report_args),
            )
            for path, arguments in cases:
                with self.subTest(command=arguments[0], path=path.name), \
                        mock.patch.object(sys, "argv", ["embedding-evidence", *arguments]), \
                        mock.patch.object(Path, "is_symlink", lambda current: current == path), \
                        mock.patch("builtins.print"):
                    with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                        tool.main()

    def test_retained_evidence_commands_reject_linked_run_roots(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            downloaded, _ = self.create_downloaded_embedding_artifact(root)
            summary = downloaded / "summary.json"
            fixtures = downloaded / "fixture-inventory.json"
            report = downloaded / "native-net8.0.json"
            inventory = downloaded / "inventory-net8.0.json"
            separate = root / "separate"
            separate.mkdir()
            separate_report = separate / report.name
            separate_report.write_bytes(report.read_bytes())
            cases = (
                ["verify-fixtures", "--inventory", str(fixtures)],
                ["verify-binaries", "--summary", str(summary)],
                ["inventory-artifact", "--summary", str(summary)],
                ["verify-artifact", "--summary", str(summary), "--framework", "net8.0", "--rid", "win-x64"],
                ["report", "--input", str(report), "--framework", "net8.0", "--rid", "win-x64",
                 "--mode", "native", "--inventory", str(inventory)],
                ["report", "--input", str(separate_report), "--framework", "net8.0", "--rid", "win-x64",
                 "--mode", "native", "--inventory", str(inventory)],
                ["report", "--input", str(downloaded / "jit-net8.0.json"), "--framework", "net8.0",
                 "--rid", "win-x64", "--mode", "jit"],
                ["report", "--input", str(downloaded / "masked-jit-net8.0.json"), "--framework", "net8.0",
                 "--rid", "win-x64", "--mode", "masked-jit"],
            )
            for attribute in ("is_symlink", "is_junction"):
                for arguments in cases:
                    with self.subTest(command=arguments, attribute=attribute), \
                            mock.patch.object(sys, "argv", ["embedding-evidence", *arguments]), \
                            mock.patch.object(Path, attribute, lambda current: current == downloaded, create=True), \
                            mock.patch("builtins.print"):
                        with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                            tool.main()

    def test_retained_fixture_command_rejects_a_real_linked_run_root(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            downloaded, _ = self.create_downloaded_embedding_artifact(root)
            linked = root / "linked"
            try:
                linked.symlink_to(downloaded, target_is_directory=True)
            except (OSError, NotImplementedError) as error:
                self.skipTest(f"Creating a symbolic link is unavailable: {error}")
            arguments = ["embedding-evidence", "verify-fixtures", "--inventory",
                         str(linked / "fixture-inventory.json")]
            with mock.patch.object(sys, "argv", arguments), mock.patch("builtins.print"):
                with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                    tool.main()

    def test_retained_evidence_root_rejects_link_tags_without_junction_api(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            downloaded, _ = self.create_downloaded_embedding_artifact(root)
            arguments = ["embedding-evidence", "verify-fixtures", "--inventory",
                         str(downloaded / "fixture-inventory.json")]
            original_lstat = Path.lstat
            for tag in tool.LINK_REPARSE_TAGS:
                def lstat(path: Path):
                    result = original_lstat(path)
                    if path == downloaded:
                        return SimpleNamespace(st_mode=result.st_mode, st_reparse_tag=tag)
                    return result

                with self.subTest(tag=tag), mock.patch.object(sys, "argv", arguments), \
                        mock.patch.object(Path, "is_junction", None, create=True), \
                        mock.patch.object(Path, "lstat", lstat), mock.patch("builtins.print"):
                    with self.assertRaisesRegex(tool.EvidenceError, "symbolic links or junctions"):
                        tool.main()

    def test_artifact_inventory_rejects_case_collisions_and_invalid_records(self) -> None:
        for paths in (["native/foo.dll", "native/FOO.dll"],
                      ["native/a/first.dll", "native/A/second.dll"],
                      ["native/b/one", "native/a/one", "native/B/two"],
                      ["native/stra\u00dfe/first", "native/STRASSE/second"],
                      ["native/child", "NATIVE"],
                      ["artifact-inventory.json", "ARTIFACT-INVENTORY.JSON"]):
            with self.subTest(paths=paths), self.assertRaisesRegex(tool.EvidenceError, "collide"):
                tool.validate_portable_artifact_paths(paths)
        tool.validate_portable_artifact_paths(["native/a/first.dll", "native/b/second.dll", "NATIVE-other/third.dll"])
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            manifest = json.loads((downloaded / "artifact-inventory.json").read_bytes())
            tool.validate_embedding_artifact_inventory(manifest, downloaded)
            for alter in (lambda value: value.update(schemaVersion=True),
                          lambda value: value["files"].append(dict(value["files"][0])),
                          lambda value: value["files"][0].update(path="../outside"),
                          lambda value: value["files"][0].update(bytes=True),
                          lambda value: value["files"][0].update(sha256="A" * 64),
                          lambda value: value["files"].reverse()):
                value = copy.deepcopy(manifest)
                alter(value)
                with self.subTest(manifest=value), self.assertRaises(tool.EvidenceError):
                    tool.validate_embedding_artifact_inventory(value, downloaded)
            (downloaded / "unexpected.log").write_bytes(b"extra")
            with self.assertRaisesRegex(tool.EvidenceError, "do not match their inventory"):
                tool.validate_embedding_artifact_inventory(manifest, downloaded)

    def test_artifact_inventory_command_records_the_payload_and_refuses_overwrite(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            summary = downloaded / "summary.json"
            inventory_path = downloaded / "artifact-inventory.json"
            inventory_path.unlink()
            arguments = ["embedding-evidence", "inventory-artifact", "--summary", str(summary)]
            with mock.patch.object(sys, "argv", arguments), mock.patch("builtins.print"):
                tool.main()
                manifest = json.loads(inventory_path.read_bytes())
                tool.validate_embedding_artifact_inventory(manifest, downloaded)
                self.assertIn("consumer-build/net8.0/bin/EmbeddingConsumer/release/dependency.dll",
                              {item["path"] for item in manifest["files"]})
                with self.assertRaisesRegex(tool.EvidenceError, "already exists"):
                    tool.main()

    def test_artifact_inventory_preserves_a_file_created_during_inventory(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            downloaded, _ = self.create_downloaded_embedding_artifact(Path(directory))
            summary = downloaded / "summary.json"
            inventory_path = downloaded / "artifact-inventory.json"
            inventory_path.unlink()
            original_inventory = tool.embedding_artifact_inventory
            competing_bytes = b"another writer's inventory"

            def create_competing_inventory(root: Path) -> dict:
                result = original_inventory(root)
                inventory_path.write_bytes(competing_bytes)
                return result

            arguments = ["embedding-evidence", "inventory-artifact", "--summary", str(summary)]
            with mock.patch.object(sys, "argv", arguments), mock.patch("builtins.print"), \
                    mock.patch.object(tool, "embedding_artifact_inventory", side_effect=create_competing_inventory):
                with self.assertRaisesRegex(tool.EvidenceError, "already exists"):
                    tool.main()
            self.assertEqual(inventory_path.read_bytes(), competing_bytes)

    def test_artifact_inventory_rejects_a_dangling_output_link(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            downloaded, _ = self.create_downloaded_embedding_artifact(root)
            summary = downloaded / "summary.json"
            inventory_path = downloaded / "artifact-inventory.json"
            target = root / "outside.json"
            inventory_path.unlink()
            try:
                inventory_path.symlink_to(target)
            except (OSError, NotImplementedError) as error:
                self.skipTest(f"Creating a symbolic link is unavailable: {error}")
            arguments = ["embedding-evidence", "inventory-artifact", "--summary", str(summary)]
            with mock.patch.object(sys, "argv", arguments), mock.patch("builtins.print"), \
                    mock.patch.object(tool, "embedding_artifact_inventory") as collect:
                with self.assertRaisesRegex(tool.EvidenceError, "already exists"):
                    tool.main()
                collect.assert_not_called()
            self.assertTrue(inventory_path.is_symlink())
            self.assertFalse(target.exists())

    def test_artifact_inventory_preserves_a_link_created_during_inventory(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            downloaded, _ = self.create_downloaded_embedding_artifact(root)
            summary = downloaded / "summary.json"
            inventory_path = downloaded / "artifact-inventory.json"
            target = root / "outside.json"
            inventory_path.unlink()
            original_inventory = tool.embedding_artifact_inventory

            def create_competing_link(path: Path) -> dict:
                result = original_inventory(path)
                try:
                    inventory_path.symlink_to(target)
                except (OSError, NotImplementedError) as error:
                    self.skipTest(f"Creating a symbolic link is unavailable: {error}")
                return result

            arguments = ["embedding-evidence", "inventory-artifact", "--summary", str(summary)]
            with mock.patch.object(sys, "argv", arguments), mock.patch("builtins.print"), \
                    mock.patch.object(tool, "embedding_artifact_inventory", side_effect=create_competing_link):
                with self.assertRaisesRegex(tool.EvidenceError, "already exists"):
                    tool.main()
            self.assertTrue(inventory_path.is_symlink())
            self.assertFalse(target.exists())

    def test_retained_source_fingerprint_rejects_invalid_entries_and_digest(self) -> None:
        entries = [{"path": "src/A.cs", "sha256": "a" * 64}, {"path": "src/B.cs", "sha256": "b" * 64}]
        digest = hashlib.sha256(json.dumps(entries, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
        manifest = {"schemaVersion": 2, "sha256": digest, "files": entries}
        self.assertEqual(digest, tool.validate_retained_source_manifest(manifest))
        changes = (
            lambda value: value.update(schemaVersion=True),
            lambda value: value.update(files=[]),
            lambda value: value.update(sha256="0" * 64),
            lambda value: value["files"].reverse(),
            lambda value: value["files"][1].update(path="src/A.cs"),
            lambda value: value["files"][0].update(path="../outside.cs"),
            lambda value: value["files"][0].update(sha256="A" * 64),
            lambda value: value["files"][0].update(extra=True),
        )
        for alter in changes:
            value = copy.deepcopy(manifest)
            alter(value)
            with self.subTest(manifest=value), self.assertRaises(tool.EvidenceError):
                tool.validate_retained_source_manifest(value)

    def test_retained_native_and_managed_binaries_are_rechecked_after_relocation(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            produced = Path(directory) / "produced"
            files = {
                "native/net8.0-win-x64/EmbeddingConsumer.exe": b"native binary",
                "consumer-build/net8.0/bin/EmbeddingConsumer/release/EmbeddingConsumer.dll": b"managed control",
            }
            for path, content in files.items():
                target = produced / path
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(content)
            native, managed = tuple(files)
            summary = {
                "schemaVersion": 2, "scope": "development-package-embedding", "releaseQualified": False,
                "outcome": "passed", "runtimeIdentifier": "win-x64",
                "frameworks": [{"framework": "net8.0", "nativeBinary": native,
                                "nativeSha256": hashlib.sha256(files[native]).hexdigest(),
                                "managedControlBinary": managed,
                                "managedControlSha256": hashlib.sha256(files[managed]).hexdigest()}],
            }
            downloaded = Path(directory) / "downloaded"
            downloaded.mkdir()
            shutil.copytree(produced / "native", downloaded / "native")
            shutil.copytree(produced / "consumer-build", downloaded / "consumer-build")
            tool.validate_retained_binaries(summary, downloaded)
            summary_path = downloaded / "summary.json"
            summary_path.write_text(json.dumps(summary), encoding="utf-8")
            arguments = ["embedding-evidence", "verify-binaries", "--summary", str(summary_path)]
            with mock.patch.object(sys, "argv", arguments), mock.patch("builtins.print"):
                tool.main()
                for path, content in files.items():
                    target = downloaded / path
                    target.write_bytes(b"changed")
                    with self.subTest(path=path), self.assertRaisesRegex(tool.EvidenceError, "has changed"):
                        tool.main()
                    target.write_bytes(content)
                    target.unlink()
                    with self.subTest(path=path), self.assertRaisesRegex(tool.EvidenceError, "is missing"):
                        tool.main()
                    target.write_bytes(content)
            cases = (
                ("schema", lambda item: item.update(schemaVersion=1)),
                ("outcome", lambda item: item.update(outcome="failed")),
                ("release", lambda item: item.update(releaseQualified=True)),
                ("rid", lambda item: item.update(runtimeIdentifier="linux-riscv64")),
                ("duplicate framework", lambda item: item["frameworks"].append(dict(item["frameworks"][0]))),
                ("framework", lambda item: item["frameworks"][0].update(framework="net9.0")),
                ("path", lambda item: item["frameworks"][0].update(nativeBinary="../outside")),
                ("native target", lambda item: item["frameworks"][0].update(
                    nativeBinary="native/net10.0-win-x64/EmbeddingConsumer.exe")),
                ("managed target", lambda item: item["frameworks"][0].update(
                    managedControlBinary="consumer-build/net10.0/bin/EmbeddingConsumer.dll")),
                ("hash", lambda item: item["frameworks"][0].update(managedControlSha256="A" * 64)),
            )
            for name, alter in cases:
                altered = copy.deepcopy(summary)
                alter(altered)
                with self.subTest(case=name), self.assertRaises(tool.EvidenceError):
                    tool.validate_retained_binaries(altered, downloaded)

    def test_retained_binary_summaries_support_every_framework_and_rid(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for rid in ("win-x64", "win-arm64", "linux-x64", "linux-arm64"):
                artifact_root = root / rid
                frameworks = []
                for framework in ("net8.0", "net10.0", "net11.0"):
                    executable = "EmbeddingConsumer.exe" if rid.startswith("win-") else "EmbeddingConsumer"
                    native = f"native/{framework}-{rid}/{executable}"
                    managed = f"consumer-build/{framework}/bin/EmbeddingConsumer.dll"
                    content = f"{framework}/{rid}".encode()
                    for path in (native, managed):
                        target = artifact_root / path
                        target.parent.mkdir(parents=True, exist_ok=True)
                        target.write_bytes(content)
                    frameworks.append({
                        "framework": framework, "nativeBinary": native, "managedControlBinary": managed,
                        "nativeSha256": hashlib.sha256(content).hexdigest(),
                        "managedControlSha256": hashlib.sha256(content).hexdigest(),
                    })
                summary = {"schemaVersion": 2, "scope": "development-package-embedding",
                           "releaseQualified": False, "outcome": "passed",
                           "runtimeIdentifier": rid, "frameworks": frameworks}
                with self.subTest(rid=rid):
                    tool.validate_retained_binaries(summary, artifact_root)

    def test_inventory_requires_the_exact_framework_and_rid_target(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            value = json.loads(assets.read_bytes())
            value["targets"]["net8.0"] = value["targets"].pop("net8.0/win-x64")
            assets.write_text(json.dumps(value), encoding="utf-8")
            with self.assertRaisesRegex(tool.EvidenceError, "exact restored target"):
                tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", root / "retained")
            self.assertFalse((root / "retained").exists())

    def test_inventory_retains_distinct_same_named_managed_and_native_assets(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            additions = {
                "runtimes/win-x64/lib/net8.0/XRegistry.dll": b"rid-specific assembly",
                "runtimes/win-x64/native/first/e_sqlite3.dll": b"first native asset",
                "runtimes/win-x64/native/second/e_sqlite3.dll": b"first native asset",
            }
            for asset, content in additions.items():
                if "/lib/" in asset:
                    self.add_package_asset(assets, feed, cache, asset, content, "runtimeTargets",
                                           {"rid": "win-x64", "assetType": "runtime"})
                else:
                    self.add_package_asset(assets, feed, cache, asset, content, "native")

            result = tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", root / "retained")
            expected = {"lib/net8.0/XRegistry.dll": b"independent-fixture:XRegistry", **additions}
            entries = {item["asset"]: item for item in result["assemblies"] + result["nativeAssets"]
                       if item["package"] == "XRegistry/1.0.0-fixture"}
            self.assertEqual(set(expected), set(entries))
            self.assertEqual(len(expected), len({item["path"] for item in entries.values()}))
            for asset, content in expected.items():
                with self.subTest(asset=asset):
                    retained = root / entries[asset]["path"]
                    self.assertEqual(content, retained.read_bytes())
                    self.assertEqual(hashlib.sha256(content).hexdigest(), entries[asset]["sha256"])

    def test_inventory_keeps_retained_paths_short_for_long_asset_names(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            filename = "LongAssemblyName" * 7 + ".dll"
            asset = f"lib/net8.0/{filename}"
            self.add_package_asset(assets, feed, cache, asset, b"packaged assembly", "runtime")
            destination = root / ("long-artifact-root-" + "x" * 64) / "retained"
            inventory = tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", destination, root)
            item = next(item for item in inventory["assemblies"] if item["asset"] == asset)
            retained = root / item["path"]
            self.assertLessEqual(len(str(retained.relative_to(destination))), len("managed/") + 64)
            self.assertEqual(item["name"], Path(filename).stem)
            tool.validate_retained_inventory(inventory, root)

    def test_inventory_rejects_unsafe_package_identities(self) -> None:
        for identity in ("../1.0", "nested\\name/1.0", "dependency/../1.0", "dependency/1.0\\escape"):
            with self.subTest(identity=identity), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                assets, versions, feed, cache = self.package_fixture(root)
                value = json.loads(assets.read_bytes())
                value["libraries"][identity] = {"type": "package", "path": "dependency/1.0"}
                value["targets"]["net8.0/win-x64"][identity] = {"runtime": {"lib/asset.dll": {}}}
                assets.write_text(json.dumps(value), encoding="utf-8")
                with self.assertRaisesRegex(tool.EvidenceError, "package asset identity"):
                    tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", root / "retained")
                self.assertFalse((root / "retained").exists())

    def test_inventory_rejects_an_unsafe_fresh_feed_version(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            asset_data = json.loads(assets.read_bytes())
            version_data = json.loads(versions.read_bytes())
            library = asset_data["libraries"].pop("XRegistry/1.0.0-fixture")
            asset_data["libraries"]["XRegistry/../escape"] = library
            version_data["XRegistry"] = "../escape"
            assets.write_text(json.dumps(asset_data), encoding="utf-8")
            versions.write_text(json.dumps(version_data), encoding="utf-8")
            with self.assertRaisesRegex(tool.EvidenceError, "fresh-feed package version"):
                tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", root / "retained")
            self.assertFalse((root / "retained").exists())

    def test_inventory_rechecks_retained_native_bytes_after_copying(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            assets, versions, feed, cache = self.package_fixture(root)
            native = "runtimes/win-x64/native/e_sqlite3.dll"
            self.add_package_asset(assets, feed, cache, native, b"expected native bytes", "native")
            copyfile = tool.shutil.copyfile

            def corrupt_native(source: Path, destination: Path) -> Path:
                result = copyfile(source, destination)
                if Path(destination).is_relative_to(root / "retained" / "native"):
                    Path(destination).write_bytes(b"changed after copying")
                return result

            with mock.patch.object(tool.shutil, "copyfile", side_effect=corrupt_native):
                with self.assertRaisesRegex(tool.EvidenceError, "Retained bytes differ"):
                    tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", root / "retained")

    def test_inventory_rejects_a_stale_or_modified_cached_assembly(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            target = cache / "xregistry/1.0.0-fixture/lib/net8.0/XRegistry.dll"
            target.write_bytes(b"not the freshly packed binary")
            with self.assertRaises(tool.EvidenceError):
                tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", root / "retained")

    def test_inventory_cannot_follow_an_asset_outside_its_cache(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets, versions, feed, cache = self.package_fixture(root)
            value = json.loads(assets.read_bytes())
            value["targets"]["net8.0/win-x64"]["XRegistry/1.0.0-fixture"]["runtime"] = {"../../../outside.dll": {}}
            assets.write_text(json.dumps(value), encoding="utf-8")
            with self.assertRaises(tool.EvidenceError):
                tool.inventory(assets, versions, feed, cache, "net8.0", "win-x64", root / "retained")

    @staticmethod
    def create_source_fixture(root: Path) -> None:
        for name in tool.PACKAGE_IDS:
            project = root / "src" / name
            project.mkdir(parents=True)
            (project / "Source.cs").write_text("class Original {}", encoding="utf-8")
        for name in (".gitattributes", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
                     "global.json", "NuGet.config", "version.json", "README.md", "LICENSE", "NOTICE"):
            (root / name).write_text("fixture", encoding="utf-8")
        (root / "eng").mkdir()
        for name in ("test-embedding-packages.ps1", "packages.json", "package_build.py", "check_packages.py",
                     "specification/safe_xml.py", "specification/native_publish.py", "oci_fixture.py"):
            path = root / "eng" / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("fixture", encoding="utf-8")
        templates = root / "tests" / "PackageSmoke"
        templates.mkdir(parents=True)
        (templates / "EmbeddingFixtureInputs.json").write_text(
            '{"schemaVersion": 1, "directories": [], "files": []}', encoding="utf-8"
        )

    def test_source_relative_paths_have_the_same_spelling_on_windows_and_posix(self) -> None:
        windows_root = PureWindowsPath(r"D:\temp\workspace")
        posix_root = PurePosixPath("/workspace")
        expected = "src/XRegistry/Source.cs"
        self.assertEqual(tool.source_relative_path(windows_root, windows_root / "src" / "XRegistry" / "Source.cs"),
                         expected)
        self.assertEqual(tool.source_relative_path(posix_root, posix_root / "src" / "XRegistry" / "Source.cs"),
                         expected)
        self.assertNotEqual(tool.source_relative_path(windows_root, windows_root / "src" / "Values.cs"),
                            tool.source_relative_path(windows_root, windows_root / "src" / "values.cs"))

    def test_source_manifest_has_portable_paths_in_ordinal_order(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            project = root / "src" / "XRegistry"
            (project / "Zeta.cs").write_bytes(b"uppercase")
            (project / "alpha.cs").write_bytes(b"lowercase")
            manifest = tool.source_manifest(root)
            paths = [entry["path"] for entry in manifest["files"]]
            self.assertEqual(manifest["schemaVersion"], 2)
            self.assertEqual(paths, sorted(paths))
            self.assertLess(paths.index("src/XRegistry/Zeta.cs"), paths.index("src/XRegistry/alpha.cs"))
            self.assertTrue(all("\\" not in path and not PurePosixPath(path).is_absolute() for path in paths))

    def test_source_fingerprint_distinguishes_lf_and_crlf_file_bytes(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            source = root / "src" / "XRegistry" / "Source.cs"
            source.write_bytes(b"class Example {}\n")
            first = tool.source_manifest(root)
            source.write_bytes(b"class Example {}\r\n")
            second = tool.source_manifest(root)
            self.assertNotEqual(first["sha256"], second["sha256"])
            first_entry = next(item for item in first["files"] if item["path"] == "src/XRegistry/Source.cs")
            second_entry = next(item for item in second["files"] if item["path"] == "src/XRegistry/Source.cs")
            self.assertEqual(first_entry["sha256"], hashlib.sha256(b"class Example {}\n").hexdigest())
            self.assertEqual(second_entry["sha256"], hashlib.sha256(b"class Example {}\r\n").hexdigest())

    def test_source_fingerprint_tracks_the_runtime_package_inventory(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            inventory = root / "eng" / "packages.json"
            before = tool.source_manifest(root)
            self.assertIn("eng/packages.json", [entry["path"] for entry in before["files"]])
            inventory.write_text("changed", encoding="utf-8")
            self.assertNotEqual(before["sha256"], tool.source_manifest(root)["sha256"])
            inventory.write_text("fixture", encoding="utf-8")
            self.assertEqual(before["sha256"], tool.source_manifest(root)["sha256"])

    def test_source_fingerprint_tracks_checkout_attributes(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            attributes = root / ".gitattributes"
            before = tool.source_manifest(root)
            self.assertIn(".gitattributes", [entry["path"] for entry in before["files"]])
            attributes.write_bytes(b"changed")
            self.assertNotEqual(before["sha256"], tool.source_manifest(root)["sha256"])

    def test_source_fingerprint_tracks_consumer_inputs_after_pack(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            templates = root / "tests" / "PackageSmoke"
            paths = [templates / name for name in (
                "EmbeddingConsumer.cs", "EmbeddingCases.json", "EmbeddingSourceFingerprint.ps1"
            )]
            for path in paths:
                path.write_bytes(b"fixture")
            before = tool.source_manifest(root)
            recorded = {entry["path"] for entry in before["files"]}
            for path in paths:
                with self.subTest(path=path.name):
                    self.assertIn(f"tests/PackageSmoke/{path.name}", recorded)
                    path.write_bytes(b"changed")
                    self.assertNotEqual(before["sha256"], tool.source_manifest(root)["sha256"])
                    path.write_bytes(b"fixture")
                    self.assertEqual(before["sha256"], tool.source_manifest(root)["sha256"])

    def test_source_fingerprint_excludes_generated_outputs_but_detects_source_changes(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_source_fixture(root)
            packages = root / "Directory.Packages.props"
            before = tool.source_manifest(root)["sha256"]
            packages.write_text("changed", encoding="utf-8")
            self.assertNotEqual(before, tool.source_manifest(root)["sha256"])
            packages.write_text("fixture", encoding="utf-8")
            self.assertEqual(before, tool.source_manifest(root)["sha256"])
            (root / "src" / "XRegistry" / "obj").mkdir()
            (root / "src" / "XRegistry" / "obj" / "Generated.cs").write_text("generated", encoding="utf-8")
            (root / "src" / "XRegistry" / "obj" / "project.assets.json").write_text("generated", encoding="utf-8")
            self.assertEqual(before, tool.source_manifest(root)["sha256"])
            (root / "src" / "XRegistry" / "Source.cs").write_text("class Changed {}", encoding="utf-8")
            self.assertNotEqual(before, tool.source_manifest(root)["sha256"])


if __name__ == "__main__":
    unittest.main()
