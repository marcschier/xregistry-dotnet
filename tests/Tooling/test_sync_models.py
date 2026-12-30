# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

from __future__ import annotations

from contextlib import redirect_stderr
import importlib.util
from io import StringIO
import json
from pathlib import Path
import subprocess
import tempfile
from typing import TypedDict
import unittest
from unittest import mock


ROOT = Path(__file__).resolve().parents[2]
HTTP_SELECTOR_SOURCE_ID = "pr571-a1da400e"
SPEC = importlib.util.spec_from_file_location("model_sync", ROOT / "eng" / "sync_models.py")
assert SPEC is not None and SPEC.loader is not None
tool = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(tool)


class SuccessorModel(TypedDict):
    sourceId: str
    path: str
    kind: str
    file: str
    bytes: int
    sha256: str


class ModelResourceSynchronizationTests(unittest.TestCase):
    def test_retained_draft_sources_disable_git_text_conversion(self) -> None:
        manifest = json.loads((ROOT / tool.DRAFT_MODELS).read_text(encoding="utf-8"))
        for entry in manifest["models"].values():
            path = entry["file"]
            with self.subTest(path=path):
                result = subprocess.run(
                    ["git", "check-attr", "text", "--", path], cwd=ROOT,
                    capture_output=True, text=True, check=True, timeout=10,
                )
                self.assertEqual(f"{path}: text: unset", result.stdout.strip())

    def test_staged_draft_model_bytes_match_the_pinned_hashes(self) -> None:
        manifest = json.loads((ROOT / tool.DRAFT_MODELS).read_text(encoding="utf-8"))
        for entry in manifest["models"].values():
            with self.subTest(path=entry["file"]):
                result = subprocess.run(
                    ["git", "show", ":" + entry["file"]], cwd=ROOT,
                    capture_output=True, check=True, timeout=10,
                )
                self.assertEqual(entry["sha256"], tool.source_tool.sha256(result.stdout))

    def test_durable_http_probe_requires_every_scoped_model_group(self) -> None:
        spec = importlib.util.spec_from_file_location("file_server_probe", ROOT / "eng" / "verify_file_server.py")
        assert spec is not None and spec.loader is not None
        probe = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(probe)
        expected = set()
        for path in (ROOT / "src" / "XRegistry.Models" / "Resources").glob("*.json"):
            # The default FileServer preset excludes the opt-in Descriptor model.
            if path.name == "descriptor.json":
                continue
            model = json.loads(path.read_text(encoding="utf-8"))
            expected.update(group for group in model.get("groups", {}) if not group.startswith("$"))
        self.assertIn("apigroups", expected)
        self.assertIn("publications", expected)
        self.assertIn("thingmodelgroups", expected)
        self.assertIn("thingdescriptiongroups", expected)
        self.assertEqual(expected, probe.GROUPS)

    def setUp(self) -> None:
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        self.sources = {
            path: f'{{"source":"{name}"}}\n'.encode()
            for name, path in tool.MODELS.items()
        }
        def message_model(query: dict) -> bytes:
            return json.dumps({"groups": {"messagegroups": {"resources": {"messages": {
                "attributes": {"protocol": {"ifvalues": {"HTTP": {"siblingattributes": {
                    "protocoloptions": {"attributes": {"query": query, "status": {"type": "string"}}}
                }}}}}
            }}}}}).encode()
        self.sources[tool.MODELS["message"]] = message_model({"type": "map", "item": {"type": "string"}})
        self.selected_query = {"type": "array", "item": {"type": "object"}}
        self.api_source = b'{"source":"api"}\n'
        self.api_source_path = "tests/Conformance/DraftSources/api/model.json"
        self.write_draft_manifest()
        self.sources["LICENSE"] = b"Independent fixture license.\r\n"
        self.lock = {
            "fileCount": len(self.sources),
            "files": [
                {"path": path, "bytes": len(data), "sha256": tool.source_tool.sha256(data)}
                for path, data in self.sources.items()
            ],
        }
        for path, data in self.sources.items():
            target = self.root / tool.source_tool.CORPUS / path
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
        self.registry_successor = self.create_successor_source(
            tool.SUCCESSOR_MODELS["registry"], tool.MODELS["registry"], self.sources[tool.MODELS["registry"]])
        self.openusd_successor = self.create_successor_source(
            tool.SUCCESSOR_MODELS["openusd"], tool.MODELS["openusd"], self.sources[tool.MODELS["openusd"]])
        self.http_selector_sources = self.create_http_selector_sources()
        self.message_query_source = self.create_successor_source(
            tool.MESSAGE_SOURCE, tool.MODELS["message"], message_model(self.selected_query))
        self.enterContext(mock.patch.object(tool.source_tool, "successor_sources",
                                           return_value=[self.registry_successor, self.openusd_successor, self.message_query_source,
                                                         *self.http_selector_sources]))

    def create_successor_source(self, source_id: str, path: str, data: bytes) -> SuccessorModel:
        relative = f"tests/Conformance/Successors/{source_id}/{path}"
        target = self.root / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        return {
            "sourceId": source_id,
            "path": path,
            "kind": "artifact",
            "file": relative,
            "bytes": len(data),
            "sha256": tool.source_tool.sha256(data),
        }

    def create_http_selector_sources(self) -> list[SuccessorModel]:
        files = {
            "endpoint/model.json": b'{"protocol":"HTTP/2"}\n',
            "message/model.json": b'{"protocol":"HTTP/3"}\n',
            "workingdrafts/models/media-endpoints/sources/endpoint-model.source.json":
                b'{"protocol":"HTTP/1.1"}\n',
            "workingdrafts/models/media-endpoints/sources/message-model.source.json":
                b'{"protocol":"HTTP/2"}\n',
        }
        return [self.create_successor_source(HTTP_SELECTOR_SOURCE_ID, path, data)
                for path, data in files.items()]

    def write_draft_manifest(self) -> None:
        draft_path = self.root / self.api_source_path
        draft_path.parent.mkdir(parents=True, exist_ok=True)
        draft_path.write_bytes(self.api_source)
        manifest_path = self.root / tool.DRAFT_MODELS
        manifest_path.parent.mkdir(parents=True, exist_ok=True)
        manifest_path.write_text(
            json.dumps({
                "schemaVersion": 1,
                "models": {
                    "api": {
                        "sourceRepository": "https://github.com/marcschier/xregistry-drafts",
                        "sourceCommit": "5f9d0134407927c0fae3b95e0aa844548e3756d6",
                        "sourcePath": "workingdrafts/models/api/model.json",
                        "file": self.api_source_path,
                        "sha256": tool.source_tool.sha256(self.api_source),
                    }
                },
            }),
            encoding="utf-8",
        )

    def synchronize(self, check: bool) -> None:
        with (
            mock.patch.object(tool.source_tool, "verify_corpus", return_value=self.lock),
        ):
            tool.synchronize(self.root, check)

    def test_copy_and_check_preserve_every_source_byte_and_license(self) -> None:
        self.synchronize(False)
        self.synchronize(True)
        directory = self.root / "src" / "XRegistry.Models" / "Resources"
        for name, path in tool.MODELS.items():
            with self.subTest(name=name):
                if name == "message":
                    expected = json.loads(self.sources[path])
                    tool.message_protocols(expected)["HTTP"]["siblingattributes"]["protocoloptions"]["attributes"]["query"] = {
                        "type": "array", "item": {"type": "any"}}
                    self.assertEqual(json.loads((directory / "message.json").read_bytes()), expected)
                    continue
                self.assertEqual((directory / (name + ".json")).read_bytes(), self.sources[path])
        for name, entry in zip(tool.HTTP_SELECTOR_MODELS, self.http_selector_sources, strict=True):
            with self.subTest(name=name):
                self.assertEqual((directory / (name + ".json")).read_bytes(),
                                 (self.root / entry["file"]).read_bytes())
        self.assertEqual((directory / "api.json").read_bytes(), self.api_source)
        self.assertEqual((directory / "LICENSE").read_bytes(), b"Independent fixture license.\r\n")

    def test_check_rejects_changed_resource_without_overwriting_it(self) -> None:
        self.synchronize(False)
        model = self.root / "src/XRegistry.Models/Resources/core.json"
        model.write_bytes(b"changed")
        with self.assertRaisesRegex(tool.source_tool.SpecificationError, "stale"):
            self.synchronize(True)
        self.assertEqual(model.read_bytes(), b"changed")

    def test_missing_pinned_model_and_unclassified_resource_are_errors(self) -> None:
        missing = {
            "fileCount": len(self.sources) - 1,
            "files": [entry for entry in self.lock["files"] if entry["path"] != "core/model.json"],
        }
        with mock.patch.object(tool.source_tool, "verify_corpus", return_value=missing):
            with self.assertRaisesRegex(tool.source_tool.SpecificationError, "missing"):
                tool.synchronize(self.root, False)
        self.synchronize(False)
        other = self.root / "src/XRegistry.Models/Resources/unclassified.json"
        other.write_bytes(b"{}")
        with self.assertRaisesRegex(tool.source_tool.SpecificationError, "unclassified"):
            self.synchronize(True)

    def test_added_model_requires_valid_draft_provenance(self) -> None:
        (self.root / self.api_source_path).write_bytes(b'{"changed":"api"}\n')
        with mock.patch.object(tool.source_tool, "verify_corpus", return_value=self.lock):
            with self.assertRaisesRegex(tool.source_tool.SpecificationError, "hash mismatch"):
                tool.synchronize(self.root, False)

    def test_draft_names_cannot_replace_pinned_or_http_selector_resources(self) -> None:
        self.synchronize(False)
        directory = self.root / "src" / "XRegistry.Models" / "Resources"
        before = {path.name: path.read_bytes() for path in directory.iterdir()}
        manifest_path = self.root / tool.DRAFT_MODELS
        original = json.loads(manifest_path.read_text(encoding="utf-8"))
        for name in (*tool.MODELS, *tool.HTTP_SELECTOR_MODELS):
            manifest = dict(original)
            manifest["models"] = dict(original["models"])
            manifest["models"][name] = dict(manifest["models"]["api"])
            manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
            self.assertNotEqual(before[name + ".json"], self.api_source)
            for check in (False, True):
                with self.subTest(name=name, check=check):
                    with self.assertRaises(tool.source_tool.SpecificationError) as error:
                        self.synchronize(check)
                    self.assertEqual(
                        str(error.exception),
                        f"Working-draft model resource name conflicts: {name}.json",
                    )
                    self.assertEqual({path.name: path.read_bytes() for path in directory.iterdir()}, before)

    def test_http_selector_name_cannot_replace_an_existing_resource(self) -> None:
        directory = self.root / "src" / "XRegistry.Models" / "Resources"
        for name in ("core", "CORE", "HTTP-ENDPOINT-MODEL"):
            for check in (False, True):
                with self.subTest(name=name, check=check), \
                        mock.patch.dict(tool.HTTP_SELECTOR_MODELS, {name: "endpoint/model.json"}):
                    with self.assertRaises(tool.source_tool.SpecificationError) as error:
                        self.synchronize(check)
                    self.assertEqual(
                        str(error.exception), f"Selected model resource name conflicts: {name}.json")
                    self.assertFalse(directory.exists())

    def test_draft_name_cannot_replace_a_case_variant_http_selector_resource(self) -> None:
        directory = self.root / "src" / "XRegistry.Models" / "Resources"
        with mock.patch.dict(tool.HTTP_SELECTOR_MODELS, {"API": "endpoint/model.json"}):
            for check in (False, True):
                with self.subTest(check=check):
                    with self.assertRaises(tool.source_tool.SpecificationError) as error:
                        self.synchronize(check)
                    self.assertEqual(
                        str(error.exception), "Working-draft model resource name conflicts: api.json")
                    self.assertFalse(directory.exists())

    def test_pinned_resource_names_cannot_differ_only_in_case(self) -> None:
        directory = self.root / "src" / "XRegistry.Models" / "Resources"
        with mock.patch.dict(tool.MODELS, {"CORE": "core/model.json"}):
            for check in (False, True):
                with self.subTest(check=check):
                    with self.assertRaises(tool.source_tool.SpecificationError) as error:
                        self.synchronize(check)
                    self.assertEqual(
                        str(error.exception), "Pinned model resource names conflict case-insensitively.")
                    self.assertFalse(directory.exists())

    def test_pinned_model_name_cannot_shadow_the_license(self) -> None:
        directory = self.root / "src" / "XRegistry.Models" / "Resources"
        with mock.patch.dict(tool.MODELS, {"LICENSE": "core/model.json"}):
            for check in (False, True):
                with self.subTest(check=check):
                    with self.assertRaises(tool.source_tool.SpecificationError) as error:
                        self.synchronize(check)
                    self.assertEqual(str(error.exception), "Pinned model resource name conflicts: LICENSE")
                    self.assertFalse(directory.exists())

    def test_draft_model_byte_limit_is_inclusive_and_precedes_resource_writes(self) -> None:
        limit = 4096
        self.api_source = b"{}" + b" " * (limit - 2)
        self.write_draft_manifest()
        with mock.patch.object(tool.source_tool, "MAX_JSON_BYTES", limit):
            self.synchronize(False)
            directory = self.root / "src" / "XRegistry.Models" / "Resources"
            before = {path.name: path.read_bytes() for path in directory.iterdir()}
            self.assertEqual(before["api.json"], self.api_source)

            self.api_source = b"{}" + b" " * (limit - 1)
            self.write_draft_manifest()
            with self.assertRaisesRegex(tool.source_tool.SpecificationError, "JSON byte limit exceeded"):
                self.synchronize(False)
            self.assertEqual({path.name: path.read_bytes() for path in directory.iterdir()}, before)

    def test_draft_model_read_requests_at_most_the_limit_plus_one_byte(self) -> None:
        limit = 4096
        draft = self.root / self.api_source_path
        stream = mock.MagicMock()
        stream.__enter__.return_value = stream
        stream.read.return_value = b"x" * (limit + 1)
        original_open = Path.open

        def open_path(path: Path, *args, **kwargs):
            if path == draft:
                return stream
            return original_open(path, *args, **kwargs)

        with mock.patch.object(tool.source_tool, "MAX_JSON_BYTES", limit), \
                mock.patch.object(Path, "open", autospec=True, side_effect=open_path):
            with self.assertRaisesRegex(tool.source_tool.SpecificationError, "JSON byte limit exceeded"):
                self.synchronize(False)
        stream.read.assert_called_once_with(limit + 1)
        self.assertFalse((self.root / "src" / "XRegistry.Models" / "Resources").exists())

    def test_draft_manifest_byte_limit_is_inclusive_and_precedes_resource_writes(self) -> None:
        limit = 4096
        manifest = self.root / tool.DRAFT_MODELS
        original = manifest.read_bytes()
        self.assertLess(len(original), limit)
        manifest.write_bytes(original + b" " * (limit - len(original)))
        with mock.patch.object(tool.source_tool, "MAX_JSON_BYTES", limit):
            self.synchronize(False)
            directory = self.root / "src" / "XRegistry.Models" / "Resources"
            before = {path.name: path.read_bytes() for path in directory.iterdir()}
            manifest.write_bytes(original + b" " * (limit + 1 - len(original)))
            with self.assertRaisesRegex(tool.source_tool.SpecificationError, "JSON byte limit exceeded"):
                self.synchronize(False)
            self.assertEqual({path.name: path.read_bytes() for path in directory.iterdir()}, before)

    def test_draft_manifest_reread_is_bounded_before_resource_writes(self) -> None:
        limit = 4096
        manifest = self.root / tool.DRAFT_MODELS
        replacement = b" " * (limit + 1)
        read_json_bytes = tool.source_tool.read_json_bytes

        def enlarge_after_draft_read(path: Path) -> bytes:
            data = read_json_bytes(path)
            if path == self.root / self.api_source_path:
                manifest.write_bytes(replacement)
            return data

        with mock.patch.object(tool.source_tool, "MAX_JSON_BYTES", limit), \
                mock.patch.object(tool.source_tool, "read_json_bytes", side_effect=enlarge_after_draft_read):
            with self.assertRaisesRegex(tool.source_tool.SpecificationError, "JSON byte limit exceeded"):
                self.synchronize(False)
        self.assertEqual(manifest.read_bytes(), replacement)
        self.assertFalse((self.root / "src" / "XRegistry.Models" / "Resources").exists())

    def test_changed_draft_manifest_is_rejected_before_resource_writes(self) -> None:
        self.synchronize(False)
        directory = self.root / "src" / "XRegistry.Models" / "Resources"
        (directory / "core.json").write_bytes(b"unrelated existing change")
        before = {path.name: path.read_bytes() for path in directory.iterdir()}
        manifest = self.root / tool.DRAFT_MODELS
        original = manifest.read_bytes()
        replacement = original + b" "
        read_json_bytes = tool.source_tool.read_json_bytes

        def change_after_draft_read(path: Path) -> bytes:
            data = read_json_bytes(path)
            if path == self.root / self.api_source_path:
                manifest.write_bytes(replacement)
            return data

        for check in (False, True):
            with self.subTest(check=check):
                manifest.write_bytes(original)
                with mock.patch.object(tool.source_tool, "read_json_bytes", side_effect=change_after_draft_read):
                    with self.assertRaisesRegex(
                        tool.source_tool.SpecificationError, "working-draft model manifest changed"
                    ):
                        self.synchronize(check)
                self.assertEqual(manifest.read_bytes(), replacement)
                self.assertEqual({path.name: path.read_bytes() for path in directory.iterdir()}, before)

    def test_removed_draft_manifest_is_rejected_before_resource_writes(self) -> None:
        manifest = self.root / tool.DRAFT_MODELS
        read_json_bytes = tool.source_tool.read_json_bytes

        def remove_after_draft_read(path: Path) -> bytes:
            data = read_json_bytes(path)
            if path == self.root / self.api_source_path:
                manifest.unlink()
            return data

        with mock.patch.object(tool.source_tool, "read_json_bytes", side_effect=remove_after_draft_read):
            with self.assertRaisesRegex(tool.source_tool.SpecificationError, "working-draft model manifest changed"):
                self.synchronize(False)
        self.assertFalse(manifest.exists())
        self.assertFalse((self.root / "src" / "XRegistry.Models" / "Resources").exists())

    def test_cli_reports_a_removed_draft_manifest(self) -> None:
        manifest = self.root / tool.DRAFT_MODELS
        read_json_bytes = tool.source_tool.read_json_bytes
        stderr = StringIO()

        def remove_after_draft_read(path: Path) -> bytes:
            data = read_json_bytes(path)
            if path == self.root / self.api_source_path:
                manifest.unlink()
            return data

        with mock.patch.object(tool, "ROOT", self.root), \
                mock.patch.object(tool.source_tool, "verify_corpus", return_value=self.lock), \
                mock.patch.object(tool.source_tool, "read_json_bytes", side_effect=remove_after_draft_read), \
                redirect_stderr(stderr):
            self.assertEqual(tool.main(["--check"]), 1)
        self.assertIn("working-draft model manifest changed during synchronization", stderr.getvalue())
        self.assertFalse((self.root / "src" / "XRegistry.Models" / "Resources").exists())

    def test_draft_manifest_recheck_does_not_follow_a_replaced_link(self) -> None:
        manifest = self.root / tool.DRAFT_MODELS
        read_json_bytes = tool.source_tool.read_json_bytes
        is_symlink = Path.is_symlink
        replaced = False

        def replace_after_draft_read(path: Path) -> bytes:
            nonlocal replaced
            data = read_json_bytes(path)
            if path == self.root / self.api_source_path:
                replaced = True
            return data

        def detect_replacement(path: Path) -> bool:
            return (path == manifest and replaced) or is_symlink(path)

        with mock.patch.object(tool.source_tool, "read_json_bytes", side_effect=replace_after_draft_read), \
                mock.patch.object(Path, "is_symlink", autospec=True, side_effect=detect_replacement):
            with self.assertRaisesRegex(tool.source_tool.SpecificationError, "Source path traverses a link"):
                self.synchronize(False)
        self.assertTrue(replaced)
        self.assertFalse((self.root / "src" / "XRegistry.Models" / "Resources").exists())

    def test_draft_manifest_recheck_uses_the_snapshot_that_was_parsed(self) -> None:
        manifest = self.root / tool.DRAFT_MODELS
        original = manifest.read_bytes()
        changed = json.loads(original)
        changed["models"]["api"]["sha256"] = "0" * 64
        replacement = json.dumps(changed).encode("utf-8")
        read_json_bytes = tool.source_tool.read_json_bytes
        manifest_reads = 0

        def replace_on_second_read(path: Path) -> bytes:
            nonlocal manifest_reads
            if path == manifest:
                manifest_reads += 1
                return original if manifest_reads == 1 else replacement
            return read_json_bytes(path)

        with mock.patch.object(tool.source_tool, "read_json_bytes", side_effect=replace_on_second_read):
            with self.assertRaisesRegex(tool.source_tool.SpecificationError, "working-draft model manifest changed"):
                self.synchronize(False)
        self.assertEqual(manifest_reads, 2)
        self.assertEqual(manifest.read_bytes(), original)
        self.assertFalse((self.root / "src" / "XRegistry.Models" / "Resources").exists())

    def test_unchanged_draft_manifest_is_rechecked_without_rewriting_resources(self) -> None:
        self.synchronize(False)
        directory = self.root / "src" / "XRegistry.Models" / "Resources"
        before = {path.name: (path.read_bytes(), path.stat().st_mtime_ns) for path in directory.iterdir()}
        manifest = self.root / tool.DRAFT_MODELS
        read_json_bytes = tool.source_tool.read_json_bytes
        manifest_reads = 0

        def count_manifest_reads(path: Path) -> bytes:
            nonlocal manifest_reads
            if path == manifest:
                manifest_reads += 1
            return read_json_bytes(path)

        for check in (False, True):
            with self.subTest(check=check):
                manifest_reads = 0
                with mock.patch.object(tool.source_tool, "read_json_bytes", side_effect=count_manifest_reads):
                    self.synchronize(check)
                self.assertEqual(manifest_reads, 2)
                self.assertEqual(
                    {path.name: (path.read_bytes(), path.stat().st_mtime_ns) for path in directory.iterdir()},
                    before,
                )

    def test_selected_successor_model_replaces_historical_model_without_rewriting_source(self) -> None:
        successor = b'{"binding":"selected"}\n'
        selected = self.create_successor_source(tool.SUCCESSOR_MODELS["registry"], tool.MODELS["registry"], successor)
        with (
            mock.patch.object(tool.source_tool, "verify_corpus", return_value=self.lock),
            mock.patch.object(tool.source_tool, "successor_sources",
                              return_value=[selected, self.openusd_successor, self.message_query_source, *self.http_selector_sources]),
        ):
            tool.synchronize(self.root, False)
            tool.synchronize(self.root, True)
        self.assertEqual(successor, (self.root / "src/XRegistry.Models/Resources/registry.json").read_bytes())
        self.assertEqual(successor, (self.root / selected["file"]).read_bytes())

    def test_changed_selected_successor_models_are_rejected_before_resource_writes(self) -> None:
        for entry in (self.registry_successor, self.openusd_successor, self.message_query_source, self.http_selector_sources[0]):
            with self.subTest(path=entry["file"]):
                path = self.root / entry["file"]
                original = path.read_bytes()
                replacement = bytes([original[0] ^ 1]) + original[1:]
                path.write_bytes(replacement)
                try:
                    with self.assertRaisesRegex(tool.source_tool.SpecificationError, "Source hash mismatch"):
                        self.synchronize(False)
                    self.assertFalse((self.root / "src/XRegistry.Models/Resources").exists())
                finally:
                    path.write_bytes(original)

    def test_new_correction_manifest_is_rejected_before_resource_writes(self) -> None:
        read_json_bytes = tool.source_tool.read_json_bytes

        def add_after_snapshot(path: Path) -> bytes:
            result = read_json_bytes(path)
            if path == self.root / tool.DRAFT_MODELS:
                manifest = self.root / tool.source_tool.CORRECTIONS
                manifest.parent.mkdir(parents=True, exist_ok=True)
                manifest.write_bytes(b"{}")
            return result

        with mock.patch.object(tool.source_tool, "read_json_bytes", side_effect=add_after_snapshot):
            with self.assertRaisesRegex(tool.source_tool.SpecificationError,
                                        "correction manifest or inventory changed"):
                self.synchronize(False)
        self.assertFalse((self.root / "src/XRegistry.Models/Resources").exists())

    def test_selected_successor_model_cannot_silently_fall_back_to_historical_model(self) -> None:
        with (
            mock.patch.object(tool.source_tool, "verify_corpus", return_value=self.lock),
            mock.patch.object(tool.source_tool, "successor_sources", return_value=[self.message_query_source]),
        ):
            with self.assertRaisesRegex(tool.source_tool.SpecificationError, "successor model is missing"):
                tool.synchronize(self.root, False)

    def test_selected_http_selector_model_cannot_silently_fall_back_to_historical_model(self) -> None:
        selected = [self.registry_successor, self.openusd_successor, self.message_query_source, *self.http_selector_sources[:-1]]
        with (
            mock.patch.object(tool.source_tool, "verify_corpus", return_value=self.lock),
            mock.patch.object(tool.source_tool, "successor_sources", return_value=selected),
        ):
            with self.assertRaisesRegex(tool.source_tool.SpecificationError, "selected HTTP selector model is missing"):
                tool.synchronize(self.root, False)

    def test_missing_message_query_source_cannot_publish_historical_map(self) -> None:
        with mock.patch.object(tool.source_tool, "successor_sources",
                               return_value=[self.registry_successor, *self.http_selector_sources]):
            with self.assertRaisesRegex(tool.source_tool.SpecificationError, "selected Message protocol source is missing"):
                self.synchronize(False)
        self.assertFalse((self.root / "src/XRegistry.Models/Resources").exists())

    def test_draft_repository_must_be_a_canonical_github_repository_url(self) -> None:
        manifest_path = self.root / tool.DRAFT_MODELS
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        manifest["models"]["api"]["sourceRepository"] = "https://example.com/owner/repo"
        manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
        with mock.patch.object(tool.source_tool, "verify_corpus", return_value=self.lock):
            with self.assertRaisesRegex(tool.source_tool.SpecificationError, "provenance"):
                tool.synchronize(self.root, False)


if __name__ == "__main__":
    unittest.main()
