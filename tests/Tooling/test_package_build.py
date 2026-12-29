# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

from contextlib import contextmanager, redirect_stderr
import importlib.util
import io
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile


ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("package_build_test_tool", ROOT / "eng" / "package_build.py")
assert SPEC is not None and SPEC.loader is not None
tool = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(tool)


class PackageBuildTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)

    def package(self, suffix, version="1.0.0-rc4", commit="1" * 40,
                frameworks=("net8.0", "net10.0", "net11.0"), nuspec=None, assets=None):
        name = f"XRegistry.{version}.{suffix}"
        with zipfile.ZipFile(self.root / name, "w") as archive:
            manifest = nuspec if nuspec is not None else f"""
                <package><metadata><id>XRegistry</id><version>{version}</version>
                <repository url="https://github.com/marcschier/xregistry-dotnet" commit="{commit}" />
                </metadata></package>
                """
            archive.writestr("XRegistry.nuspec", manifest)
            if assets is None:
                extension = "dll" if suffix == "nupkg" else "pdb"
                assets = [(f"lib/{framework}/XRegistry.{extension}", b"fixture") for framework in frameworks]
            for asset, contents in assets:
                archive.writestr(asset, contents)
        return self.root / name

    def utf16_manifest(self, encoding, declaration=""):
        commit = "1" * 40
        document = (
            '<?xml version="1.0" encoding="UTF-16"?>'
            f'{declaration}<package><metadata><id>XRegistry</id><version>1.0.0-rc4</version>'
            f'<repository url="{tool.REPOSITORY_URL}" commit="{commit}" />'
            '</metadata></package>'
        )
        if "<!ENTITY" in declaration:
            document = document.replace("<id>XRegistry</id>", "<id>&value;</id>")
        bom = b"\xff\xfe" if encoding == "utf-16-le" else b"\xfe\xff"
        return bom + document.encode(encoding)

    @staticmethod
    def identity_fields():
        return {
            "id": "<id>XRegistry</id>",
            "version": "<version>1.0.0-rc4</version>",
            "repository": f'<repository url="{tool.REPOSITORY_URL}" commit="{"1" * 40}" />',
        }

    def verify_with_manifest(self, manifest, suffix):
        self.package("nupkg", nuspec=manifest if suffix == "nupkg" else None)
        self.package("snupkg", nuspec=manifest if suffix == "snupkg" else None)
        return tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)

    @contextmanager
    def simulated_build(self, source_states):
        projects = (
            tool.inventory.Project("XRegistry", self.root / "XRegistry.csproj", "implemented", False),
            tool.inventory.Project("XRegistry.Models", self.root / "XRegistry.Models.csproj", "implemented", False),
        )
        files = [{"name": "XRegistry.1.0.0-rc4.nupkg", "bytes": 12, "sha256": "a" * 64}]
        (self.root / "version.json").write_text(json.dumps({"version": "1.0.0-rc4"}), encoding="utf-8")
        with patch.object(tool, "source_commit", side_effect=source_states) as sources, \
                patch.object(tool.inventory, "load_inventory", return_value=projects), \
                patch.object(tool, "checked", return_value=b"") as commands, \
                patch.object(tool, "verify_packages", return_value=files) as verify, \
                patch.dict(tool.os.environ, {"GITHUB_REF": "refs/heads/fixture"}):
            yield projects, files, sources, commands, verify

    def test_source_commit_reads_a_clean_worktree_and_valid_head(self):
        commit = "1" * 40
        with patch.object(tool, "checked", side_effect=[b"\n", b"", (commit + "\n").encode()]) as checked:
            self.assertEqual(tool.source_commit(self.root), commit)
        self.assertEqual(checked.call_args_list[0].args, (["git", "rev-parse", "--show-prefix"], self.root))
        self.assertEqual(checked.call_args_list[1].args, ([
            "git", "--no-optional-locks", "status", "--porcelain=v1",
            "--untracked-files=normal", "--ignore-submodules=none", "-z",
        ], self.root))
        self.assertTrue(all(call.kwargs["capture"] for call in checked.call_args_list))
        self.assertEqual(checked.call_args_list[2].args, (["git", "rev-parse", "--verify", "HEAD"], self.root))

    def test_source_commit_rejects_a_parent_repository(self):
        with patch.object(tool, "checked", return_value=b"nested/source/\n") as checked:
            with self.assertRaisesRegex(ValueError, "Git worktree root"):
                tool.source_commit(self.root)
        self.assertEqual(checked.call_count, 1)

    def test_build_rejects_dirty_staged_and_untracked_source_before_packing(self):
        for index, status in enumerate((b" M src/file.cs\0", b"A  src/new.cs\0", b"?? new.cs\0")):
            output = self.root / "artifacts" / f"case-{index}"
            with self.subTest(status=status), \
                    patch.object(tool, "checked", side_effect=[b"\n", status]) as checked, \
                    patch.object(tool, "source_version") as version:
                with self.assertRaisesRegex(ValueError, "clean source worktree"):
                    tool.build(self.root, output)
            self.assertEqual(checked.call_count, 2)
            version.assert_not_called()
            self.assertFalse(output.exists())

    def test_source_commit_rejects_invalid_head_or_failed_git_status(self):
        with patch.object(tool, "checked", side_effect=[b"\n", b"", b"not-a-commit\n"]):
            with self.assertRaisesRegex(ValueError, "real source commit"):
                tool.source_commit(self.root)
        with patch.object(tool, "checked", side_effect=[b"\n", ValueError("git failed")]):
            with self.assertRaisesRegex(ValueError, "git failed"):
                tool.source_commit(self.root)

    def test_cli_reports_dirty_source_without_creating_output(self):
        output = self.root / "artifacts" / "dirty"
        stderr = io.StringIO()
        with patch.object(sys, "argv", ["package_build.py", "--output", str(output)]), \
                patch.object(tool, "source_commit",
                             side_effect=ValueError("Package builds require a clean source worktree.")), \
                redirect_stderr(stderr):
            self.assertEqual(tool.main(), 1)
        self.assertIn("Package build failed: Package builds require a clean source worktree.", stderr.getvalue())
        self.assertFalse(output.exists())

    def test_build_reports_only_when_each_source_check_matches(self):
        commit = "1" * 40
        output = self.root / "artifacts" / "unchanged"
        with self.simulated_build([commit] * 4) as (projects, files, sources, commands, verify):
            report = tool.build(self.root, output)
        self.assertEqual(sources.call_count, len(projects) + 2)
        self.assertEqual(commands.call_count, len(projects))
        for call, project in zip(commands.call_args_list, projects):
            self.assertEqual(call.args[0][:3], ["dotnet", "pack", str(project.path)])
            self.assertIn(f"-p:RepositoryCommit={commit}", call.args[0])
        verify.assert_called_once_with(output, tuple(project.name for project in projects), "1.0.0-rc4", commit)
        self.assertEqual(report["files"], files)
        self.assertEqual(report["commit"], commit)
        self.assertFalse(report["releaseQualified"])
        self.assertEqual(json.loads((output / "package-build.json").read_text(encoding="utf-8")), report)

    def test_build_stops_when_source_changes_after_a_package(self):
        commit = "1" * 40
        states = (
            ValueError("Package builds require a clean source worktree."),
            "2" * 40,
        )
        for index, changed in enumerate(states):
            output = self.root / "artifacts" / f"changed-{index}"
            with self.subTest(changed=changed), \
                    self.simulated_build([commit, changed]) as (_, _, sources, commands, verify):
                with self.assertRaisesRegex(ValueError, "clean source worktree|Source revision changed"):
                    tool.build(self.root, output)
            self.assertEqual(sources.call_count, 2)
            self.assertEqual(commands.call_count, 1)
            verify.assert_not_called()
            self.assertFalse((output / "package-build.json").exists())

    def test_build_rechecks_source_after_verification_before_writing_report(self):
        commit = "1" * 40
        states = (
            ValueError("Package builds require a clean source worktree."),
            "2" * 40,
        )
        for index, changed in enumerate(states):
            output = self.root / "artifacts" / f"final-{index}"
            with self.subTest(changed=changed), \
                    self.simulated_build([commit, commit, commit, changed]) as (_, _, sources, commands, verify):
                with self.assertRaisesRegex(ValueError, "clean source worktree|Source revision changed"):
                    tool.build(self.root, output)
            self.assertEqual(sources.call_count, 4)
            self.assertEqual(commands.call_count, 2)
            verify.assert_called_once()
            self.assertFalse((output / "package-build.json").exists())

    def test_exact_rc4_package_and_symbol_pairs_retain_hashes(self):
        self.package("nupkg")
        self.package("snupkg")
        files = tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)
        self.assertEqual(len(files), 2)
        for record in files:
            self.assertEqual(record["sha256"], tool.file_hash(self.root / record["name"]))
            self.assertEqual(record["bytes"], (self.root / record["name"]).stat().st_size)

    def test_missing_symbols_and_stale_extra_packages_fail(self):
        self.package("nupkg")
        with self.assertRaises(ValueError):
            tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)
        self.package("snupkg")
        self.package("nupkg", version="1.0.0-rc3")
        with self.assertRaises(ValueError):
            tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)

    def test_wrong_source_commit_and_missing_framework_fail(self):
        package = self.package("nupkg", commit="2" * 40)
        self.package("snupkg")
        with self.assertRaises(ValueError):
            tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)
        package.unlink()
        self.package("nupkg", frameworks=("net10.0",))
        with self.assertRaises(ValueError):
            tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)

    def test_each_package_requires_its_exact_nonempty_asset_for_each_framework(self):
        for suffix, extension in (("nupkg", "dll"), ("snupkg", "pdb")):
            for framework in ("net8.0", "net10.0", "net11.0"):
                expected = f"lib/{framework}/XRegistry.{extension}"
                other_extension = "pdb" if extension == "dll" else "dll"
                for defect in ("missing", "wrong-id", "wrong-kind", "nested", "empty"):
                    assets = [
                        (f"lib/{target}/XRegistry.{extension}", b"fixture")
                        for target in ("net8.0", "net10.0", "net11.0") if target != framework
                    ]
                    replacement = {
                        "missing": None,
                        "wrong-id": (f"lib/{framework}/Other.{extension}", b"fixture"),
                        "wrong-kind": (f"lib/{framework}/XRegistry.{other_extension}", b"fixture"),
                        "nested": (f"lib/{framework}/nested/XRegistry.{extension}", b"fixture"),
                        "empty": (expected, b""),
                    }[defect]
                    if replacement is not None:
                        assets.append(replacement)
                    with self.subTest(suffix=suffix, framework=framework, defect=defect):
                        self.package("nupkg", assets=assets if suffix == "nupkg" else None)
                        self.package("snupkg", assets=assets if suffix == "snupkg" else None)
                        with self.assertRaisesRegex(ValueError, re.escape(expected)):
                            tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)

    def test_each_package_rejects_duplicate_exact_asset_paths(self):
        for suffix, extension in (("nupkg", "dll"), ("snupkg", "pdb")):
            for framework in ("net8.0", "net10.0", "net11.0"):
                expected = f"lib/{framework}/XRegistry.{extension}"
                assets = [
                    (f"lib/{target}/XRegistry.{extension}", b"fixture")
                    for target in ("net8.0", "net10.0", "net11.0")
                ]
                assets.append((expected, b"duplicate"))
                with self.subTest(suffix=suffix, framework=framework):
                    if suffix == "nupkg":
                        with self.assertWarnsRegex(UserWarning, "Duplicate name"):
                            self.package("nupkg", assets=assets)
                        self.package("snupkg")
                    else:
                        self.package("nupkg")
                        with self.assertWarnsRegex(UserWarning, "Duplicate name"):
                            self.package("snupkg", assets=assets)
                    with self.assertRaisesRegex(ValueError, re.escape(expected)):
                        tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)

    def test_asset_byte_limit_is_inclusive_for_packages_and_symbols(self):
        self.package("nupkg")
        self.package("snupkg")
        with patch.object(tool, "MAX_ASSET_BYTES", len(b"fixture")):
            self.assertEqual(len(tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)), 2)
        for suffix, extension in (("nupkg", "dll"), ("snupkg", "pdb")):
            for other_suffix, other_extension in (("nupkg", "dll"), ("snupkg", "pdb")):
                contents = b"fixture" if other_suffix == suffix else b"123456"
                assets = [(f"lib/{framework}/XRegistry.{other_extension}", contents)
                          for framework in ("net8.0", "net10.0", "net11.0")]
                self.package(other_suffix, assets=assets)
            expected = f"lib/net8.0/XRegistry.{extension}"
            with self.subTest(suffix=suffix), patch.object(tool, "MAX_ASSET_BYTES", len(b"fixture") - 1):
                with self.assertRaisesRegex(ValueError, re.escape(expected)):
                    tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)

    def test_each_package_rejects_an_asset_stream_shorter_than_its_header(self):
        self.package("nupkg")
        self.package("snupkg")
        original_read = zipfile.ZipExtFile.read
        for extension in ("dll", "pdb"):
            expected = f"lib/net10.0/XRegistry.{extension}"

            def read(stream, size=-1):
                if stream.name == expected:
                    return b""
                return original_read(stream, size)

            with self.subTest(extension=extension), patch.object(zipfile.ZipExtFile, "read", new=read):
                with self.assertRaisesRegex(ValueError, re.escape(expected)):
                    tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)

    def test_each_package_rejects_an_asset_stream_over_the_byte_limit(self):
        self.package("nupkg")
        self.package("snupkg")
        original_read = zipfile.ZipExtFile.read
        for extension in ("dll", "pdb"):
            expected = f"lib/net10.0/XRegistry.{extension}"

            def read(stream, size=-1):
                if stream.name == expected:
                    return b"x" * (len(b"fixture") + 1)
                return original_read(stream, size)

            with self.subTest(extension=extension), \
                    patch.object(tool, "MAX_ASSET_BYTES", len(b"fixture")), \
                    patch.object(zipfile.ZipExtFile, "read", new=read):
                with self.assertRaisesRegex(ValueError, re.escape(expected)):
                    tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)

    def test_each_package_rejects_an_asset_with_a_bad_crc(self):
        for suffix, extension in (("nupkg", "dll"), ("snupkg", "pdb")):
            self.package("nupkg")
            self.package("snupkg")
            path = self.root / f"XRegistry.1.0.0-rc4.{suffix}"
            expected = f"lib/net8.0/XRegistry.{extension}"
            with zipfile.ZipFile(path) as archive:
                member = archive.getinfo(expected)
                offset = member.header_offset + 30 + len(member.filename.encode("utf-8")) + len(member.extra)
            data = bytearray(path.read_bytes())
            data[offset] ^= 1
            path.write_bytes(data)
            with self.subTest(suffix=suffix), self.assertRaises(zipfile.BadZipFile):
                tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)

    def test_nuspec_rejects_duplicate_identity_and_provenance_fields(self):
        fields = self.identity_fields()
        conflicting = {
            "id": "<id>Other</id>",
            "version": "<version>0.0.1</version>",
            "repository": f'<repository url="https://example.invalid" commit="{"2" * 40}" />',
        }
        for field in fields:
            for duplicate in (fields[field], conflicting[field]):
                for before in (True, False):
                    fragments = dict(fields)
                    fragments[field] = (
                        duplicate + fields[field] if before else fields[field] + duplicate
                    )
                    manifest = f'<package><metadata>{"".join(fragments.values())}</metadata></package>'
                    for suffix in ("nupkg", "snupkg"):
                        with self.subTest(field=field, duplicate=duplicate, before=before, suffix=suffix):
                            with self.assertRaisesRegex(ValueError, f"exactly one {field}"):
                                self.verify_with_manifest(manifest, suffix)

    def test_nuspec_rejects_case_variant_identity_aliases(self):
        fields = self.identity_fields()
        aliases = {
            "id": "<Id>Other</Id>",
            "version": "<Version>0.0.1</Version>",
            "repository": "<Repository />",
        }
        for field, alias in aliases.items():
            fragments = dict(fields)
            fragments[field] = alias + fields[field]
            manifest = f'<package><metadata>{"".join(fragments.values())}</metadata></package>'
            for suffix in ("nupkg", "snupkg"):
                with self.subTest(field=field, suffix=suffix):
                    with self.assertRaisesRegex(ValueError, f"exactly one {field}"):
                        self.verify_with_manifest(manifest, suffix)

    def test_nuspec_requires_one_metadata_element_and_a_package_root(self):
        metadata = f'<metadata>{"".join(self.identity_fields().values())}</metadata>'
        cases = (
            (f"<other>{metadata}</other>", "root must be a package"),
            ("<package />", "exactly one metadata"),
            (f"<package>{metadata}{metadata}</package>", "exactly one metadata"),
            (f"<package>{metadata}<metadata /></package>", "exactly one metadata"),
            (f"<package><metadata />{metadata}</package>", "exactly one metadata"),
            (f"<package>{metadata}<Metadata /></package>", "exactly one metadata"),
            (f'<package>{metadata}<metadata xmlns="urn:other" /></package>', "exactly one metadata"),
        )
        for manifest, diagnostic in cases:
            for suffix in ("nupkg", "snupkg"):
                with self.subTest(manifest=manifest, suffix=suffix):
                    with self.assertRaisesRegex(ValueError, diagnostic):
                        self.verify_with_manifest(manifest, suffix)

    def test_nuspec_identity_fields_must_use_the_package_namespace(self):
        namespace = "http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"
        fields = self.identity_fields()
        valid = f'<package xmlns="{namespace}"><metadata>{"".join(fields.values())}</metadata></package>'
        for suffix in ("nupkg", "snupkg"):
            with self.subTest(suffix=suffix, valid=True):
                self.assertEqual(len(self.verify_with_manifest(valid, suffix)), 2)
        invalid = {
            "metadata": valid.replace("<metadata>", '<metadata xmlns="urn:other">', 1),
            **{
                field: valid.replace(f"<{field}", f'<{field} xmlns="urn:other"', 1)
                for field in fields
            },
            "foreign-and-matching-id": valid.replace(
                fields["id"], '<id xmlns="urn:other">Other</id>' + fields["id"], 1
            ),
        }
        for field, manifest in invalid.items():
            diagnostic = "exactly one id" if field == "foreign-and-matching-id" else f"exactly one {field}"
            for suffix in ("nupkg", "snupkg"):
                with self.subTest(field=field, suffix=suffix):
                    with self.assertRaisesRegex(ValueError, diagnostic):
                        self.verify_with_manifest(manifest, suffix)

    def test_nuspec_metadata_default_namespace_matches_nuget_reader(self):
        namespace = "http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"
        fields = "".join(
            field.replace("<id", "<p:id").replace("</id>", "</p:id>")
            .replace("<version", "<p:version").replace("</version>", "</p:version>")
            .replace("<repository", "<p:repository")
            for field in self.identity_fields().values()
        )
        cases = (
            (
                f'<p:package xmlns:p="{namespace}" xmlns="{namespace}">'
                f"<p:metadata>{fields}</p:metadata></p:package>",
                True,
            ),
            (
                f'<p:package xmlns:p="{namespace}">'
                f"<p:metadata>{fields}</p:metadata></p:package>",
                False,
            ),
            (
                f'<p:package xmlns:p="{namespace}" xmlns="{namespace}">'
                f'<p:metadata xmlns="">{fields}</p:metadata></p:package>',
                False,
            ),
            (
                f'<p:package xmlns:p="{namespace}" xmlns="urn:other">'
                f"<p:metadata>{fields}</p:metadata></p:package>",
                False,
            ),
        )
        for manifest, valid in cases:
            for suffix in ("nupkg", "snupkg"):
                with self.subTest(manifest=manifest, suffix=suffix):
                    if valid:
                        self.assertEqual(len(self.verify_with_manifest(manifest, suffix)), 2)
                    else:
                        with self.assertRaisesRegex(ValueError, "metadata default namespace"):
                            self.verify_with_manifest(manifest, suffix)

    def test_nuspec_metadata_namespace_is_restored_after_a_sibling(self):
        namespace = "http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"
        manifest = (
            f'<package xmlns="{namespace}">'
            '<files xmlns=""><ignored /></files>'
            f'<metadata>{"".join(self.identity_fields().values())}</metadata></package>'
        )
        for suffix in ("nupkg", "snupkg"):
            with self.subTest(suffix=suffix):
                self.assertEqual(len(self.verify_with_manifest(manifest, suffix)), 2)

    def test_nuspec_rejects_missing_or_nested_identity_fields(self):
        fields = self.identity_fields()
        invalid = {
            "id": "",
            "version": "",
            "repository": "",
            "id-child": "<id>XRegistry<other /></id>",
            "version-child": "<version>1.0.0-rc4<other /></version>",
            "repository-child": fields["repository"].replace(" />", "><other /></repository>"),
            "repository-text": fields["repository"].replace(" />", ">unexpected</repository>"),
        }
        for case, replacement in invalid.items():
            field = case.split("-", 1)[0]
            fragments = dict(fields)
            fragments[field] = replacement
            manifest = f'<package><metadata>{"".join(fragments.values())}</metadata></package>'
            diagnostic = (
                f"exactly one {field}" if case == field
                else "must not contain" if field == "repository"
                else "must contain only text"
            )
            for suffix in ("nupkg", "snupkg"):
                with self.subTest(case=case, suffix=suffix):
                    with self.assertRaisesRegex(ValueError, diagnostic):
                        self.verify_with_manifest(manifest, suffix)

    def test_nuspec_repository_may_contain_formatting_whitespace(self):
        fields = self.identity_fields()
        fields["repository"] = fields["repository"].replace(" />", ">\n  </repository>")
        manifest = f'<package><metadata>{"".join(fields.values())}</metadata></package>'
        for suffix in ("nupkg", "snupkg"):
            with self.subTest(suffix=suffix):
                self.assertEqual(len(self.verify_with_manifest(manifest, suffix)), 2)

    def test_utf16_nuspec_doctype_is_rejected_for_packages_and_symbols(self):
        declarations = (
            "<!DOCTYPE package>",
            '<!DOCTYPE package [<!ENTITY value "XRegistry">]>',
            '<!DOCTYPE package SYSTEM "file:///missing.dtd">',
        )
        for encoding in ("utf-16-le", "utf-16-be"):
            for declaration in declarations:
                for suffix in ("nupkg", "snupkg"):
                    with self.subTest(encoding=encoding, declaration=declaration, suffix=suffix):
                        manifest = self.utf16_manifest(encoding, declaration)
                        self.assertNotIn(b"<!DOCTYPE", manifest.upper())
                        self.package("nupkg", nuspec=manifest if suffix == "nupkg" else None)
                        self.package("snupkg", nuspec=manifest if suffix == "snupkg" else None)
                        with self.assertRaisesRegex(ValueError, "Unsafe nuspec XML"):
                            tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)

    def test_valid_utf16_nuspecs_are_accepted(self):
        for encoding in ("utf-16-le", "utf-16-be"):
            with self.subTest(encoding=encoding):
                manifest = self.utf16_manifest(encoding)
                self.package("nupkg", nuspec=manifest)
                self.package("snupkg", nuspec=manifest)
                files = tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)
                self.assertEqual(len(files), 2)

    def test_valid_namespaced_utf16_nuspecs_are_accepted(self):
        namespace = "http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"
        document = (
            '<?xml version="1.0" encoding="UTF-16"?>'
            f'<package xmlns="{namespace}"><metadata>'
            f'{"".join(self.identity_fields().values())}</metadata></package>'
        )
        for encoding, bom in (("utf-16-le", b"\xff\xfe"), ("utf-16-be", b"\xfe\xff")):
            with self.subTest(encoding=encoding):
                manifest = bom + document.encode(encoding)
                self.package("nupkg", nuspec=manifest)
                self.package("snupkg", nuspec=manifest)
                self.assertEqual(len(tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)), 2)

    def test_ascii_nuspec_doctype_and_entity_declarations_remain_rejected(self):
        declarations = (b"<!DOCTYPE package>", b'<!ENTITY value "XRegistry">')
        for declaration in declarations:
            with self.subTest(declaration=declaration):
                self.package("nupkg", nuspec=declaration + b"<package />")
                self.package("snupkg")
                with self.assertRaisesRegex(ValueError, "Unsafe nuspec XML"):
                    tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)

    def test_nuspec_byte_limit_is_inclusive_and_empty_is_rejected(self):
        manifest = self.utf16_manifest("utf-16-le")
        self.package("nupkg", nuspec=manifest)
        self.package("snupkg", nuspec=manifest)
        with patch.object(tool, "MAX_NUSPEC_BYTES", len(manifest)):
            self.assertEqual(len(tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)), 2)
        with patch.object(tool, "MAX_NUSPEC_BYTES", len(manifest) - 1):
            with self.assertRaisesRegex(ValueError, "Nuspec byte limit"):
                tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)
        self.package("nupkg", nuspec=b"")
        with self.assertRaisesRegex(ValueError, "Nuspec byte limit"):
            tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)

    def test_nuspec_is_read_through_a_bounded_stream(self):
        self.package("nupkg")
        self.package("snupkg")
        reads = []
        original_read = zipfile.ZipExtFile.read

        def read(stream, size=-1):
            reads.append((stream.name, size))
            return original_read(stream, size)

        with patch.object(zipfile.ZipExtFile, "read", new=read), \
                patch.object(zipfile.ZipFile, "read", side_effect=AssertionError("unbounded archive read")):
            tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)
        self.assertEqual([size for name, size in reads if name.endswith(".nuspec")],
                         [tool.MAX_NUSPEC_BYTES + 1, tool.MAX_NUSPEC_BYTES + 1])
        asset_reads = [(name, size) for name, size in reads if not name.endswith(".nuspec")]
        self.assertEqual(
            {name for name, _ in asset_reads},
            {f"lib/{framework}/XRegistry.{extension}"
             for framework in ("net8.0", "net10.0", "net11.0") for extension in ("dll", "pdb")},
        )
        self.assertTrue(all(0 < size <= tool.ASSET_READ_CHUNK_BYTES for _, size in asset_reads))

    def test_nuspec_read_rejects_more_bytes_than_the_archive_header_claims(self):
        manifest = self.utf16_manifest("utf-16-le")
        self.package("nupkg", nuspec=manifest)
        self.package("snupkg", nuspec=manifest)
        with patch.object(tool, "MAX_NUSPEC_BYTES", len(manifest)), \
                patch.object(zipfile.ZipExtFile, "read", return_value=b"x" * (len(manifest) + 1)) as reader:
            with self.assertRaisesRegex(ValueError, "Nuspec byte limit"):
                tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)
        reader.assert_called_once_with(len(manifest) + 1)

    def test_invalid_nuspec_encoding_is_reported_as_invalid_xml(self):
        manifest = (
            b'<?xml version="1.0" encoding="unknown-encoding"?>'
            b'<package><metadata /></package>'
        )
        self.package("nupkg", nuspec=manifest)
        self.package("snupkg")
        with self.assertRaisesRegex(ValueError, "Nuspec is not well-formed XML"):
            tool.verify_packages(self.root, ("XRegistry",), "1.0.0-rc4", "1" * 40)

    def test_package_and_receipt_scripts_load_xml_helper_when_executed_directly(self):
        for script in (ROOT / "eng" / "package_build.py", ROOT / "eng" / "specification" / "native_receipt.py"):
            with self.subTest(script=script):
                result = subprocess.run([sys.executable, "-B", str(script), "--help"],
                                        capture_output=True, text=True, check=False)
                self.assertEqual(result.returncode, 0, result.stderr)

    def test_version_uses_the_same_canonical_release_grammar(self):
        (self.root / "version.json").write_text(json.dumps({"version": "1.0.0-rc4"}))
        self.assertEqual(tool.source_version(self.root), "1.0.0-rc4")
        for value in ("v1.0.0-rc4", "1.0.0+metadata", "1.0.0-RC4", "1.0.0;echo", "1.0.0-rc5"):
            with self.subTest(value=value), self.assertRaises(ValueError):
                tool.source_version(self.root, value)

    def test_artifact_workflow_has_no_publication_authority(self):
        workflow = (ROOT / ".github" / "workflows" / "packages.yml").read_text()
        self.assertIn("eng/package_build.py", workflow)
        self.assertIn("contents: read", workflow)
        # Only the "packages" job (push/PR/tag validation, no publish authority) is
        # checked here; the tag-only "publish-github" job's own contract is covered
        # by tests/Tooling/test_release.py.
        match = re.search(r"(?m)^  packages:\n((?:    .*\n|\n)+)", workflow)
        assert match is not None
        job = match.group(1)
        self.assertIn("eng/package_build.py", job)
        for forbidden in (
            "id-token: write", "packages: write", "contents: write", "secrets.",
            "NuGet/login", "dotnet nuget push",
        ):
            self.assertNotIn(forbidden, job)


if __name__ == "__main__":
    unittest.main()
