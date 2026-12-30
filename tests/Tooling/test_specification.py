# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

from __future__ import annotations

import contextlib
import copy
import importlib.util
import io
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock


ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location(
    "specification_tool", ROOT / "eng" / "specification" / "manage.py"
)
assert SPEC is not None and SPEC.loader is not None
tool = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(tool)

# The C JSON scanner applies its own recursion or stack limit, which can exceed
# sys.getrecursionlimit(), so nesting tests use a deeper payload that still fits
# within the JSON byte limit.
NESTING_DEPTH = 200_000
assert 2 * NESTING_DEPTH + 64 < tool.MAX_JSON_BYTES


class RequirementExtractionTests(unittest.TestCase):
    def test_sha256_matches_independent_empty_digest(self) -> None:
        self.assertEqual(
            tool.sha256(b""),
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
        )

    def test_multiline_normative_prose_retains_exact_source_lines(self) -> None:
        text = "# Contract\n\nClients MUST retain\nexact document bytes.\n\n"
        rows = tool.extract_requirements("core/example.md", text, "a" * 64, "core")
        self.assertEqual(len(rows), 1)
        self.assertEqual(rows[0]["text"], "Clients MUST retain exact document bytes.")
        self.assertEqual(rows[0]["strengths"], ["MUST"])
        self.assertEqual(rows[0]["source"]["firstLine"], 3)
        self.assertEqual(rows[0]["source"]["lastLine"], 4)
        self.assertEqual(rows[0]["source"]["section"], "Contract")

    def test_fenced_examples_and_comments_are_not_normative_statements(self) -> None:
        text = (
            "# Contract\n\n```json\n{\"MUST\":\"example\"}\n```\n\n"
            "<!-- MUST NOT count -->\n\nA reader SHOULD verify size.\n"
        )
        rows = tool.extract_requirements("core/example.md", text, "b" * 64, "core")
        self.assertEqual([row["text"] for row in rows], ["A reader SHOULD verify size."])

    def test_table_rows_and_repeated_prose_get_distinct_stable_ids(self) -> None:
        text = (
            "# Contract\n\n| Operation | Rule |\n| --- | --- |\n"
            "| Read | MUST preserve bytes |\n\nA reader MAY cache.\n\nA reader MAY cache.\n"
        )
        rows = tool.extract_requirements("core/example.md", text, "c" * 64, "core")
        self.assertEqual(len(rows), 3)
        self.assertEqual(len({row["id"] for row in rows}), 3)
        shifted = tool.extract_requirements(
            "core/example.md", "\n" + text, "d" * 64, "core"
        )
        self.assertEqual([row["id"] for row in rows], [row["id"] for row in shifted])
        self.assertEqual(rows[0]["strengths"], ["MUST"])
        self.assertEqual(rows[1]["strengths"], ["MAY"])

    def test_negated_strength_is_not_split_into_positive_strength(self) -> None:
        text = "# Contract\n\nA consumer MUST NOT retry and SHOULD NOT guess.\n"
        rows = tool.extract_requirements("example.md", text, "d" * 64, "core")
        self.assertEqual(rows[0]["strengths"], ["MUST NOT", "SHOULD NOT"])

    def test_unclosed_fence_or_comment_rejects_ambiguous_extraction(self) -> None:
        for text in ("# Contract\n```\nMUST be an example\n", "<!-- MUST stay hidden\n"):
            with self.subTest(text=text), self.assertRaises(tool.SpecificationError):
                tool.extract_requirements("example.md", text, "a" * 64, "core")


class ProvenanceAndReviewTests(unittest.TestCase):
    def setUp(self) -> None:
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        self.scope = {
            "schemaVersion": 1,
            "sourceRepository": "https://example.invalid/source",
            "upstreamRepository": "https://example.invalid/upstream",
            "commit": "a" * 40,
            "branch": "main",
            "includesUncommittedChanges": True,
            "baselineManifestSha256": "b" * 64,
            "normative": {"core/example.md": "core"},
            "excludeSuffixes": [".png"],
        }
        self.files = {
            "LICENSE": b"Independent fixture license.\n",
            "core/example.md": b"# Contract\n\nA reader MUST preserve exact bytes.\n",
        }
        self.lock = {
            **{key: value for key, value in self.scope.items() if key != "excludeSuffixes"},
            "corpusPath": tool.CORPUS.as_posix(),
            "fileCount": len(self.files),
            "files": [
                {"path": path, "bytes": len(data), "sha256": tool.sha256(data)}
                for path, data in self.files.items()
            ],
            "excluded": [],
        }
        for path, data in self.files.items():
            destination = self.root / tool.CORPUS / path
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_bytes(data)
        self.write_json(Path("eng/specification/scope.json"), self.scope)
        self.write_json(tool.LOCK, self.lock)

    def write_json(self, relative: Path, document) -> None:
        path = self.root / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(tool.encoded(document))

    def supplemental_obligation(self) -> dict:
        path = "core/example.md"
        return {
            "path": path, "sha256": tool.sha256(self.files[path]), "lines": [3, 3],
            "section": "Contract / Exact retrieval",
            "text": "The reader MUST return exact bytes rather than reserialize the representation.",
        }

    def test_supplemental_obligation_preserves_existing_ids_and_requires_its_own_review(self) -> None:
        baseline = tool.generate_ledger(self.root, self.lock)
        self.write_json(tool.LEDGER, baseline)
        self.write_json(tool.SEMANTIC_OBLIGATIONS, [self.supplemental_obligation()])
        ledger = tool.generate_ledger(self.root, self.lock)
        self.assertEqual(ledger["requirements"][:-1], baseline["requirements"])
        row = ledger["requirements"][-1]
        self.assertTrue(row["id"].startswith("core-semantic-"))
        self.assertEqual(row["source"]["firstLine"], 3)
        self.assertEqual(row["review"]["status"], "unreviewed")
        self.assertEqual(row["implementation"]["status"], "pending")
        scoped = tool.release_status(self.root, ledger, self.lock)["releaseScope"]["totals"]
        self.assertEqual(scoped["requirements"], 2)
        self.assertEqual(scoped["qualificationGaps"], 2)
        self.write_json(tool.LEDGER, ledger)
        (self.root / tool.SEMANTIC_OBLIGATIONS).unlink()
        with self.assertRaisesRegex(tool.SpecificationError, "Existing requirements disappeared"):
            tool.generate_ledger(self.root, self.lock)

    def test_supplemental_obligation_rejects_stale_unknown_or_duplicate_sources(self) -> None:
        entry = self.supplemental_obligation()
        for entries, error in (
            ([{**entry, "sha256": "0" * 64}], "stale, missing, or replaced"),
            ([{**entry, "lines": [3, 4]}], "stale, missing, or replaced"),
            ([{**entry, "path": "LICENSE"}], "active normative source"),
            ([entry, entry], "Duplicate supplemental"),
        ):
            with self.subTest(error=error):
                self.write_json(tool.SEMANTIC_OBLIGATIONS, entries)
                with self.assertRaisesRegex(tool.SpecificationError, error):
                    tool.generate_ledger(self.root, self.lock)

    def test_supplemental_inventory_cannot_change_after_semantic_signoff(self) -> None:
        ledger = tool.generate_ledger(self.root, self.lock)
        self.write_json(tool.LEDGER, {**ledger, "semanticCoverageReviewed": True})
        self.write_json(tool.SEMANTIC_OBLIGATIONS, [self.supplemental_obligation()])
        with self.assertRaisesRegex(tool.SpecificationError, "Supplemental obligations changed"):
            tool.generate_ledger(self.root, self.lock)

    def test_release_selection_rejects_stale_supplemental_inventory(self) -> None:
        baseline = tool.generate_ledger(self.root, self.lock)
        entry = self.supplemental_obligation()
        self.write_json(tool.SEMANTIC_OBLIGATIONS, [entry])
        current = tool.generate_ledger(self.root, self.lock)
        self.assertEqual(len(list(tool.selected_release_rows(self.root, current, self.lock))), 2)
        with self.assertRaisesRegex(tool.SpecificationError, "supplemental obligation inventory"):
            list(tool.selected_release_rows(self.root, baseline, self.lock))
        self.write_json(tool.SEMANTIC_OBLIGATIONS, [{**entry, "section": "Contract / Revised section"}])
        with self.assertRaisesRegex(tool.SpecificationError, "supplemental obligation inventory"):
            list(tool.selected_release_rows(self.root, current, self.lock))

    def test_supplemental_inventory_rejects_duplicate_provenance_fields(self) -> None:
        entry = self.supplemental_obligation()
        self.write_json(tool.SEMANTIC_OBLIGATIONS, [entry])
        path = self.root / tool.SEMANTIC_OBLIGATIONS
        path.write_bytes(path.read_bytes().replace(b'"path":', b'"path": "other.md", "path":'))
        with self.assertRaisesRegex(tool.SpecificationError, "Duplicate JSON key: path"):
            tool.generate_ledger(self.root, self.lock)

    def test_supplemental_obligation_follows_the_selected_normative_source(self) -> None:
        data = b"# Successor\n\nThe record contains a payload and its checksum.\n"
        self.pin_baseline_successor("normative", data)
        lock = tool.verify_corpus(self.root)
        entry = self.supplemental_obligation()
        self.write_json(tool.SEMANTIC_OBLIGATIONS, [entry])
        with self.assertRaisesRegex(tool.SpecificationError, "active normative source"):
            tool.generate_ledger(self.root, lock)

        successor = tool.SUCCESSOR_CORPUS / "pr571" / entry["path"]
        self.write_json(tool.SEMANTIC_OBLIGATIONS, [
            {**entry, "path": successor.as_posix(), "sha256": tool.sha256(data),
             "text": "The reader MUST verify the payload checksum."}
        ])
        ledger = tool.generate_ledger(self.root, lock)
        selected = list(tool.selected_release_rows(self.root, ledger, lock))
        row, = [row for row in selected if row["source"]["path"] == successor.as_posix()]
        self.assertEqual(row["source"]["sourceId"], "pr571")
        self.assertEqual(row["source"]["originalPath"], entry["path"])

    def test_verified_json_reads_are_bounded_before_hashing(self) -> None:
        path = self.root / "bounded.json"
        path.write_bytes(b"{}")
        stream = mock.MagicMock()
        stream.__enter__.return_value = stream
        stream.read.return_value = b"x" * 9
        with mock.patch.object(tool, "MAX_JSON_BYTES", 8), \
                mock.patch.object(Path, "open", return_value=stream):
            with self.assertRaisesRegex(tool.SpecificationError, "JSON byte limit exceeded"):
                tool.read_verified_json(path, tool.sha256(b"{}"), "changed")
        stream.read.assert_called_once_with(9)

    def test_verified_json_preserves_inclusive_limit_and_duplicate_key_rejection(self) -> None:
        path = self.root / "bounded.json"
        path.write_bytes(b"{}")
        with mock.patch.object(tool, "MAX_JSON_BYTES", 2):
            self.assertEqual(tool.read_verified_json(path, tool.sha256(b"{}"), "changed"), {})
        with mock.patch.object(tool, "MAX_JSON_BYTES", 1):
            with self.assertRaisesRegex(tool.SpecificationError, "JSON byte limit exceeded"):
                tool.read_verified_json(path, tool.sha256(b"{}"), "changed")
        duplicate = b'{"value":1,"value":2}'
        path.write_bytes(duplicate)
        with self.assertRaisesRegex(tool.SpecificationError, "Duplicate JSON key"):
            tool.read_verified_json(path, tool.sha256(duplicate), "changed")

    def test_verified_json_reports_parser_nesting_limit(self) -> None:
        depth = NESTING_DEPTH
        data = b"[" * depth + b"0" + b"]" * depth
        path = self.root / "nested.json"
        path.write_bytes(data)
        with self.assertRaisesRegex(tool.SpecificationError, "JSON nesting exceeds"):
            tool.read_verified_json(path, tool.sha256(data), "changed")

    def test_json_reports_integer_conversion_limit(self) -> None:
        with mock.patch.object(tool.json, "loads", side_effect=ValueError("integer conversion limit")):
            with self.assertRaisesRegex(tool.SpecificationError, "JSON number exceeds"):
                tool.parse_json_bytes(b"0")

    def test_verify_reports_parser_nesting_limit_without_traceback(self) -> None:
        depth = NESTING_DEPTH
        path = self.root / "eng" / "specification" / "scope.json"
        path.write_bytes(b"[" * depth + b"0" + b"]" * depth)
        stderr = io.StringIO()
        with mock.patch.object(tool, "ROOT", self.root), contextlib.redirect_stderr(stderr):
            status = tool.main(["verify"])
        self.assertEqual(status, 1)
        self.assertIn("Specification error: JSON nesting exceeds", stderr.getvalue())

    def test_verified_json_parses_checked_bytes_when_path_is_temporarily_replaced(self) -> None:
        path = self.root / "snapshot.json"
        original = b'{"value":"original"}'
        replacement = b'{"value":"replacement"}'
        path.write_bytes(original)
        expected = tool.sha256(original)
        digest = tool.sha256
        parse = tool.parse_json_bytes
        swapped = False

        def replace_after_hash(data: bytes) -> str:
            nonlocal swapped
            result = digest(data)
            if not swapped:
                path.write_bytes(replacement)
                swapped = True
            return result

        def restore_before_parse(data: bytes):
            path.write_bytes(original)
            return parse(data)

        with mock.patch.object(tool, "sha256", side_effect=replace_after_hash), \
                mock.patch.object(tool, "parse_json_bytes", side_effect=restore_before_parse):
            document = tool.read_verified_json(path, expected, "changed")
        self.assertTrue(swapped)
        self.assertEqual(document, {"value": "original"})

    def test_verify_source_bounds_reads_and_rejects_size_changes(self) -> None:
        path = self.root / "bounded-source"
        data = b"abc"
        entry = {"bytes": len(data), "sha256": tool.sha256(data)}
        path.write_bytes(data)
        self.assertEqual(tool.verify_source(self.root, path.name, entry), data)
        for changed in (b"ab", b"abcd"):
            with self.subTest(data=changed):
                path.write_bytes(changed)
                with self.assertRaisesRegex(tool.SpecificationError, "size mismatch"):
                    tool.verify_source(self.root, path.name, entry)
        path.write_bytes(b"")
        self.assertEqual(
            tool.verify_source(self.root, path.name, {"bytes": 0, "sha256": tool.sha256(b"")}),
            b"",
        )
        path.write_bytes(data)
        stream = mock.MagicMock()
        stream.__enter__.return_value = stream
        stream.read.return_value = b"abcd"
        with mock.patch.object(Path, "open", return_value=stream):
            with self.assertRaisesRegex(tool.SpecificationError, "size mismatch"):
                tool.verify_source(self.root, path.name, entry)
        stream.read.assert_called_once_with(len(data) + 1)

    def pin_successors(self) -> dict:
        files = {
            "LICENSE": (b"Independent successor license.\n", "license", "license"),
            "workingdrafts/bindings/opcua.md": (
                b"# Contract\n\nA reader MUST verify exact bytes.\n", "normative", "opcua"),
            "design.md": (b"# Proposal\n\nA publisher MUST retain its counter.\n", "informative", "wot"),
            "model.json": (b'{"groups":{}}\n', "artifact", "wot"),
        }
        entries = []
        for path, (data, kind, owner) in files.items():
            target = self.root / tool.SUCCESSOR_CORPUS / "pr571" / path
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
            entries.append({"path": path, "bytes": len(data), "sha256": tool.sha256(data),
                            "kind": kind, "owner": owner})
        manifest = {
            "schemaVersion": 1,
            "sources": [{"id": "pr571", "repository": "https://github.com/xregistry/spec",
                         "commit": "c" * 40, "status": "working-draft", "files": entries}],
            "composition": [
                {"source": "pr571", "path": "workingdrafts/bindings/opcua.md", "role": "normative"},
                {"source": "pr571", "path": "design.md", "role": "selected-design"},
                {"source": "pr571", "path": "model.json", "role": "review-only"},
                {"source": "pr571", "path": "LICENSE", "role": "review-only"},
            ],
        }
        self.write_successors(manifest)
        return manifest

    def write_successors(self, manifest: dict) -> None:
        self.write_json(tool.SUCCESSORS, manifest)
        digest = tool.sha256((self.root / tool.SUCCESSORS).read_bytes())
        self.scope["successorsSha256"] = digest
        self.lock["successorsSha256"] = digest
        self.write_json(Path("eng/specification/scope.json"), self.scope)
        self.write_json(tool.LOCK, self.lock)

    def pin_baseline_successor(self, role: str, data: bytes) -> dict:
        manifest = self.pin_successors()
        path = "core/example.md"
        target = self.root / tool.SUCCESSOR_CORPUS / "pr571" / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        manifest["sources"][0]["files"].append({
            "path": path,
            "bytes": len(data),
            "sha256": tool.sha256(data),
            "kind": "informative" if role == "selected-design" else "normative",
            "owner": "core",
        })
        manifest["composition"].append({"source": "pr571", "path": path, "role": role})
        self.write_successors(manifest)
        return manifest

    def qualify_successor_rows(self, ledger: dict) -> None:
        evidence = []
        for framework in tool.FRAMEWORKS:
            for rid in tool.RIDS:
                path = Path(f"{framework}-{rid}.json")
                receipt = {
                    "schemaVersion": 1,
                    "framework": framework,
                    "rid": rid,
                    "nativeExecutable": True,
                    "passedTestIds": ["SelectedSourceTest"],
                    "failedTestIds": [],
                    "skippedTestIds": [],
                }
                self.write_json(path, receipt)
                evidence.append({
                    "framework": framework,
                    "rid": rid,
                    "report": path.as_posix(),
                    "sha256": tool.sha256((self.root / path).read_bytes()),
                })
        for row in ledger["requirements"]:
            if row["source"]["path"] == "core/example.md":
                continue
            row["review"] = {"status": "reviewed", "note": "Selected source fixture.", "roles": ["client"]}
            row["implementation"] = {
                "status": "qualified",
                "testIds": ["SelectedSourceTest"],
                "nativeEvidence": [dict(item) for item in evidence],
            }
        ledger["semanticCoverageReviewed"] = True

    def test_successors_append_source_qualified_unreviewed_obligations_without_rewriting_history(self) -> None:
        original = tool.generate_ledger(self.root, self.lock)
        original["requirements"][0]["review"] = {
            "status": "reviewed", "note": "Historical source only.", "roles": ["client"]}
        self.write_json(tool.LEDGER, original)
        self.pin_successors()
        verified = tool.verify_corpus(self.root)
        ledger = tool.generate_ledger(self.root, verified)
        self.assertEqual(ledger["requirements"][0], original["requirements"][0])
        self.assertEqual(len(ledger["requirements"]), 3)
        for row in ledger["requirements"][1:]:
            self.assertEqual(row["review"]["status"], "unreviewed")
            self.assertEqual(row["implementation"], {"status": "pending", "testIds": [], "nativeEvidence": []})
            self.assertEqual(row["source"]["commit"], "c" * 40)
            self.assertEqual(row["source"]["repository"], "https://github.com/xregistry/spec")
        self.assertEqual(ledger["requirements"][1]["source"]["status"], "working-draft")
        self.assertEqual(ledger["requirements"][2]["source"]["role"], "selected-design")
        status = tool.accounting(ledger, verified)
        self.assertEqual(status["historicalRequirements"], 1)
        self.assertEqual(status["successorRequirements"], 2)
        self.assertEqual(status["successorInventory"],
                         {"pinnedFiles": 4, "normativeDocuments": 1,
                          "selectedDesignDocuments": 1, "reviewOnlyDocuments": 2})

    def test_successor_manifest_requires_scope_pin_and_matching_lock(self) -> None:
        self.pin_successors()
        scope = dict(self.scope)
        del scope["successorsSha256"]
        with self.assertRaisesRegex(tool.SpecificationError, "scope-pinned"):
            tool.successor_sources(self.root, scope)
        self.lock["successorsSha256"] = "f" * 64
        self.write_json(tool.LOCK, self.lock)
        with self.assertRaisesRegex(tool.SpecificationError, "lock/scope mismatch"):
            tool.verify_corpus(self.root)
        (self.root / tool.SUCCESSORS).write_bytes(b"{}")
        with self.assertRaisesRegex(tool.SpecificationError, "manifest is missing or changed"):
            tool.successor_sources(self.root, self.scope)

    def test_successor_manifest_cannot_change_between_hash_and_parse(self) -> None:
        manifest = self.pin_successors()
        path = self.root / tool.SUCCESSORS
        original = path.read_bytes()
        altered = copy.deepcopy(manifest)
        altered["composition"][0]["role"] = "review-only"
        replacement = tool.encoded(altered)
        digest = tool.sha256
        swapped = False

        def replace_after_hash(data: bytes) -> str:
            nonlocal swapped
            result = digest(data)
            if data == original and not swapped:
                path.write_bytes(replacement)
                swapped = True
            return result

        with mock.patch.object(tool, "sha256", side_effect=replace_after_hash):
            with self.assertRaisesRegex(tool.SpecificationError, "manifest is missing or changed"):
                tool.successor_sources(self.root, self.scope)
        self.assertTrue(swapped)
        self.assertEqual(path.read_bytes(), replacement)

    def test_ledger_rechecks_successor_bytes_after_manifest_verification(self) -> None:
        self.pin_successors()
        lock = tool.verify_corpus(self.root)
        path = self.root / tool.SUCCESSOR_CORPUS / "pr571" / "workingdrafts/bindings/opcua.md"
        original = path.read_bytes()
        replacement = original.replace(b"verify", b"forget")
        self.assertNotEqual(original, replacement)
        self.assertEqual(len(original), len(replacement))
        get_sources = tool.successor_sources

        def replace_after_verification(root: Path, scope: dict):
            selected = get_sources(root, scope)
            path.write_bytes(replacement)
            return selected

        with mock.patch.object(tool, "successor_sources", side_effect=replace_after_verification):
            with self.assertRaisesRegex(tool.SpecificationError, "Source hash mismatch"):
                tool.generate_ledger(self.root, lock)
        self.assertEqual(path.read_bytes(), replacement)

    def test_successor_source_bytes_license_and_unlisted_files_fail_closed(self) -> None:
        manifest = self.pin_successors()
        target = self.root / tool.SUCCESSOR_CORPUS / "pr571" / "design.md"
        original = target.read_bytes()
        target.write_bytes(b"tampered")
        with self.assertRaisesRegex(tool.SpecificationError, "missing or changed"):
            tool.verify_corpus(self.root)
        target.write_bytes(original)
        extra = target.parent / "unlisted.json"
        extra.write_bytes(b"{}")
        with self.assertRaisesRegex(tool.SpecificationError, "unlisted"):
            tool.verify_corpus(self.root)
        extra.unlink()
        manifest["sources"][0]["files"] = [
            item for item in manifest["sources"][0]["files"] if item["path"] != "LICENSE"]
        self.write_successors(manifest)
        with self.assertRaisesRegex(tool.SpecificationError, "license is missing"):
            tool.verify_corpus(self.root)

    def test_successor_provenance_rejects_moving_refs_unsafe_paths_and_duplicate_records(self) -> None:
        manifest = self.pin_successors()
        changes = [
            ("commit", "main"), ("repository", "https://example.invalid/spec"),
            ("id", "../outside"), ("status", "accepted"),
        ]
        for key, value in changes:
            with self.subTest(key=key):
                invalid = copy.deepcopy(manifest)
                invalid["sources"][0][key] = value
                self.write_successors(invalid)
                with self.assertRaises(tool.SpecificationError):
                    tool.verify_corpus(self.root)
        for entry in (
            {**manifest["sources"][0]["files"][0], "path": "../LICENSE"},
            {**manifest["sources"][0]["files"][0], "bytes": True},
            {**manifest["sources"][0]["files"][0], "sha256": "bad"},
        ):
            with self.subTest(entry=entry):
                invalid = copy.deepcopy(manifest)
                invalid["sources"][0]["files"][0] = entry
                self.write_successors(invalid)
                with self.assertRaises(tool.SpecificationError):
                    tool.verify_corpus(self.root)
        duplicate = copy.deepcopy(manifest)
        duplicate["sources"][0]["files"].append(dict(duplicate["sources"][0]["files"][0]))
        self.write_successors(duplicate)
        with self.assertRaises(tool.SpecificationError):
            tool.verify_corpus(self.root)

    def test_successor_composition_rejects_unknown_duplicate_and_informative_normative_selections(self) -> None:
        manifest = self.pin_successors()
        for selection in (
            {"source": "unknown", "path": "design.md", "role": "selected-design"},
            {"source": "pr571", "path": "design.md", "role": "normative"},
            {"source": "pr571", "path": "model.json", "role": "selected-design"},
            dict(manifest["composition"][0]),
        ):
            with self.subTest(selection=selection):
                invalid = copy.deepcopy(manifest)
                invalid["composition"].append(selection)
                self.write_successors(invalid)
                with self.assertRaises(tool.SpecificationError):
                    tool.verify_corpus(self.root)

    def test_successor_review_only_sources_do_not_become_normative_obligations(self) -> None:
        manifest = self.pin_successors()
        manifest["composition"][1]["role"] = "review-only"
        self.write_successors(manifest)
        ledger = tool.generate_ledger(self.root, tool.verify_corpus(self.root))
        self.assertEqual(len(ledger["requirements"]), 2)
        self.assertFalse(any(row["owner"] == "wot" for row in ledger["requirements"]))

    def test_successor_composition_requires_explicit_disposition_for_every_file(self) -> None:
        manifest = self.pin_successors()
        manifest["composition"].pop()
        self.write_successors(manifest)
        with self.assertRaisesRegex(tool.SpecificationError, "explicit composition role"):
            tool.verify_corpus(self.root)

    def test_selected_successor_blocks_retain_full_document_provenance(self) -> None:
        manifest = self.pin_successors()
        selection = manifest["composition"][0]
        path = self.root / tool.SUCCESSOR_CORPUS / selection["source"] / selection["path"]
        data = path.read_bytes() + b"\nA publisher MUST preserve the lineage.\n"
        path.write_bytes(data)
        manifest["sources"][0]["files"][1].update(bytes=len(data), sha256=tool.sha256(data))
        selection.update(role="review-only", selectedBlocks=[[5, 5]])
        self.write_successors(manifest)
        ledger = tool.generate_ledger(self.root, tool.verify_corpus(self.root))
        selected = [row for row in ledger["requirements"] if row["owner"] == "opcua"]
        self.assertEqual(len(selected), 1)
        row = selected[0]
        self.assertEqual(row["text"], "A publisher MUST preserve the lineage.")
        self.assertEqual(row["source"]["section"], "Contract")
        self.assertEqual(row["source"]["role"], "selected-clause")
        self.assertEqual(row["source"]["sha256"], tool.sha256(data))
        self.assertEqual(row["source"]["firstLine"], 5)

        self.write_json(tool.LEDGER, ledger)
        del selection["selectedBlocks"]
        self.write_successors(manifest)
        lock = tool.verify_corpus(self.root)
        with self.assertRaisesRegex(tool.SpecificationError, "Existing requirements disappeared"):
            tool.generate_ledger(self.root, lock)
        revised = tool.generate_ledger(self.root, lock, retire_superseded=True)
        archive = tool.read_json(self.root / revised["supersededReviews"][-1]["file"])
        self.assertEqual(archive["requirements"], [row])

    def test_selected_successor_blocks_reject_partial_or_competing_ranges(self) -> None:
        manifest = self.pin_successors()
        for role, blocks in (
            ("normative", [[3, 3]]),
            ("review-only", [[3, 3], [3, 4]]),
            ("review-only", [[2, 3]]),
            ("review-only", [[4, 4]]),
        ):
            with self.subTest(role=role, blocks=blocks):
                manifest["composition"][0].update(role=role, selectedBlocks=blocks)
                self.write_successors(manifest)
                with self.assertRaisesRegex(tool.SpecificationError, "[Ss]elected block"):
                    tool.generate_ledger(self.root, tool.verify_corpus(self.root))

    def test_exact_clause_replacement_archives_only_the_target_and_preserves_its_evidence(self) -> None:
        manifest = self.pin_successors()
        original = manifest["composition"][0]
        path = original["path"]
        old_path = self.root / tool.SUCCESSOR_CORPUS / original["source"] / path
        old_data = old_path.read_bytes() + b"\nA reader MUST preserve other retained metadata.\n"
        old_path.write_bytes(old_data)
        manifest["sources"][0]["files"][1].update(bytes=len(old_data), sha256=tool.sha256(old_data))
        self.write_successors(manifest)
        ledger = tool.generate_ledger(self.root, tool.verify_corpus(self.root))
        old, retained = [row for row in ledger["requirements"] if row["source"].get("originalPath") == path]
        old["review"].update(status="reviewed", note="Preserve this independent review.", roles=["client"])
        self.write_json(tool.LEDGER, ledger)

        updated = {"id": "pr-next", "repository": "https://github.com/xregistry/spec",
                   "commit": "d" * 40, "status": "working-draft", "files": []}
        for name, kind, owner, data in (
            (path, "normative", "opcua", b"# Contract\n\nA reader MUST verify exact bytes and their length.\n"),
            ("LICENSE", "license", "license", b"Independent successor license.\n"),
        ):
            target = self.root / tool.SUCCESSOR_CORPUS / updated["id"] / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
            updated["files"].append({"path": name, "bytes": len(data), "sha256": tool.sha256(data),
                                     "kind": kind, "owner": owner})
        manifest["sources"].append(updated)
        selection = {"source": updated["id"], "path": path, "role": "review-only", "selectedBlocks": [[3, 3]],
                     "replaces": [{"source": original["source"], "old": [3, 3], "new": [3, 3]}]}
        manifest["composition"].extend([selection, {"source": updated["id"], "path": "LICENSE", "role": "review-only"}])
        self.write_successors(manifest)
        lock = tool.verify_corpus(self.root)
        with self.assertRaisesRegex(tool.SpecificationError, "Existing requirements disappeared"):
            tool.generate_ledger(self.root, lock)
        revised = tool.generate_ledger(self.root, lock, retire_superseded=True)
        archive = tool.read_json(self.root / revised["supersededReviews"][-1]["file"])
        self.assertEqual(archive["requirements"], [old])
        self.assertIn(retained, revised["requirements"])
        selected = next(row for row in revised["requirements"] if row["source"].get("sourceId") == updated["id"])
        self.assertEqual(selected["source"]["role"], "selected-clause")
        self.assertEqual(selected["review"]["status"], "unreviewed")

        for bad in ([2, 3], [4, 4]):
            with self.subTest(bad=bad):
                selection["replaces"][0]["old"] = bad
                self.write_successors(manifest)
                with self.assertRaisesRegex(tool.SpecificationError, "replaced block"):
                    tool.generate_ledger(self.root, tool.verify_corpus(self.root), retire_superseded=True)

    def test_successor_composition_change_invalidates_completed_semantic_review(self) -> None:
        self.pin_successors()
        ledger = tool.generate_ledger(self.root, tool.verify_corpus(self.root))
        ledger["semanticCoverageReviewed"] = True
        self.write_json(tool.LEDGER, ledger)
        manifest = tool.read_json(self.root / tool.SUCCESSORS)
        manifest["composition"][1]["role"] = "review-only"
        self.write_successors(manifest)
        with self.assertRaisesRegex(tool.SpecificationError, "repeat semantic coverage review"):
            tool.generate_ledger(self.root, tool.verify_corpus(self.root))

    def test_successor_freeze_is_idempotent_and_refuses_overwriting_evidence(self) -> None:
        manifest = self.pin_successors()
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        sources = copy.deepcopy(manifest["sources"])
        for source in sources:
            for entry in source["files"]:
                entry["role"] = next((item["role"] for item in manifest["composition"]
                                      if item["source"] == source["id"] and item["path"] == entry["path"]),
                                     "review-only")

        def acquire(source, entry):
            path = self.root / tool.SUCCESSOR_CORPUS / source["id"] / entry["path"]
            return source, entry, path.read_bytes()

        with mock.patch.object(freezer, "sources", return_value=sources), \
                mock.patch.object(freezer, "acquire", side_effect=acquire):
            freezer.freeze(self.root)
            before = (self.root / tool.SUCCESSORS).read_bytes()
            freezer.freeze(self.root)
            self.assertEqual((self.root / tool.SUCCESSORS).read_bytes(), before)
            self.assertEqual(tool.verify_corpus(self.root)["successorInventory"]["pinnedFiles"], 4)

            later = copy.deepcopy(sources[0])
            later.update(id="later", commit="d" * 40)
            for entry in later["files"]:
                entry.update(retainedFrom="pr571", role="review-only")

            def changed_head(source, entry):
                if source["id"] == "later" and entry["path"] == "model.json":
                    return source, entry, b"changed model"
                return source, entry, acquire(sources[0], entry)[2]

            with mock.patch.object(freezer, "sources", return_value=[*sources, later]), \
                    mock.patch.object(freezer, "acquire", side_effect=changed_head):
                with self.assertRaisesRegex(freezer.tool.SpecificationError, "differs at the new head"):
                    freezer.freeze(self.root)
            self.assertEqual((self.root / tool.SUCCESSORS).read_bytes(), before)
            self.assertFalse((self.root / tool.SUCCESSOR_CORPUS / "later").exists())

        def changed_acquisition(source, entry):
            return source, entry, b"changed bytes"

        with mock.patch.object(freezer, "sources", return_value=sources), \
                mock.patch.object(freezer, "acquire", side_effect=changed_acquisition):
            with self.assertRaisesRegex(freezer.tool.SpecificationError, "Refusing to overwrite"):
                freezer.freeze(self.root)
        self.assertEqual((self.root / tool.SUCCESSORS).read_bytes(), before)
        self.assertEqual(tool.verify_corpus(self.root)["successorInventory"]["pinnedFiles"], 4)

    def test_shared_successor_bytes_require_matching_revisions_and_a_single_clause_source(self) -> None:
        manifest = self.pin_successors()
        previous = manifest["sources"][0]
        shared = [{**entry, "retainedFrom": previous["id"]} for entry in previous["files"]]
        manifest["sources"].append({**previous, "id": "later", "commit": "d" * 40, "files": shared})
        manifest["composition"].extend({"source": "later", "path": entry["path"], "role": "review-only"}
                                       for entry in shared)
        self.write_successors(manifest)
        selected = tool.successor_sources(self.root, self.scope)
        self.assertEqual({item["file"] for item in selected if item["commit"] == "d" * 40},
                         {item["file"] for item in selected if item["commit"] == "c" * 40})
        for change in ({"sha256": "a" * 64}, {"retainedFrom": "missing"}, {"owner": "other"}):
            with self.subTest(change=change), mock.patch.dict(shared[1], change):
                self.write_successors(manifest)
                with self.assertRaisesRegex(tool.SpecificationError, "match the earlier source"):
                    tool.successor_sources(self.root, self.scope)
        manifest["composition"][0]["role"] = "review-only"
        manifest["composition"][5]["role"] = "normative"
        self.write_successors(manifest)
        with self.assertRaisesRegex(tool.SpecificationError, "second clause identity"):
            tool.successor_sources(self.root, self.scope)

    def test_w25_successor_retains_prior_sources_and_explicitly_selects_reconciled_documents(self) -> None:
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        sources = {source["id"]: source for source in freezer.historical_sources()}
        self.assertTrue({
            "upstream-4a7e7f5e", "pr571-811de7d2", "pr571-514f6eac",
            "pr715-5f9d0134", "pr716-9613f002", "upstream-d290b1ec", "pr571-d757328e",
            "pr571-f69085fb", "pr571-a1da400e", "pr677-b0d2d817", "pr686-9e103e2b",
            "pr571-ab91328d", "pr571-890b4a62", "upstream-801aaf21", "pr571-aafe5b18",
            "pr571-2c460f9a", "pr571-da752b20", "pr571-b9fcc009", "upstream-c196b8c4",
        }.issubset(sources))
        prior = sources["pr571-811de7d2"]
        current = sources["pr571-514f6eac"]
        self.assertEqual(prior["commit"], "811de7d20711dd3edc8c676ae634adebee235188")
        self.assertEqual(current["commit"], "514f6eacd6297821e949dcb81a03e2943f5cb88e")
        expected = {
            "workingdrafts/models/wot/spec.md": "review-only",
            "workingdrafts/publication/spec.md": "review-only",
            "workingdrafts/publication/design/design.md": "selected-design",
        }
        old_roles = {entry["path"]: entry["role"] for entry in prior["files"]}
        new_roles = {entry["path"]: entry["role"] for entry in sources["pr571-d757328e"]["files"]}
        self.assertTrue(all(entry["role"] == "review-only" for entry in current["files"]))
        for path in expected:
            self.assertEqual(old_roles[path], "review-only", path)
            self.assertEqual(new_roles[path], expected[path], path)
        self.assertEqual(old_roles["workingdrafts/models/wot/model.json"], "review-only")
        self.assertEqual(old_roles["workingdrafts/bindings/oci.md"], "review-only")
        self.assertEqual(new_roles["workingdrafts/bindings/oci.md"], "review-only")
        self.assertEqual(sources["upstream-d290b1ec"]["commit"], freezer.CURRENT_MERGED)
        self.assertEqual(sources["pr571-d757328e"]["commit"], freezer.CURRENT_DRAFT)
        self.assertEqual(new_roles["workingdrafts/models/wot/samples/cloudevents.json"], "review-only")
        selected_wot = sources["pr571-890b4a62"]
        self.assertEqual(selected_wot["commit"], freezer.CLOUD_EVENT_VIEW)
        self.assertEqual({(entry["path"], entry["role"]) for entry in selected_wot["files"]}, {
            ("workingdrafts/models/wot/spec.md", "normative"), ("LICENSE", "review-only"),
        })
        compatibility = sources["pr677-b0d2d817"]
        self.assertEqual(compatibility["commit"], "b0d2d81777dace4361227a9c37ddf5cd6629a563")
        self.assertEqual({(entry["path"], entry["role"]) for entry in compatibility["files"]}, {
            ("core/spec.md", "review-only"), ("LICENSE", "review-only"),
        })
        events = sources["pr686-9e103e2b"]
        self.assertEqual(events["commit"], "9e103e2be4de6a7d90630bd2b346e4d08c029cf1")
        self.assertEqual({(entry["path"], entry["role"]) for entry in events["files"]}, {
            ("core/events.md", "review-only"), ("LICENSE", "review-only"),
        })

    def test_alignment_intake_activates_only_explicitly_selected_documents(self) -> None:
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        sources = {source["id"]: source for source in freezer.sources()}
        locked = tool.successor_sources(ROOT, tool.load_scope(ROOT))
        self.assertEqual(set(freezer.PROPOSALS), {571, 715, 716, 723, 796, 827, 859, 860, *range(863, 874)})
        self.assertEqual({entry["commit"] for entry in locked if entry["sourceId"] in
                          {f"pr{number}-{sha[:8]}" for number, sha in freezer.PROPOSALS.items()}},
                         set(freezer.PROPOSALS.values()))
        active = {
            "upstream-04cfc2b2": {"endpoint/spec.md", "pagination/spec.md"},
            "pr571-351e3fb1": {
                "workingdrafts/publication/spec.md",
                *(f"workingdrafts/models/{domain}/spec.md" for domain in ("openusd", "wot")),
                *(f"workingdrafts/bindings/{binding}.md" for binding in
                  ("file", "git", "oci", "mapping", "http-federation", "mqtt")),
            },
            "pr571-e1584f3b": {
                "workingdrafts/federation/spec.md", "workingdrafts/bindings/opcua.md",
                "workingdrafts/models/registry/spec.md",
            },
            "pr715-e86c3b4c": {"workingdrafts/models/api/spec.md"},
            "pr716-832c7f9a": {"workingdrafts/models/media-endpoints.md"},
            "pr723-6721bb38": {"schema/spec.md", "cloudevents/spec.md"},
            "pr796-88c92f9a": {"workingdrafts/models/descriptor/spec.md"},
            "pr860-996c62d1": {"core/events.md", "core/model.md"},
            "pr866-57a35ee0": {"message/spec.md"},
            "pr873-cbce9e42": {"core/spec.md", "core/http.md"},
        }
        self.assertEqual({(item["sourceId"], item["path"]) for item in locked if item["role"] == "normative"},
                         {(key, path) for key, paths in active.items() for path in paths})
        for source_id, source in sources.items():
            with self.subTest(source=source_id):
                expected = {entry["path"]: entry["role"] for entry in source["files"]}
                self.assertEqual({entry["path"]: entry["role"] for entry in locked if entry["sourceId"] == source_id},
                                 expected)
                self.assertEqual({entry["path"]: entry["selectedBlocks"] for entry in sources[source_id]["files"]
                                  if "selectedBlocks" in entry},
                                 {entry["path"]: entry["selectedBlocks"] for entry in locked
                                  if entry["sourceId"] == source_id and "selectedBlocks" in entry})
        self.assertEqual({(entry["sourceId"], entry["path"]): entry["excludedBlocks"] for entry in locked
                          if "excludedBlocks" in entry}, {
            ("pr873-cbce9e42", "core/spec.md"): [(1101, 1109), (2214, 2215), (4375, 4375), (4376, 4376)],
            ("pr873-cbce9e42", "core/http.md"): [(431, 434), (435, 438), (1656, 1659), (2107, 2108),
                                                (3427, 3428), (3435, 3436), (3437, 3439)],
            ("pr860-996c62d1", "core/model.md"): [(644, 647)],
            ("pr866-57a35ee0", "message/spec.md"): [(832, 839), (841, 844), (1013, 1017), (1076, 1083),
                                                    (1206, 1211), (1295, 1297), (1305, 1307),
                                                    (1315, 1317), (1338, 1340)],
        })

    def test_frozen_merged_sources_pin_reproduction_inputs_without_replacing_clause_reviews(self) -> None:
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        sources = {source["id"]: source for source in freezer.sources()}
        frozen = sources["upstream-801aaf21"]
        self.assertEqual(frozen["commit"], "801aaf218a3d954c87f5014eb00c37aff93c001b")
        self.assertEqual(frozen["commit"], freezer.FROZEN_MERGED)
        self.assertEqual(frozen["repository"], "https://github.com/xregistry/spec")
        self.assertEqual(frozen["status"], "merged")
        self.assertTrue(all(entry["role"] == "review-only" for entry in frozen["files"]))
        paths = {entry["path"] for entry in frozen["files"]}
        self.assertEqual(paths, {entry["path"] for entry in sources["upstream-d290b1ec"]["files"]} | {
            f"{owner}/schemas/{name}"
            for owner in ("endpoint", "message", "schema", "cloudevents")
            for name in ("document-schema.json", "document-schema.avsc",
                         "document-schema.struct.json", "openapi.json")
        } | {
            "tools/schema-generator.py", "tools/test_schema_generator.py",
            "core/templates/xregistry_openapi_template.json",
        })
        normative = {entry["path"] for entry in sources["upstream-d290b1ec"]["files"]
                     if entry["role"] == "normative"}
        self.assertEqual(normative, set())

    def test_frozen_merged_normative_drift_rejects_before_writing_sources_or_composition(self) -> None:
        manifest = self.pin_successors()
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        sources = copy.deepcopy(manifest["sources"])
        for source in sources:
            for entry in source["files"]:
                entry["role"] = next(item["role"] for item in manifest["composition"]
                                     if item["source"] == source["id"] and item["path"] == entry["path"])
        merged = sources[0]
        merged["status"] = "merged"
        frozen = copy.deepcopy(merged)
        frozen["id"] = "upstream-801aaf21"
        for entry in frozen["files"]:
            entry["role"] = "review-only"
        sources.append(frozen)
        before = (self.root / tool.SUCCESSORS).read_bytes()
        lock_before = (self.root / tool.LOCK).read_bytes()
        scope_before = (self.root / "eng/specification/scope.json").read_bytes()

        def acquire(source, entry):
            path = self.root / tool.SUCCESSOR_CORPUS / merged["id"] / entry["path"]
            data = path.read_bytes()
            if source["id"] == frozen["id"] and entry["kind"] == "normative":
                data += b"\nA changed normative clause MUST be explicitly selected.\n"
            return source, entry, data

        with mock.patch.object(freezer, "sources", return_value=sources), \
                mock.patch.object(freezer, "acquire", side_effect=acquire):
            with self.assertRaisesRegex(freezer.tool.SpecificationError, "Frozen merged normative source differs"):
                freezer.freeze(self.root)
        self.assertFalse((self.root / tool.SUCCESSOR_CORPUS / frozen["id"]).exists())
        self.assertEqual((self.root / tool.SUCCESSORS).read_bytes(), before)
        self.assertEqual((self.root / tool.LOCK).read_bytes(), lock_before)
        self.assertEqual((self.root / "eng/specification/scope.json").read_bytes(), scope_before)

    def test_frozen_merged_normative_bytes_match_the_retained_merged_predecessor(self) -> None:
        records = tool.successor_sources(ROOT, tool.load_scope(ROOT))
        frozen = {entry["path"]: entry for entry in records
                  if entry["sourceId"] == "upstream-801aaf21" and entry["kind"] == "normative"}
        predecessor = {entry["path"]: entry for entry in records
                       if entry["sourceId"] == "upstream-d290b1ec" and entry["kind"] == "normative"}
        self.assertEqual(set(frozen), set(predecessor))
        self.assertEqual(len(predecessor), 9)
        for path, entry in predecessor.items():
            with self.subTest(path=path):
                self.assertEqual(frozen[path]["sha256"], entry["sha256"])
                self.assertEqual(frozen[path]["bytes"], entry["bytes"])
                self.assertEqual((ROOT / frozen[path]["file"]).read_bytes(),
                                 (ROOT / entry["file"]).read_bytes())

    def test_frozen_merged_generator_reproduces_every_selected_domain_schema(self) -> None:
        source = ROOT / tool.SUCCESSOR_CORPUS / "upstream-801aaf21"
        formats = {
            "json-schema": "document-schema.json",
            "json-structure": "document-schema.struct.json",
            "avro-schema": "document-schema.avsc",
            "openapi": "openapi.json",
        }
        for owner in ("endpoint", "message", "schema", "cloudevents"):
            models = ("endpoint", "message", "schema") if owner == "cloudevents" else (owner,)
            for format_name, filename in formats.items():
                with self.subTest(owner=owner, format=format_name):
                    output = self.root / f"{owner}-{filename}"
                    arguments = [sys.executable, "-B", str(source / "tools/schema-generator.py"),
                                 "--type", format_name, "--output", str(output)]
                    if format_name in ("json-schema", "json-structure"):
                        arguments.extend([
                            "--schema-id",
                            f"https://xregistry.io/xreg/xregistryspecs/{owner}-v1/schemas/{filename}",
                        ])
                    if format_name == "json-structure":
                        schema_name = "CloudEvents" if owner == "cloudevents" else owner.title()
                        arguments.extend(["--schema-name", f"{schema_name}RegistryDocument"])
                    arguments.extend(str(Path(model) / "model.json") for model in models)
                    result = subprocess.run(arguments, cwd=source, capture_output=True,
                                            text=True, timeout=30)
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertEqual(tool.read_json(output),
                                     tool.read_json(source / owner / "schemas" / filename))

    def test_pinned_avro_proposal_reproduces_all_four_domain_schemas(self) -> None:
        retained = ROOT / tool.SUCCESSOR_CORPUS
        previous = retained / "upstream-801aaf21"
        merged = retained / "upstream-4165ba00"
        proposal = retained / "pr789-de406279"
        models = {
            "endpoint": previous / "endpoint/model.json",
            "message": merged / "message/model.json",
            "schema": previous / "schema/model.json",
        }
        for owner in (*models, "cloudevents"):
            with self.subTest(owner=owner):
                inputs = tuple(models.values()) if owner == "cloudevents" else (models[owner],)
                output = self.root / f"{owner}.avsc"
                result = subprocess.run(
                    [sys.executable, "-B", str(proposal / "tools/schema-generator.py"),
                     "--type", "avro-schema", "--output", str(output), *map(str, inputs)],
                    cwd=retained, capture_output=True, text=True, timeout=30,
                )
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(tool.read_json(output),
                                 tool.read_json(proposal / owner / "schemas/document-schema.avsc"))

    def test_pinned_descriptor_avro_reproduces_nullable_optional_fields(self) -> None:
        proposal = ROOT / tool.SUCCESSOR_CORPUS / "pr796-2791038c"
        descriptor = proposal / "workingdrafts/models/descriptor"
        output = self.root / "descriptor.avsc"
        result = subprocess.run(
            [sys.executable, "-B", str(proposal / "tools/schema-generator.py"),
             "--type", "avro-schema", "--avro-nullable-optionals", "--output", str(output),
             str(descriptor / "model.json")],
            cwd=proposal, capture_output=True, text=True, timeout=30,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(tool.read_json(output),
                         tool.read_json(descriptor / "schemas/document-schema.avsc"))

    def test_pinned_descriptor_artifact_drift_is_reproducible(self) -> None:
        retained = ROOT / tool.SUCCESSOR_CORPUS
        proposal = retained / "pr796-2791038c"
        descriptor = proposal / "workingdrafts/models/descriptor"
        generator = self.root / "tools/schema-generator.py"
        generator.parent.mkdir()
        shutil.copyfile(proposal / "tools/schema-generator.py", generator)
        template = Path("core/templates/xregistry_openapi_template.json")
        (self.root / template).parent.mkdir(parents=True)
        # PR #796 uses this exact template blob from the retained merged baseline.
        shutil.copyfile(retained / "upstream-4165ba00" / template, self.root / template)

        artifacts = (
            ("json-schema", "document-schema.json", ("definitions", "descriptorgroup-schema", "descriptor")),
            ("json-structure", "document-schema.struct.json", ("definitions", "Descriptorgroups", "Descriptor")),
            ("openapi", "openapi.json", ("components", "schemas", "descriptor")),
        )
        metadata = {"entries", "entityid", "entitytype", "bundleurl"}
        for format_name, filename, resource_path in artifacts:
            with self.subTest(format=format_name):
                published = tool.read_json(descriptor / "schemas" / filename)
                output = self.root / filename
                arguments = [sys.executable, "-B", str(generator),
                             "--type", format_name, "--output", str(output)]
                if format_name != "openapi":
                    arguments.extend(["--schema-id", published["$id"]])
                if format_name == "json-structure":
                    arguments.extend(["--schema-name", published["name"]])
                result = subprocess.run([*arguments, str(descriptor / "model.json")],
                                        cwd=self.root, capture_output=True, text=True, timeout=30)
                self.assertEqual(result.returncode, 0, result.stderr)
                generated = tool.read_json(output)
                published_resource, generated_resource = published, generated
                for key in resource_path:
                    published_resource, generated_resource = published_resource[key], generated_resource[key]
                self.assertTrue(metadata.isdisjoint(published_resource["properties"]))
                self.assertLessEqual(metadata, generated_resource["properties"].keys())
                if format_name == "openapi":
                    self.assertIn("resource-description", published["components"]["headers"])
                    self.assertNotIn("resource-description", generated["components"]["headers"])
                    self.assertIn("xRegistry-description", generated["components"]["headers"])

    def test_partial_w25_contracts_retain_exact_artifacts_without_replacing_active_wot_sources(self) -> None:
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        sources = {source["id"]: source for source in freezer.historical_sources()}
        source = sources["pr571-ab91328d"]
        self.assertEqual(source["repository"], "https://github.com/marcschier/xregistry-drafts")
        self.assertEqual(source["commit"], "ab91328d0b210d054ed4278120fa949d13415ab2")
        self.assertEqual({(entry["path"], entry["kind"], entry["role"]) for entry in source["files"]}, {
            ("workingdrafts/models/wot/spec.md", "normative", "review-only"),
            ("workingdrafts/models/wot/schemas/publication-closure.schema.json", "artifact", "review-only"),
            ("workingdrafts/models/wot/tests/test_wot_examples.py", "artifact", "review-only"),
            ("workingdrafts/publication/design/design.md", "informative", "review-only"),
            ("LICENSE", "license", "review-only"),
        })
        active = {entry["path"]: entry["role"] for entry in sources["pr571-d757328e"]["files"]}
        self.assertEqual(active["workingdrafts/models/wot/spec.md"], "review-only")
        self.assertEqual(active["workingdrafts/publication/design/design.md"], "selected-design")
        selected = {entry["path"]: entry["role"] for entry in sources["pr571-890b4a62"]["files"]}
        self.assertEqual(selected["workingdrafts/models/wot/spec.md"], "normative")

    def test_empty_href_correction_pins_only_artifacts_without_replacing_normative_sources(self) -> None:
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        sources = {source["id"]: source for source in freezer.historical_sources()}
        source = sources["pr571-aafe5b18"]
        self.assertEqual(source["repository"], "https://github.com/marcschier/xregistry-drafts")
        self.assertEqual(source["commit"], "aafe5b18af8c5e50520d4d2b171b21ad22fb409f")
        self.assertEqual(source["commit"], freezer.WOT_EMPTY_HREF)
        self.assertEqual({(entry["path"], entry["kind"], entry["role"]) for entry in source["files"]}, {
            ("workingdrafts/models/wot/schemas/publication-closure.schema.json", "artifact", "review-only"),
            ("workingdrafts/models/wot/tests/test_wot_examples.py", "artifact", "review-only"),
            ("LICENSE", "license", "review-only"),
        })
        self.assertEqual({(entry["path"], entry["role"])
                          for entry in sources["pr571-890b4a62"]["files"]}, {
            ("workingdrafts/models/wot/spec.md", "normative"), ("LICENSE", "review-only"),
        })
        retained = {entry["path"]: entry["role"] for entry in sources["pr571-d757328e"]["files"]}
        self.assertEqual(retained["workingdrafts/publication/spec.md"], "review-only")
        self.assertEqual(retained["workingdrafts/publication/design/design.md"], "selected-design")

    def test_corrected_closure_schema_only_removes_the_empty_href_restriction(self) -> None:
        relative = "workingdrafts/models/wot/schemas/publication-closure.schema.json"
        prior = tool.read_json(ROOT / tool.SUCCESSOR_CORPUS / "pr571-ab91328d" / relative)
        corrected = tool.read_json(ROOT / tool.SUCCESSOR_CORPUS / "pr571-aafe5b18" / relative)
        properties = prior["properties"]["bindings"]["items"]["properties"]
        self.assertEqual(properties["href"], {"type": "string", "minLength": 1})
        del properties["href"]["minLength"]
        self.assertEqual(corrected, prior)
        self.assertIn("href", corrected["properties"]["bindings"]["items"]["required"])
        self.assertEqual(len(properties["operator"]["enum"]), 8)

    def test_native_alias_correction_retains_only_the_selected_document_view_change(self) -> None:
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        sources = {source["id"]: source for source in freezer.historical_sources()}
        correction = sources["pr571-2c460f9a"]
        self.assertEqual(correction["repository"], "https://github.com/marcschier/xregistry-drafts")
        self.assertEqual(correction["commit"], "2c460f9a747607830811be43dcb6fa247af62ea7")
        self.assertEqual({(entry["path"], entry["kind"], entry["role"]) for entry in correction["files"]}, {
            ("workingdrafts/bindings/opcua.md", "normative", "review-only"),
            ("LICENSE", "license", "review-only"),
        })
        self.assertEqual(sources["pr571-f69085fb"]["files"][0]["role"], "normative")

        relative = "workingdrafts/bindings/opcua.md"
        prior = (ROOT / tool.SUCCESSOR_CORPUS / "pr571-f69085fb" / relative).read_bytes()
        corrected = (ROOT / tool.SUCCESSOR_CORPUS / "pr571-2c460f9a" / relative).read_bytes()
        old = (
            b"- Keep a local `xref` as the source Resource's identity and `meta.xref`.\n"
            b"  When its same-Registry target is accessible, expose the Core-derived target\n"
            b"  attributes under the source identity; do not substitute the target's ID,\n"
            b"  XID or self reference, or follow a target `xref` transitively. If the target\n"
            b"  is inaccessible or dangling, expose only the source identity and `meta.xref`;\n"
            b"  no local Version storage is REQUIRED. Requests for an alias's Versions in\n"
            b"  document view retain `cannot_doc_xref`, mapped to `unsupported_operation`\n"
            b"  by a resolver.\n"
        )
        new = (
            b"- For a Resource with a local `xref`, retain the source ID, XID, self\n"
            b"  reference and `meta.xref`. In document view, exclude the target Resource's\n"
            b"  attributes whether the target is accessible, dangling or itself an alias.\n"
            b"  An alias does not require local Version storage. Requests for an alias's\n"
            b"  Versions or Versions collection in document view retain `cannot_doc_xref`,\n"
            b"  mapped to `unsupported_operation` by a resolver.\n"
        )
        self.assertEqual(prior.count(old), 1)
        self.assertEqual(corrected.count(new), 1)
        self.assertEqual(corrected, prior.replace(old, new))

    def test_native_deprecation_precedence_correction_changes_only_the_selected_clause(self) -> None:
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        sources = {source["id"]: source for source in freezer.historical_sources()}
        correction = sources["pr571-da752b20"]
        self.assertEqual(correction["repository"], "https://github.com/marcschier/xregistry-drafts")
        self.assertEqual(correction["commit"], "da752b200afeb6ec9ea6bbf51bcca9ba4b8117ea")
        self.assertEqual({(entry["path"], entry["kind"], entry["role"]) for entry in correction["files"]}, {
            ("workingdrafts/bindings/opcua.md", "normative", "review-only"),
            ("LICENSE", "license", "review-only"),
        })
        self.assertEqual(sources["pr571-f69085fb"]["files"][0]["role"], "normative")

        relative = "workingdrafts/bindings/opcua.md"
        prior = (ROOT / tool.SUCCESSOR_CORPUS / "pr571-2c460f9a" / relative).read_bytes()
        corrected = (ROOT / tool.SUCCESSOR_CORPUS / "pr571-da752b20" / relative).read_bytes()
        old = (
            b"The Core `deprecated` events MUST NOT include a `changed` list. Core also\n"
            b"requires a containing `group.updated` or `resource.updated` event; its\n"
            b"`changed` list, if present, MUST include `deprecated` or `meta.deprecated`,\n"
            b"respectively. The companion deprecated EventTypes have no `Changed` field, so\n"
        )
        new = (
            b"The Core `deprecated` events MUST NOT include a `changed` list. A change\n"
            b"that generates a `deprecated` event also generates a `group.updated` or\n"
            b"`resource.updated` event unless the precedence rules in Section 9.4 select\n"
            b"`created` or `deleted` for the same subject. The `updated` event's `changed`\n"
            b"list, if present, MUST include `deprecated` or `meta.deprecated`, respectively.\n"
            b"The companion deprecated EventTypes have no `Changed` field, so\n"
        )
        self.assertEqual(prior.count(old), 1)
        self.assertEqual(corrected.count(new), 1)
        self.assertEqual(corrected, prior.replace(old, new))

    def test_publication_identity_correction_changes_only_the_selected_clause(self) -> None:
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        sources = {source["id"]: source for source in freezer.historical_sources()}
        correction = sources["pr571-b9fcc009"]
        self.assertEqual(correction["repository"], "https://github.com/marcschier/xregistry-drafts")
        self.assertEqual(correction["commit"], "b9fcc0091c300c139f9d8f2112d63ff95505378e")
        self.assertEqual({(entry["path"], entry["kind"], entry["role"]) for entry in correction["files"]}, {
            ("workingdrafts/publication/spec.md", "normative", "review-only"),
            ("LICENSE", "license", "review-only"),
        })
        relative = "workingdrafts/publication/spec.md"
        selected = next(entry for entry in sources["pr571-d757328e"]["files"] if entry["path"] == relative)
        self.assertEqual(selected["role"], "review-only")
        approved = next(entry for entry in sources["pr571-a20aed15"]["files"] if entry["path"] == relative)
        self.assertEqual(approved["role"], "normative")

        prior = (ROOT / tool.SUCCESSOR_CORPUS / "pr571-d757328e" / relative).read_bytes()
        corrected = (ROOT / tool.SUCCESSOR_CORPUS / "pr571-b9fcc009" / relative).read_bytes()
        old = (
            b"- Core's case-insensitive entity-name rules apply, while Version IDs retain\r\n"
            b"  their case-sensitive identity.\r\n"
        )
        new = (
            b"- Group, Resource and Version IDs compare case-sensitively. Core's\r\n"
            b"  case-insensitive uniqueness rule does not make different-case XIDs equal.\r\n"
        )
        self.assertEqual(prior.count(old), 1)
        self.assertEqual(corrected.count(new), 1)
        self.assertEqual(corrected, prior.replace(old, new))

    def test_http_selector_models_are_pinned_from_a_historical_pr_head_as_review_only_artifacts(self) -> None:
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        source = next(item for item in freezer.historical_sources() if item["id"] == "pr571-a1da400e")

        self.assertEqual(source["repository"], "https://github.com/marcschier/xregistry-drafts")
        self.assertEqual(source["commit"], "a1da400e938b420da1f097b58a73fd9f75deb9e5")
        self.assertEqual({(item["path"], item["kind"], item["role"]) for item in source["files"]}, {
            ("endpoint/model.json", "artifact", "review-only"),
            ("message/model.json", "artifact", "review-only"),
            ("workingdrafts/models/media-endpoints/sources/endpoint-model.source.json", "artifact", "review-only"),
            ("workingdrafts/models/media-endpoints/sources/message-model.source.json", "artifact", "review-only"),
            ("LICENSE", "license", "review-only"),
        })

    def test_merged_http_selector_correction_preserves_the_normative_composition(self) -> None:
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        sources = {source["id"]: source for source in freezer.historical_sources()}
        correction = sources["upstream-c196b8c4"]
        self.assertEqual(correction["repository"], "https://github.com/xregistry/spec")
        self.assertEqual(correction["commit"], "c196b8c48e928d30b58a2eaff707c4de3bcc20b5")
        self.assertEqual(correction["status"], "merged")
        self.assertEqual({(item["path"], item["kind"], item["role"]) for item in correction["files"]}, {
            ("endpoint/spec.md", "normative", "review-only"),
            ("message/spec.md", "normative", "review-only"),
            ("LICENSE", "license", "review-only"),
        })
        current = {item["path"]: item["role"] for item in sources["upstream-d290b1ec"]["files"]}
        self.assertEqual(current["endpoint/spec.md"], "normative")
        self.assertEqual(current["message/spec.md"], "normative")

        before = ROOT / tool.SUCCESSOR_CORPUS / "upstream-801aaf21"
        after = ROOT / tool.SUCCESSOR_CORPUS / "upstream-c196b8c4"
        replacements = {
            "endpoint": [
                ('      "protocol": "<STRING>", ?                   # e.g. HTTP/1.1\n',
                 '      "protocol": "<STRING>", ?                   # e.g. HTTP\n', 1),
                ('  "protocol": "HTTP/1.1",\n', '  "protocol": "HTTP",\n', 2),
            ],
            "message": [
                ('      - ["HTTP/1.1", "HTTP/2", "HTTP/3" protocols](#http11-http2-http3-protocols)\n',
                 '      - [HTTP protocol](#http-protocol)\n', 1),
                ('      "protocol": "<STRING>", ?                 # e.g. HTTP/1.1\n',
                 '      "protocol": "<STRING>", ?                 # e.g. HTTP\n', 1),
                ('          "protocol": "<STRING>", ?            # e.g. HTTP/1.1\n',
                 '          "protocol": "<STRING>", ?            # e.g. HTTP\n', 1),
                ('##### "HTTP/1.1", "HTTP/2", "HTTP/3" protocols\n', '##### HTTP protocol\n', 1),
                ('| `status`  | `string`      | The HTTP status code        |\n',
                 '| `status`  | `string`      | The HTTP status code (e.g., "200") |\n', 1),
                ('The `status` property is a string that MUST be a valid HTTP response\n'
                 'code. The `status` and `method` properties are mutually exclusive and\n'
                 'MUST NOT be present at the same time.\n',
                 'The `status` property is a string containing the numeric HTTP response status\n'
                 'code, such as `200`; it MUST NOT contain the reason phrase. After any\n'
                 'placeholder substitution, it MUST be a valid HTTP response code. The `status`\n'
                 'and `method` properties are mutually exclusive and MUST NOT be present at the\n'
                 'same time.\n', 1),
                ('The following example defines a message that is sent over HTTP/1.1:\n',
                 'The following example defines a message that is sent over HTTP:\n', 1),
                ('| `content_type`             | `symbol`      | no         | yes      | MIME content type of the payload |\n',
                 '| `content_type`             | `uritemplate` | no         | yes      | MIME content type of the payload |\n', 1),
            ],
        }
        for owner, changes in replacements.items():
            with self.subTest(owner=owner):
                prior = (before / owner / "spec.md").read_text(encoding="utf-8")
                for old, new, count in changes:
                    self.assertEqual(prior.count(old), count)
                    prior = prior.replace(old, new)
                self.assertEqual(prior, (after / owner / "spec.md").read_text(encoding="utf-8"))

    def test_native_events_refresh_selects_only_opcua_and_preserves_other_sources(self) -> None:
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        sources = {source["id"]: source for source in freezer.historical_sources()}
        native = sources["pr571-f69085fb"]
        self.assertEqual(native["commit"], "f69085fb89b1204dd72d9dca00472a5f331be2d1")
        self.assertEqual(native["commit"], freezer.OPCUA_EVENTS)
        self.assertEqual(native["repository"], "https://github.com/xregistry/spec")
        self.assertEqual(native["files"], [
            {"path": "workingdrafts/bindings/opcua.md", "owner": "opcua",
             "kind": "normative", "role": "normative"},
            {"path": "LICENSE", "owner": "license", "kind": "license", "role": "review-only"},
        ])
        prior = sources["pr571-d757328e"]
        self.assertEqual(prior["commit"], "d757328e4e3ca70761244b4a77cacba6bfb5599b")
        roles = {entry["path"]: entry["role"] for entry in prior["files"]}
        self.assertEqual(roles["workingdrafts/bindings/opcua.md"], "review-only")
        for path, role in {
            "workingdrafts/models/registry/spec.md": "review-only",
            "workingdrafts/models/registry/model.json": "review-only",
            "workingdrafts/models/wot/spec.md": "review-only",
            "workingdrafts/publication/spec.md": "review-only",
            "workingdrafts/publication/design/design.md": "selected-design",
            "workingdrafts/bindings/oci.md": "review-only",
        }.items():
            self.assertEqual(roles[path], role, path)
        for source_id in ("pr715-5f9d0134", "pr716-9613f002"):
            self.assertTrue(all(entry["role"] == "review-only" for entry in sources[source_id]["files"]))
        self.assertEqual(sources["upstream-d290b1ec"]["commit"], freezer.CURRENT_MERGED)

    def test_explicit_successor_retirement_preserves_reviews_and_verifies_archive_bytes(self) -> None:
        manifest = self.pin_successors()
        ledger = tool.generate_ledger(self.root, tool.verify_corpus(self.root))
        row = next(row for row in ledger["requirements"] if row["source"].get("role") == "normative")
        row["review"] = {"status": "reviewed", "note": "Retained old contract.", "roles": ["client"]}
        row["implementation"] = {"status": "implemented", "testIds": ["ExactBytes"], "nativeEvidence": []}
        self.write_json(tool.LEDGER, ledger)
        manifest["composition"][0]["role"] = "review-only"
        self.write_successors(manifest)
        lock = tool.verify_corpus(self.root)
        with self.assertRaisesRegex(tool.SpecificationError, "disappeared"):
            tool.generate_ledger(self.root, lock)
        refreshed = tool.generate_ledger(self.root, lock, retire_superseded=True)
        self.assertNotIn(row["id"], [entry["id"] for entry in refreshed["requirements"]])
        archive = refreshed["supersededReviews"][0]
        path = self.root / archive["file"]
        archived = tool.read_json(path)
        self.assertEqual(archived["requirements"], [row])
        self.assertEqual(archived["successorsSha256"], ledger["successorsSha256"])
        self.assertEqual(tool.sha256(path.read_bytes()), archive["sha256"])
        self.write_json(tool.LEDGER, refreshed)
        self.assertEqual(tool.generate_ledger(self.root, lock), refreshed)
        self.assertEqual(tool.generate_ledger(self.root, lock, retire_superseded=True), refreshed)
        path.write_bytes(path.read_bytes() + b" ")
        with self.assertRaisesRegex(tool.SpecificationError, "archive is missing or changed"):
            tool.generate_ledger(self.root, lock)

    def test_retirement_rechecks_retained_source_before_creating_archive(self) -> None:
        manifest = self.pin_successors()
        ledger = tool.generate_ledger(self.root, tool.verify_corpus(self.root))
        self.write_json(tool.LEDGER, ledger)
        manifest["composition"][0]["role"] = "review-only"
        self.write_successors(manifest)
        lock = tool.verify_corpus(self.root)
        path = self.root / tool.SUCCESSOR_CORPUS / "pr571" / "workingdrafts/bindings/opcua.md"
        original = path.read_bytes()
        replacement = original.replace(b"# Contract\n", b"# Contract \n", 1)[:-1]
        self.assertNotEqual(original, replacement)
        self.assertEqual(len(original), len(replacement))
        get_sources = tool.successor_sources

        def replace_after_verification(root: Path, scope: dict):
            selected = get_sources(root, scope)
            path.write_bytes(replacement)
            return selected

        with mock.patch.object(tool, "successor_sources", side_effect=replace_after_verification):
            with self.assertRaisesRegex(tool.SpecificationError, "Source hash mismatch"):
                tool.generate_ledger(self.root, lock, retire_superseded=True)
        self.assertFalse((self.root / "tests/Conformance/Reviews").exists())

    def test_retirement_cannot_hide_historical_or_forged_requirements(self) -> None:
        manifest = self.pin_successors()
        ledger = tool.generate_ledger(self.root, tool.verify_corpus(self.root))
        historical = ledger["requirements"][0]
        historical["id"] = "invented-historical-id"
        self.write_json(tool.LEDGER, ledger)
        with self.assertRaisesRegex(tool.SpecificationError, "without a retained superseded source"):
            tool.generate_ledger(self.root, self.lock, retire_superseded=True)
        ledger["requirements"].pop(0)
        row = next(row for row in ledger["requirements"] if row["source"].get("role") == "normative")
        row["text"] = "Forged obligation MUST disappear."
        self.write_json(tool.LEDGER, ledger)
        manifest["composition"][0]["role"] = "review-only"
        self.write_successors(manifest)
        with self.assertRaisesRegex(tool.SpecificationError, "does not match its retained source"):
            tool.generate_ledger(self.root, tool.verify_corpus(self.root), retire_superseded=True)
        self.assertFalse((self.root / "tests/Conformance/Reviews").exists())

    def test_successor_acquisition_failure_does_not_change_selected_sources(self) -> None:
        self.pin_successors()
        spec = importlib.util.spec_from_file_location("freeze_successors", ROOT / "eng/specification/freeze_successors.py")
        freezer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(freezer)
        before = (self.root / tool.SUCCESSORS).read_bytes()
        with mock.patch.object(freezer, "acquire", side_effect=OSError("download failed")):
            with self.assertRaisesRegex(OSError, "download failed"):
                freezer.freeze(self.root)
        self.assertEqual((self.root / tool.SUCCESSORS).read_bytes(), before)
        self.assertEqual(tool.verify_corpus(self.root)["successorInventory"]["pinnedFiles"], 4)

    def test_corpus_verifies_and_modified_bytes_are_rejected(self) -> None:
        self.assertEqual(tool.verify_corpus(self.root)["fileCount"], 2)
        path = self.root / tool.CORPUS / "core/example.md"
        path.write_bytes(path.read_bytes().replace(b"bytes", b"bytex"))
        with self.assertRaisesRegex(tool.SpecificationError, "hash mismatch"):
            tool.verify_corpus(self.root)

    def test_import_is_idempotent_and_refuses_overwriting_changed_evidence(self) -> None:
        snapshot = self.root / "snapshot"
        receiver = self.root / "receiver"
        for path, data in self.files.items():
            target = snapshot / path
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
        baseline = {
            "commit": self.scope["commit"],
            "branch": "main",
            "fileCount": len(self.files),
            "files": self.lock["files"],
        }
        raw_manifest = tool.encoded(baseline)
        (snapshot / "baseline-manifest.json").write_bytes(raw_manifest)
        scope = {**self.scope, "baselineManifestSha256": tool.sha256(raw_manifest)}
        scope_file = receiver / "eng" / "specification" / "scope.json"
        scope_file.parent.mkdir(parents=True)
        scope_file.write_bytes(tool.encoded(scope))
        tool.import_snapshot(receiver, snapshot)
        self.assertEqual(tool.verify_corpus(receiver)["fileCount"], 2)
        tool.import_snapshot(receiver, snapshot)
        target = receiver / tool.CORPUS / "core/example.md"
        target.write_bytes(b"changed evidence")
        with self.assertRaisesRegex(tool.SpecificationError, "Refusing to overwrite"):
            tool.import_snapshot(receiver, snapshot)
        self.assertEqual(target.read_bytes(), b"changed evidence")

    def test_import_rejects_a_baseline_manifest_replaced_after_hashing(self) -> None:
        snapshot = self.root / "snapshot-race"
        receiver = self.root / "receiver-race"
        for path, data in self.files.items():
            target = snapshot / path
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
        baseline = {
            "commit": self.scope["commit"], "branch": "main",
            "fileCount": len(self.files), "files": self.lock["files"],
        }
        original = tool.encoded(baseline)
        replacement = tool.encoded({**baseline, "unverified": True})
        manifest_path = snapshot / "baseline-manifest.json"
        manifest_path.write_bytes(original)
        scope = {**self.scope, "baselineManifestSha256": tool.sha256(original)}
        scope_file = receiver / "eng" / "specification" / "scope.json"
        scope_file.parent.mkdir(parents=True)
        scope_file.write_bytes(tool.encoded(scope))
        digest = tool.sha256
        swapped = False

        def replace_after_hash(data: bytes) -> str:
            nonlocal swapped
            result = digest(data)
            if data == original and not swapped:
                manifest_path.write_bytes(replacement)
                swapped = True
            return result

        with mock.patch.object(tool, "sha256", side_effect=replace_after_hash):
            with self.assertRaisesRegex(tool.SpecificationError, "baseline manifest hash"):
                tool.import_snapshot(receiver, snapshot)
        self.assertTrue(swapped)
        self.assertFalse((receiver / tool.LOCK).exists())

    def correction(self, data: bytes) -> dict:
        path = "core/example.md"
        entry = {
            "case": "SPEC-001",
            "path": path,
            "originalSha256": self.lock["files"][1]["sha256"],
            "sha256": tool.sha256(data),
            "bytes": len(data),
            "file": "tests/Conformance/Corrections/SPEC-001/core/example.md",
            "sourceCommitBeforeCorrections": "c" * 40,
            "reason": "Independently demonstrated correction.",
            "testIds": ["ARealRegressionCase"],
        }
        target = self.root / entry["file"]
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        self.write_json(tool.CORRECTIONS, {
            "schemaVersion": 1,
            "baselineManifestSha256": self.scope["baselineManifestSha256"],
            "entries": [entry],
        })
        return entry

    def test_explicit_correction_preserves_original_and_selects_verified_successor(self) -> None:
        data = b"# Contract\n\nA reader MUST reject inconsistent bytes.\n"
        self.correction(data)
        verified = tool.verify_corpus(self.root)
        active, digest = tool.active_source(self.root, "core/example.md", tool.source_records(verified))
        self.assertEqual(active, data)
        self.assertEqual(digest, tool.sha256(data))
        self.assertEqual((self.root / tool.CORPUS / "core/example.md").read_bytes(), self.files["core/example.md"])
        ledger = tool.generate_ledger(self.root, verified)
        self.assertEqual(ledger["requirements"][0]["text"], "A reader MUST reject inconsistent bytes.")
        self.assertEqual(ledger["requirements"][0]["source"]["sha256"], digest)

    def test_active_corrected_source_is_rechecked_after_history_validation(self) -> None:
        original = b"# Contract\n\nA reader MUST reject inconsistent bytes.\n"
        entry = self.correction(original)
        path = self.root / entry["file"]
        replacement = original.replace(b"reject", b"accept")
        self.assertNotEqual(original, replacement)
        self.assertEqual(len(original), len(replacement))
        get_corrections = tool.correction_records

        def replace_after_validation(root: Path, records: dict):
            corrections = get_corrections(root, records)
            path.write_bytes(replacement)
            return corrections

        with mock.patch.object(tool, "correction_records", side_effect=replace_after_validation):
            with self.assertRaisesRegex(tool.SpecificationError, "Source hash mismatch"):
                tool.active_source(self.root, "core/example.md", tool.source_records(self.lock))
        self.assertEqual(path.read_bytes(), replacement)

    def test_ledger_rejects_correction_manifest_changed_after_snapshot(self) -> None:
        self.correction(b"# Contract\n\nA reader MUST preserve the correction.\n")
        path = self.root / tool.CORRECTIONS
        manifest = tool.read_json(path)
        manifest["entries"][0]["reason"] = "A different correction rationale."
        replacement = tool.encoded(manifest)
        get_sources = tool.successor_sources

        def replace_after_snapshot(root: Path, scope: dict):
            selected = get_sources(root, scope)
            path.write_bytes(replacement)
            return selected

        with mock.patch.object(tool, "successor_sources", side_effect=replace_after_snapshot):
            with self.assertRaisesRegex(tool.SpecificationError, "correction manifest changed"):
                tool.generate_ledger(self.root, self.lock)
        self.assertEqual(path.read_bytes(), replacement)

    def test_ledger_rejects_correction_manifest_created_after_snapshot(self) -> None:
        get_sources = tool.successor_sources

        def add_after_snapshot(root: Path, scope: dict):
            selected = get_sources(root, scope)
            self.correction(b"# Contract\n\nA reader MUST preserve the correction.\n")
            return selected

        with mock.patch.object(tool, "successor_sources", side_effect=add_after_snapshot):
            with self.assertRaisesRegex(tool.SpecificationError, "correction manifest or inventory changed"):
                tool.generate_ledger(self.root, self.lock)
        self.assertTrue((self.root / tool.CORRECTIONS).is_file())

    def test_correction_requires_original_hash_and_unchanged_successor_bytes(self) -> None:
        entry = self.correction(b"# Changed\n\nA reader MUST check.\n")
        manifest = tool.read_json(self.root / tool.CORRECTIONS)
        manifest["entries"][0]["originalSha256"] = "f" * 64
        self.write_json(tool.CORRECTIONS, manifest)
        with self.assertRaisesRegex(tool.SpecificationError, "original hash"):
            tool.verify_corpus(self.root)
        manifest["entries"][0]["originalSha256"] = entry["originalSha256"]
        self.write_json(tool.CORRECTIONS, manifest)
        (self.root / entry["file"]).write_bytes(b"tampered")
        with self.assertRaisesRegex(tool.SpecificationError, "missing or changed"):
            tool.verify_corpus(self.root)

    def test_changed_artifact_baseline_cannot_reuse_a_completed_semantic_review(self) -> None:
        ledger = tool.generate_ledger(self.root, self.lock)
        ledger["semanticCoverageReviewed"] = True
        self.write_json(tool.LEDGER, ledger)
        self.correction(self.files["core/example.md"])
        with self.assertRaisesRegex(tool.SpecificationError, "repeat semantic coverage review"):
            tool.generate_ledger(self.root, self.lock)

    def test_missing_unlisted_and_wrong_revision_sources_are_rejected(self) -> None:
        extra = self.root / tool.CORPUS / "extra.json"
        extra.write_text("{}")
        with self.assertRaisesRegex(tool.SpecificationError, "unlisted"):
            tool.verify_corpus(self.root)
        extra.unlink()
        self.lock["commit"] = "f" * 40
        self.write_json(tool.LOCK, self.lock)
        with self.assertRaisesRegex(tool.SpecificationError, "lock/scope mismatch"):
            tool.verify_corpus(self.root)
        self.lock["commit"] = self.scope["commit"]
        self.write_json(tool.LOCK, self.lock)
        (self.root / tool.CORPUS / "LICENSE").unlink()
        with self.assertRaisesRegex(tool.SpecificationError, "Missing source"):
            tool.verify_corpus(self.root)

    def test_source_paths_reject_absolute_traversal_and_ambiguous_components(self) -> None:
        for value in ("../outside", "/outside", "C:\\outside", "a//b", "a/./b", "a/b:ads", "a/b."):
            with self.subTest(path=value), self.assertRaises(tool.SpecificationError):
                tool.contained(self.root, value)
        self.assertEqual(tool.contained(self.root, "core\\example.md"), self.root / "core" / "example.md")

    def test_record_validation_rejects_duplicate_excluded_wrong_hash_and_boolean_count(self) -> None:
        record = {"path": "core/example.md", "bytes": 1, "sha256": "a" * 64}
        for data in (
            {"fileCount": True, "files": [record]},
            {"fileCount": 2, "files": [record, {**record, "path": "CORE/example.md"}]},
            {"fileCount": 1, "files": [{**record, "path": "bindings/opcua.md"}]},
            {"fileCount": 1, "files": [{**record, "sha256": "invalid"}]},
            {"fileCount": 1, "files": [{**record, "bytes": True}]},
        ):
            with self.subTest(data=data), self.assertRaises(tool.SpecificationError):
                tool.source_records(data)

    def test_generation_preserves_review_and_explicit_semantic_review_state(self) -> None:
        ledger = tool.generate_ledger(self.root, self.lock)
        row = ledger["requirements"][0]
        row["review"] = {"status": "reviewed", "note": "Public reader preserves exact bytes.", "roles": ["client"]}
        ledger["semanticCoverageReviewed"] = True
        self.write_json(tool.LEDGER, ledger)
        generated = tool.generate_ledger(self.root, self.lock)
        self.assertEqual(generated["requirements"][0]["review"], row["review"])
        self.assertIs(generated["semanticCoverageReviewed"], True)

    def test_removed_ids_and_changed_reviewed_sources_require_explicit_review(self) -> None:
        ledger = tool.generate_ledger(self.root, self.lock)
        original = ledger["requirements"][0]["id"]
        ledger["requirements"][0]["id"] = "no-longer-present"
        self.write_json(tool.LEDGER, ledger)
        with self.assertRaisesRegex(tool.SpecificationError, "disappeared"):
            tool.generate_ledger(self.root, self.lock)
        row = ledger["requirements"][0]
        row["id"] = original
        row["review"] = {"status": "reviewed", "note": "Reviewed before drift.", "roles": ["client"]}
        row["source"]["sha256"] = "c" * 64
        self.write_json(tool.LEDGER, ledger)
        with self.assertRaisesRegex(tool.SpecificationError, "Reviewed source changed"):
            tool.generate_ledger(self.root, self.lock)

    def test_wrong_review_discriminators_and_unsupported_claims_fail_explicitly(self) -> None:
        row = tool.generate_ledger(self.root, self.lock)["requirements"][0]
        for status in ("passed", [], None, True):
            row["review"]["status"] = status
            with self.subTest(status=status), self.assertRaises(tool.SpecificationError):
                tool.validate_review(row)
        row["review"]["status"] = "unreviewed"
        row["implementation"]["status"] = "implemented"
        row["implementation"]["testIds"] = ["ActualTest"]
        with self.assertRaisesRegex(tool.SpecificationError, "reviewed tests"):
            tool.validate_review(row)

    def test_check_mode_rejects_stale_output_without_overwriting_it(self) -> None:
        path = self.root / "output.json"
        tool.write_output(path, b"original")
        with self.assertRaisesRegex(tool.SpecificationError, "stale"):
            tool.write_output(path, b"changed", check=True)
        self.assertEqual(path.read_bytes(), b"original")
        tool.write_output(path, b"original", check=True)

    def test_existing_output_comparison_reads_at_most_expected_size_plus_one(self) -> None:
        path = self.root / "output.json"
        path.write_bytes(b"untouched")
        for expected, actual, stale in (
            (b"abc", b"abc", False),
            (b"abc", b"ab", True),
            (b"abc", b"abcd", True),
            (b"", b"", False),
            (b"", b"x", True),
        ):
            with self.subTest(expected=expected, actual=actual):
                stream = mock.MagicMock()
                stream.__enter__.return_value = stream
                stream.read.return_value = actual
                with mock.patch.object(Path, "open", return_value=stream):
                    if stale:
                        with self.assertRaisesRegex(tool.SpecificationError, "stale"):
                            tool.write_output(path, expected, check=True)
                    else:
                        tool.write_output(path, expected, check=True)
                stream.read.assert_called_once_with(len(expected) + 1)
        self.assertEqual(path.read_bytes(), b"untouched")

    def test_release_requires_semantic_review_nonempty_requirements_and_qualified_evidence(self) -> None:
        ledger = tool.generate_ledger(self.root, self.lock)
        with self.assertRaisesRegex(tool.SpecificationError, "Semantic"):
            tool.release_check(self.root, ledger)
        ledger["semanticCoverageReviewed"] = True
        with self.assertRaisesRegex(tool.SpecificationError, "not qualified"):
            tool.release_check(self.root, ledger)
        with self.assertRaises(tool.SpecificationError):
            tool.release_check(self.root, {**ledger, "requirements": []})

    def test_stable_release_requires_qualifiable_selected_rows(self) -> None:
        ledger = tool.generate_ledger(self.root, self.lock)
        ledger["semanticCoverageReviewed"] = True
        for row in ledger["requirements"]:
            row["review"] = {"status": "informative", "note": "Fixture has no applicable behavior.", "roles": []}

        with self.assertRaisesRegex(tool.SpecificationError, "at least one applicable selected requirement"):
            tool.release_check(self.root, ledger)
        tool.release_check(self.root, ledger, alpha=True)

    def test_release_checks_selected_normative_source_instead_of_superseded_baseline(self) -> None:
        evidence_check = self.enterContext(mock.patch.object(tool, "check_native_release_evidence"))
        self.pin_baseline_successor("normative", b"# Contract\n\nA reader MUST preserve its state.\n")
        ledger = tool.generate_ledger(self.root, self.lock)
        self.qualify_successor_rows(ledger)
        baseline = next(row for row in ledger["requirements"] if row["source"]["path"] == "core/example.md")
        selected = next(row for row in ledger["requirements"]
                        if row["source"].get("originalPath") == "core/example.md")

        self.assertEqual(baseline["implementation"]["status"], "pending")
        tool.release_check(self.root, ledger)
        evidence_check.assert_any_call(self.root, selected)
        self.assertNotIn((self.root, baseline), [call.args for call in evidence_check.call_args_list])
        selected["implementation"]["status"] = "pending"
        with self.assertRaisesRegex(tool.SpecificationError, selected["id"]):
            tool.release_check(self.root, ledger)
        selected["implementation"]["status"] = "qualified"
        baseline["review"]["status"] = "invalid"
        with self.assertRaises(tool.SpecificationError):
            tool.release_check(self.root, ledger)
        baseline["review"]["status"] = "unreviewed"
        selected["source"]["path"] = "core/example.md"
        with self.assertRaisesRegex(tool.SpecificationError, "Successor requirement uses a historical path"):
            tool.release_check(self.root, ledger)
        selected["source"] = {}
        with self.assertRaisesRegex(tool.SpecificationError, "Requirement source is invalid"):
            tool.release_check(self.root, ledger)

    def test_release_status_separates_superseded_rows_from_selected_gaps(self) -> None:
        self.pin_baseline_successor("normative", b"# Contract\n\nA reader MUST preserve its state.\n")
        ledger = tool.generate_ledger(self.root, self.lock)
        baseline = next(row for row in ledger["requirements"] if row["source"]["path"] == "core/example.md")
        self.qualify_successor_rows(ledger)
        baseline["implementation"]["testIds"] = ["ObsoleteEvidence"]
        with mock.patch.object(tool, "check_native_release_evidence") as receipts:
            status = tool.release_status(self.root, ledger, self.lock)
        receipts.assert_not_called()
        selected = status["releaseScope"]
        self.assertEqual(selected["supersededRequirements"], 1)
        self.assertEqual(selected["totals"]["requirements"], status["totals"]["requirements"] - 1)
        self.assertEqual(status["totals"]["qualificationGaps"], 1)
        self.assertEqual(selected["totals"]["qualificationGaps"], 0)
        self.assertEqual(selected["totals"]["testMapped"], status["totals"]["testMapped"] - 1)

    def test_strict_release_accepts_only_detached_verified_matrix_after_semantic_checks(self) -> None:
        self.pin_baseline_successor("normative", b"# Contract\n\nA reader MUST preserve its state.\n")
        ledger = tool.generate_ledger(self.root, self.lock)
        self.qualify_successor_rows(ledger)
        cells = [(framework, rid, self.root / f"{framework}-{rid}") for framework in tool.FRAMEWORKS for rid in tool.RIDS]
        with mock.patch.object(tool, "check_native_release_matrix") as matrix, \
                mock.patch.object(tool, "check_native_release_evidence") as receipts:
            with self.assertRaisesRegex(tool.SpecificationError, "cannot be combined with ledger receipts"):
                tool.release_check(self.root, ledger, native_cells=cells)
            for row in ledger["requirements"]:
                row["implementation"]["nativeEvidence"] = []
                if row["implementation"]["status"] == "qualified":
                    row["implementation"]["status"] = "implemented"

            with self.assertRaisesRegex(tool.SpecificationError, "Semantic coverage review is incomplete"):
                tool.release_check(self.root, {**ledger, "semanticCoverageReviewed": False}, native_cells=cells)
            with self.assertRaisesRegex(tool.SpecificationError, "alpha exception cannot be combined"):
                tool.release_check(self.root, ledger, alpha=True, native_cells=cells)
            selected = next(row for row in ledger["requirements"] if row["implementation"]["status"] == "implemented")
            selected["implementation"]["status"] = "pending"
            with self.assertRaisesRegex(tool.SpecificationError, "not reviewed and implemented"):
                tool.release_check(self.root, ledger, native_cells=cells)
            selected["implementation"]["status"] = "implemented"
            with self.assertRaisesRegex(tool.SpecificationError, "not qualified"):
                tool.release_check(self.root, ledger)
            matrix.assert_not_called()
            extras = [(framework, rid, path / "extra") for framework, rid, path in cells]
            tool.release_check(self.root, ledger, native_cells=cells, supplemental_cells=extras)
            matrix.assert_called_once_with(self.root, cells, tool.sha256(tool.encoded(ledger)), extras)
            receipts.assert_not_called()
            self.assertEqual(selected["implementation"]["status"], "implemented")

    def test_detached_matrix_requires_exact_cells_and_rechecks_raw_artifacts(self) -> None:
        cells = [(framework, rid, self.root / f"{framework}-{rid}") for framework in tool.FRAMEWORKS for rid in tool.RIDS]
        extras = [(framework, rid, path / "extra") for framework, rid, path in cells]
        with mock.patch.object(tool.subprocess, "run") as verify:
            for invalid in (cells[:-1], [*cells[:-1], cells[0]]):
                with self.assertRaisesRegex(tool.SpecificationError, "exactly one native run"):
                    tool.check_native_release_matrix(self.root, invalid, "a" * 64)
            for invalid in (None, extras[:-1], [*extras[:-1], extras[0]]):
                with self.assertRaisesRegex(tool.SpecificationError, "exactly one supplemental run"):
                    tool.check_native_release_matrix(self.root, cells, "a" * 64, invalid)
            verify.assert_not_called()

            verify.return_value = subprocess.CompletedProcess([], 1, "", "The retained native source inventories differ.\n")
            with self.assertRaisesRegex(tool.SpecificationError, "matrix did not verify: The retained native source inventories differ"):
                tool.check_native_release_matrix(self.root, cells, "a" * 64, extras)
            command = verify.call_args.args[0]
            self.assertEqual(command[:4], [sys.executable, str(self.root / "eng" / "run_native_suites.py"),
                                           "verify-observed-matrix", "--require-requirement-coverage"])
            self.assertEqual(command[4:6], ["--expected-ledger-sha256", "a" * 64])
            self.assertEqual(command[6:], [value for flag, runs in (("--cell", cells), ("--supplemental-cell", extras))
                                          for framework, rid, path in runs
                                          for value in (flag, framework, rid, str(path.resolve()))])
            self.assertEqual(verify.call_args.kwargs["cwd"], self.root)

    def test_release_keeps_baseline_for_review_only_and_selected_design_sources(self) -> None:
        for role in ("review-only", "selected-design"):
            with self.subTest(role=role):
                self.pin_baseline_successor(role, b"# Contract\n\nA reader MUST preserve its state.\n")
                ledger = tool.generate_ledger(self.root, self.lock)
                self.qualify_successor_rows(ledger)
                baseline = next(row for row in ledger["requirements"]
                                if row["source"]["path"] == "core/example.md")
                with self.assertRaisesRegex(tool.SpecificationError, baseline["id"]):
                    tool.release_check(self.root, ledger)

    def test_release_replaces_baseline_even_when_successor_has_no_extracted_requirements(self) -> None:
        evidence_check = self.enterContext(mock.patch.object(tool, "check_native_release_evidence"))
        self.pin_baseline_successor("normative", b"# Contract\n\nThis edition contains no obligations.\n")
        ledger = tool.generate_ledger(self.root, self.lock)
        self.qualify_successor_rows(ledger)
        self.assertFalse(any(row["source"].get("originalPath") == "core/example.md"
                             for row in ledger["requirements"]))

        tool.release_check(self.root, ledger)
        evidence_check.assert_called()

    def test_release_rejects_an_empty_selected_inventory_after_replacement(self) -> None:
        manifest = self.pin_baseline_successor(
            "normative", b"# Contract\n\nThis edition contains no obligations.\n")
        for selection in manifest["composition"]:
            if selection["path"] in ("workingdrafts/bindings/opcua.md", "design.md"):
                selection["role"] = "review-only"
        self.write_successors(manifest)
        ledger = tool.generate_ledger(self.root, self.lock)
        ledger["semanticCoverageReviewed"] = True

        with self.assertRaisesRegex(tool.SpecificationError, "nonempty selected requirement inventory"):
            tool.release_check(self.root, ledger)
        tool.release_check(self.root, ledger, alpha=True)

    def test_release_rejects_stale_ledger_or_changed_successor_manifest(self) -> None:
        self.pin_baseline_successor("normative", b"# Contract\n\nA reader MUST preserve its state.\n")
        ledger = tool.generate_ledger(self.root, self.lock)
        self.qualify_successor_rows(ledger)
        with self.assertRaisesRegex(tool.SpecificationError, "selected source scope"):
            tool.release_check(self.root, {**ledger, "successorsSha256": "0" * 64})
        changed_scope = copy.deepcopy(self.scope)
        changed_scope["normative"]["core/other.md"] = "core"
        self.write_json(Path("eng/specification/scope.json"), changed_scope)
        with self.assertRaisesRegex(tool.SpecificationError, "selected source scope"):
            tool.release_check(self.root, ledger)
        self.write_json(Path("eng/specification/scope.json"), self.scope)
        successor = self.root / tool.SUCCESSOR_CORPUS / "pr571" / "core/example.md"
        original_source = successor.read_bytes()
        successor.write_bytes(b"changed")
        with self.assertRaisesRegex(tool.SpecificationError, "Successor source is missing or changed"):
            tool.release_check(self.root, ledger)
        successor.write_bytes(original_source)
        (self.root / tool.SUCCESSORS).write_bytes(b"{}")
        with self.assertRaisesRegex(tool.SpecificationError, "Successor manifest is missing or changed"):
            tool.release_check(self.root, ledger)

    def test_accounting_summarizes_review_implementation_and_evidence_gaps(self) -> None:
        ledger = tool.generate_ledger(self.root, self.lock)
        row = ledger["requirements"][0]
        row["review"] = {"status": "reviewed", "note": "Fixture reviewed.", "roles": ["client"]}
        row["implementation"]["status"] = "implemented"
        row["implementation"]["testIds"] = ["ReaderPreservesExactBytes"]

        summary = tool.accounting(ledger, self.lock)

        self.assertEqual(summary["pinnedFiles"], 2)
        self.assertEqual(summary["normativeDocuments"], 1)
        self.assertFalse(summary["semanticCoverageReviewed"])
        self.assertEqual(summary["totals"]["requirements"], 1)
        self.assertEqual(summary["totals"]["dispositioned"], 1)
        self.assertEqual(summary["totals"]["reviewed"], 1)
        self.assertEqual(summary["totals"]["implemented"], 1)
        self.assertEqual(summary["totals"]["qualified"], 0)
        self.assertEqual(summary["totals"]["testMapped"], 1)
        self.assertEqual(summary["totals"]["nativeEvidenceMapped"], 0)
        self.assertEqual(summary["totals"]["qualificationGaps"], 1)
        self.assertEqual(summary["byOwner"]["core"]["qualificationGaps"], 1)

    def test_alpha_bypasses_semantic_coverage_and_per_requirement_qualification(self) -> None:
        ledger = tool.generate_ledger(self.root, self.lock)
        row = ledger["requirements"][0]
        row["review"] = {"status": "reviewed", "note": "Alpha fixture, not yet fully qualified.", "roles": ["client"]}
        row["implementation"]["status"] = "implemented"
        row["implementation"]["testIds"] = ["ActualTest"]
        self.assertIs(ledger.get("semanticCoverageReviewed"), False)
        with self.assertRaisesRegex(tool.SpecificationError, "Semantic"):
            tool.release_check(self.root, ledger)
        with self.assertRaisesRegex(tool.SpecificationError, "not qualified"):
            tool.release_check(self.root, {**ledger, "semanticCoverageReviewed": True})
        tool.release_check(self.root, ledger, alpha=True)

    def test_strict_release_cli_applies_stable_gate_without_changing_alpha_version(self) -> None:
        self.write_json(tool.VERSION_FILE, {"version": "0.1.0-alpha"})
        ledger = tool.generate_ledger(self.root, self.lock)
        self.write_json(tool.LEDGER, ledger)
        report = self.root / tool.REPORT
        report.parent.mkdir(parents=True, exist_ok=True)
        report.write_bytes(tool.render_report(ledger, self.lock))
        with mock.patch.object(tool, "ROOT", self.root), contextlib.redirect_stdout(io.StringIO()):
            with contextlib.redirect_stderr(io.StringIO()) as alpha:
                self.assertEqual(tool.main(["release"]), 0)
            with contextlib.redirect_stderr(io.StringIO()) as strict:
                self.assertEqual(tool.main(["release", "--strict"]), 1)
        self.assertIn("ALPHA PRERELEASE EXCEPTION", alpha.getvalue())
        self.assertNotIn("Selected scope:", alpha.getvalue())
        self.assertIn("Semantic coverage review is incomplete", strict.getvalue())
        self.assertIn("Selected scope: 1 unreviewed, 1 awaiting implementation, 1 awaiting qualification (1 applicable).",
                      strict.getvalue())
        self.assertIn("Awaiting implementation by owner: core=1", strict.getvalue())
        self.assertNotIn("ALPHA PRERELEASE EXCEPTION", strict.getvalue())
        self.assertTrue(tool.source_version_is_alpha(self.root))

    def test_alpha_does_not_relax_a_nonempty_requirement_inventory_or_row_structure(self) -> None:
        ledger = tool.generate_ledger(self.root, self.lock)
        with self.assertRaises(tool.SpecificationError):
            tool.release_check(self.root, {**ledger, "requirements": []}, alpha=True)
        row = ledger["requirements"][0]
        row["review"]["status"] = "not-a-real-status"
        with self.assertRaises(tool.SpecificationError):
            tool.release_check(self.root, ledger, alpha=True)

    def test_source_version_is_alpha_reads_the_given_root_and_fails_closed(self) -> None:
        self.assertFalse(tool.source_version_is_alpha(self.root))
        self.write_json(tool.VERSION_FILE, {"version": "0.1.0-alpha"})
        self.assertTrue(tool.source_version_is_alpha(self.root))
        self.write_json(tool.VERSION_FILE, {"version": "1.0.0-rc9"})
        self.assertFalse(tool.source_version_is_alpha(self.root))
        (self.root / tool.VERSION_FILE).write_bytes(b"{not json")
        self.assertFalse(tool.source_version_is_alpha(self.root))

    def test_alpha_version_rejects_nested_json_exceeding_parser_limit(self) -> None:
        depth = NESTING_DEPTH
        nested = b"[" * depth + b"0" + b"]" * depth
        (self.root / tool.VERSION_FILE).write_bytes(
            b'{"version":"0.1.0-alpha","metadata":' + nested + b"}"
        )
        self.assertFalse(tool.source_version_is_alpha(self.root))

    def test_alpha_version_rejects_integer_conversion_limit(self) -> None:
        (self.root / tool.VERSION_FILE).write_bytes(b'{"version":"0.1.0-alpha"}')
        with mock.patch.object(tool.json, "loads", side_effect=ValueError("integer conversion limit")):
            self.assertFalse(tool.source_version_is_alpha(self.root))

    def test_arbitrary_hashed_files_do_not_prove_native_execution(self) -> None:
        ledger = tool.generate_ledger(self.root, self.lock)
        ledger["semanticCoverageReviewed"] = True
        row = ledger["requirements"][0]
        row["review"] = {"status": "reviewed", "note": "Checked contract.", "roles": ["client"]}
        row["implementation"]["status"] = "qualified"
        row["implementation"]["testIds"] = ["ReaderPreservesExactBytes"]
        report = b'{"not":"native test evidence"}'
        (self.root / "receipt.json").write_bytes(report)
        row["implementation"]["nativeEvidence"] = [
            {
                "framework": framework,
                "rid": rid,
                "report": "receipt.json",
                "sha256": tool.sha256(report),
            }
            for framework in tool.FRAMEWORKS
            for rid in tool.RIDS
        ]
        with self.assertRaisesRegex(tool.SpecificationError, "Native execution receipt is invalid"):
            tool.release_check(self.root, ledger)

    def schema_one_release_ledger(self) -> dict:
        ledger = tool.generate_ledger(self.root, self.lock)
        ledger["semanticCoverageReviewed"] = True
        row = ledger["requirements"][0]
        row["review"] = {"status": "reviewed", "note": "Fixture reviewed.", "roles": ["client"]}
        row["implementation"]["status"] = "qualified"
        row["implementation"]["testIds"] = ["ReaderPreservesExactBytes"]
        for framework in ("net8.0", "net10.0", "net11.0"):
            for rid in ("win-x64", "win-arm64", "linux-x64", "linux-arm64"):
                receipt = {
                    "schemaVersion": 1,
                    "framework": framework,
                    "rid": rid,
                    "nativeExecutable": True,
                    "passedTestIds": ["ReaderPreservesExactBytes"],
                    "failedTestIds": [],
                    "skippedTestIds": [],
                }
                path = f"{framework}-{rid}.json"
                data = tool.encoded(receipt)
                (self.root / path).write_bytes(data)
                row["implementation"]["nativeEvidence"].append(
                    {"framework": framework, "rid": rid, "report": path, "sha256": tool.sha256(data)}
                )
        return ledger

    def test_release_checks_each_receipt_tfm_rid_tests_and_failure_counts(self) -> None:
        ledger = self.schema_one_release_ledger()
        row = ledger["requirements"][0]
        with self.assertRaisesRegex(tool.SpecificationError, "not source-bound or release-qualified"):
            tool.release_check(self.root, ledger)
        for index in (0, -1):
            entry = row["implementation"]["nativeEvidence"][index]
            path = self.root / entry["report"]
            original = path.read_bytes()
            receipt = tool.read_json(path)
            for key, value in (
                ("schemaVersion", True),
                ("schemaVersion", 2),
                ("framework", "net7.0"),
                ("rid", "linux-riscv64"),
                ("nativeExecutable", False),
                ("passedTestIds", []),
                ("passedTestIds", ["ReaderPreservesExactBytes", 1]),
                ("failedTestIds", ["FailedTest"]),
                ("skippedTestIds", ["ReaderPreservesExactBytes"]),
            ):
                data = tool.encoded({**receipt, key: value})
                path.write_bytes(data)
                entry["sha256"] = tool.sha256(data)
                with self.subTest(index=index, key=key, value=value), self.assertRaisesRegex(
                    tool.SpecificationError, "Native execution receipt is invalid"
                ):
                    tool.release_check(self.root, ledger)
            path.write_bytes(original)
            entry["sha256"] = tool.sha256(original)

    def test_release_rejects_unbound_receipts_even_when_all_cells_and_test_ids_match(self) -> None:
        ledger = self.schema_one_release_ledger()
        row = ledger["requirements"][0]
        before = {
            entry["report"]: (self.root / entry["report"]).read_bytes()
            for entry in row["implementation"]["nativeEvidence"]
        }

        with self.assertRaisesRegex(tool.SpecificationError, "not source-bound or release-qualified"):
            tool.release_check(self.root, ledger)

        self.assertEqual(
            {name: (self.root / name).read_bytes() for name in before},
            before,
        )

    def test_release_rejects_self_asserted_source_metadata_on_schema_one_receipts(self) -> None:
        ledger = self.schema_one_release_ledger()
        for entry in ledger["requirements"][0]["implementation"]["nativeEvidence"]:
            path = self.root / entry["report"]
            receipt = tool.read_json(path)
            receipt.update({
                "releaseQualified": True,
                "sourceCommit": "a" * 40,
                "sourceSha256": "b" * 64,
                "project": "Example.Tests",
                "trxSha256": "c" * 64,
                "proofSha256": "d" * 64,
            })
            data = tool.encoded(receipt)
            path.write_bytes(data)
            entry["sha256"] = tool.sha256(data)

        with self.assertRaisesRegex(tool.SpecificationError, "not source-bound or release-qualified"):
            tool.release_check(self.root, ledger)

    def test_release_still_requires_every_native_cell(self) -> None:
        ledger = self.schema_one_release_ledger()
        evidence = ledger["requirements"][0]["implementation"]["nativeEvidence"]
        for count in (0, len(evidence) - 1):
            with self.subTest(count=count):
                candidate = copy.deepcopy(ledger)
                candidate["requirements"][0]["implementation"]["nativeEvidence"] = evidence[:count]
                with self.assertRaisesRegex(tool.SpecificationError, "cells are incomplete"):
                    tool.release_check(self.root, candidate)

    def test_alpha_exception_does_not_read_native_receipts(self) -> None:
        ledger = self.schema_one_release_ledger()
        entry = ledger["requirements"][0]["implementation"]["nativeEvidence"][0]
        (self.root / entry["report"]).unlink()

        tool.release_check(self.root, ledger, alpha=True)
        with self.assertRaisesRegex(tool.SpecificationError, "Native report is missing or changed"):
            tool.release_check(self.root, ledger)

    def test_release_receipt_cannot_change_between_hash_and_parse(self) -> None:
        ledger = self.schema_one_release_ledger()
        evidence = ledger["requirements"][0]["implementation"]["nativeEvidence"][0]
        path = self.root / evidence["report"]
        passing = path.read_bytes()
        receipt = tool.read_json(path)
        receipt["failedTestIds"] = ["FailedTest"]
        failing = tool.encoded(receipt)
        path.write_bytes(failing)
        evidence["sha256"] = tool.sha256(failing)
        digest = tool.sha256
        swapped = False

        def replace_after_hash(data: bytes) -> str:
            nonlocal swapped
            result = digest(data)
            if data == failing and not swapped:
                path.write_bytes(passing)
                swapped = True
            return result

        with mock.patch.object(tool, "sha256", side_effect=replace_after_hash):
            with self.assertRaisesRegex(tool.SpecificationError, "Native report is missing or changed"):
                tool.release_check(self.root, ledger)
        self.assertTrue(swapped)
        self.assertEqual(path.read_bytes(), passing)


if __name__ == "__main__":
    unittest.main()
