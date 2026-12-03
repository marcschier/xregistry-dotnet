# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

import contextlib
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "eng"))
import verify_native_samples as tool


class NativeSampleEvidenceTests(unittest.TestCase):
    source = {"commit": "a" * 40, "sha256": "b" * 64}

    def setUp(self) -> None:
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)

    @staticmethod
    def native_header(rid: str) -> bytes:
        platform, arch = rid.split("-")
        header = bytearray(64)
        if platform == "win":
            optional_size = 240
            header[:2] = b"MZ"
            header[60:64] = len(header).to_bytes(4, "little")
            header.extend(b"PE\0\0")
            header.extend({"x64": 0x8664, "arm64": 0xAA64}[arch].to_bytes(2, "little"))
            header.extend(bytes(14))
            header.extend(optional_size.to_bytes(2, "little"))
            header.extend(b"\x02\x00")
            optional = bytearray(optional_size)
            optional[:2] = b"\x0b\x02"
            optional[108] = 16
            header.extend(optional)
        else:
            header[:7] = b"\x7fELF\x02\x01\x01"
            header[16] = 3
            header[18:20] = {"x64": 62, "arm64": 183}[arch].to_bytes(2, "little")
            header[24] = 1
        return bytes(header)

    def make_cell(self, sample: str, rid: str, *, actual_rid: str | None = None) -> Path:
        path, native_key, expected = tool.SAMPLES[sample]
        run = self.root / f"{sample}-{rid}"
        run.mkdir(exist_ok=True)
        if sample == "bridge":
            path = path.replace("*", "bridge-run")
        report_path = run / path
        report_path.parent.mkdir(exist_ok=True)
        os, architecture = (actual_rid or rid).split("-")
        native = {"nativeAot": True, "jitCompiledMethods": 0, "os": os, "runtimeMajor": 10,
                  "processArchitecture": architecture, "osArchitecture": architecture}
        managed = native | {"nativeAot": False, "jitCompiledMethods": 16}
        native_bytes = self.native_header(rid)
        managed_header = bytearray(self.native_header("win-x64"))
        managed_header[64 + 24 + 112 + 14 * 8] = 1
        managed_bytes = bytes(managed_header)
        (run / "native-executable.bin").write_bytes(native_bytes)
        (run / "managed-control.dll").write_bytes(managed_bytes)
        report = {"schemaVersion": 1, "status": "passed", native_key: tool.manage.sha256(native_bytes)}
        if sample == "bridge":
            report.update(runtimeIdentifier=rid, passedHttpCases=len(expected),
                          httpChecks=sorted(expected), managedHostSha256=tool.manage.sha256(managed_bytes),
                          nativeRuntime=native | {"runtimeIdentifier": actual_rid or rid,
                                                  "dynamicCodeSupported": False, "dynamicCodeCompiled": False},
                          jitNegativeControl=managed | {"runtimeIdentifier": actual_rid or rid})
        else:
            report.update(rid=rid, passed=len(expected), failed=0, managedControlSha256=tool.manage.sha256(managed_bytes),
                          runtime=native, managedControlRuntime=managed,
                          checks=sorted(expected))
        report_path.write_bytes(json.dumps(report).encode())
        log = run / "sample-run.log"
        log.write_bytes(b"  Generating native code\r\n")
        source = self.source | {"sampleReportSha256": tool.manage.sha256(report_path.read_bytes()),
                                "sampleRunLogSha256": tool.manage.sha256(log.read_bytes())}
        (run / "committed-source.json").write_bytes(json.dumps(source).encode())
        return run

    def test_verify_sample_rejects_mismatched_runtime_and_changed_report(self) -> None:
        for sample in tool.SAMPLES:
            with self.subTest(sample=sample):
                run = self.make_cell(sample, "win-arm64", actual_rid="win-x64")
                with self.assertRaisesRegex(ValueError, "unexpected RID|does not match the selected native OS/architecture"):
                    tool.verify_sample(run, sample, "win-arm64", self.source)
                run = self.make_cell(sample, "win-arm64")
                self.assertEqual(tool.verify_sample(run, sample, "win-arm64", self.source)["sample"], sample)
                report = next(run.glob(tool.SAMPLES[sample][0]))
                report.write_bytes(report.read_bytes() + b"\n")
                with self.assertRaisesRegex(ValueError, "retained report hash"):
                    tool.verify_sample(run, sample, "win-arm64", self.source)

    def test_same_check_count_cannot_substitute_for_required_fixture_results(self) -> None:
        for sample in tool.SAMPLES:
            with self.subTest(sample=sample):
                run = self.make_cell(sample, "win-x64")
                report_path = next(run.glob(tool.SAMPLES[sample][0]))
                source_path = run / "committed-source.json"
                report = json.loads(report_path.read_bytes())
                checks = report["httpChecks" if sample == "bridge" else "checks"]
                original = next(index for index, name in enumerate(checks) if name not in tool.RUNTIME_CHECKS)
                checks[original] = "unrelated-fixture"
                report_path.write_bytes(json.dumps(report).encode())
                identity = json.loads(source_path.read_bytes()) | {
                    "sampleReportSha256": tool.manage.sha256(report_path.read_bytes())
                }
                source_path.write_bytes(json.dumps(identity).encode())
                with self.assertRaisesRegex(ValueError, "incomplete fixture results"):
                    tool.verify_sample(run, sample, "win-x64", self.source)

    def test_hash_consistent_evidence_cannot_substitute_a_runtime_artifact(self) -> None:
        for name in ("native-executable.bin", "managed-control.dll"):
            with self.subTest(name=name):
                run = self.make_cell("client", "win-x64")
                artifact = run / name
                artifact.write_bytes(bytes(len(artifact.read_bytes())))
                with self.assertRaisesRegex(ValueError, f"{name} changed"):
                    tool.verify_sample(run, "client", "win-x64", self.source)

    def test_hash_consistent_native_executable_must_have_the_expected_rid(self) -> None:
        for rid, wrong in (("win-arm64", "win-x64"), ("linux-x64", "linux-arm64")):
            with self.subTest(rid=rid):
                run = self.make_cell("client", rid)
                artifact = run / "native-executable.bin"
                artifact.write_bytes(self.native_header(wrong))
                report_path = run / "qualification.json"
                report = json.loads(report_path.read_bytes()) | {"clientSha256": tool.manage.sha256(artifact.read_bytes())}
                report_path.write_bytes(json.dumps(report).encode())
                source_path = run / "committed-source.json"
                identity = json.loads(source_path.read_bytes()) | {
                    "sampleReportSha256": tool.manage.sha256(report_path.read_bytes())
                }
                source_path.write_bytes(json.dumps(identity).encode())
                with self.assertRaisesRegex(ValueError, f"executable header does not match {rid}"):
                    tool.verify_sample(run, "client", rid, self.source)

    def test_native_header_requires_an_executable_without_a_clr_header(self) -> None:
        path = self.root / "sample"
        for rid, offset, value, error in (
            ("win-x64", 64 + 24 + 112 + 14 * 8, 1, "contains a CLR header"),
            ("win-x64", 64 + 23, 0x20, "not an executable image"),
            ("linux-x64", 24, 0, "no executable entry point"),
        ):
            with self.subTest(rid=rid, error=error):
                header = bytearray(self.native_header(rid))
                header[offset] = value
                path.write_bytes(header)
                with self.assertRaisesRegex(ValueError, error):
                    tool.check_native_executable_rid(path, rid)

    def test_hash_consistent_managed_control_requires_a_clr_header(self) -> None:
        run = self.make_cell("client", "win-x64")
        artifact = run / "managed-control.dll"
        artifact.write_bytes(self.native_header("win-arm64"))
        report_path = run / "qualification.json"
        report = json.loads(report_path.read_bytes()) | {"managedControlSha256": tool.manage.sha256(artifact.read_bytes())}
        report_path.write_bytes(json.dumps(report).encode())
        source_path = run / "committed-source.json"
        identity = json.loads(source_path.read_bytes()) | {
            "sampleReportSha256": tool.manage.sha256(report_path.read_bytes())
        }
        source_path.write_bytes(json.dumps(identity).encode())
        with self.assertRaisesRegex(ValueError, "managed sample control has no CLR header"):
            tool.verify_sample(run, "client", "win-x64", self.source)

    def test_matrix_requires_every_cell_and_stable_source(self) -> None:
        output = self.root / "summary.json"
        cells = [
            ("--cell", sample, rid, str(self.make_cell(sample, rid)))
            for sample in tool.SAMPLES for rid in sorted(tool.native_receipt.RIDS)
        ]

        def verify(selected) -> int:
            arguments = [tool.__file__, "--output", str(output), *(argument for cell in selected for argument in cell)]
            with patch.object(sys, "argv", arguments):
                return tool.main()

        with contextlib.redirect_stderr(io.StringIO()), patch.object(tool, "source_inventory") as inventory:
            self.assertEqual(verify(cells[:-1]), 1)
            inventory.assert_not_called()
        with contextlib.redirect_stderr(io.StringIO()), patch.object(
                tool, "source_inventory", side_effect=[self.source, self.source | {"sha256": "e" * 64}]):
            self.assertEqual(verify(cells), 1)
            self.assertFalse(output.exists())
        with contextlib.redirect_stdout(io.StringIO()), patch.object(tool, "source_inventory", return_value=self.source):
            self.assertEqual(verify(cells), 0)
        report = json.loads(output.read_bytes())
        self.assertFalse(report["releaseQualified"])
        self.assertEqual(len(report["cells"]), 12)
