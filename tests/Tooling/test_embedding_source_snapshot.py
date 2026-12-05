# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

from __future__ import annotations

import json
import os
from pathlib import Path
import shutil
import subprocess
import unittest


ROOT = Path(__file__).resolve().parents[2]
HELPER = ROOT / "tests" / "PackageSmoke" / "EmbeddingSourceFingerprint.ps1"
GATE = ROOT / "eng" / "test-embedding-packages.ps1"


def quote(path: Path) -> str:
    return "'" + str(path).replace("'", "''") + "'"


class EmbeddingSourceSnapshotTests(unittest.TestCase):
    def run_powershell(self, command: str) -> dict:
        executable = shutil.which("pwsh")
        self.assertIsNotNone(executable, "PowerShell 7 is required to exercise source fingerprint checks.")
        result = subprocess.run(
            [executable, "-NoProfile", "-NonInteractive", "-Command",
             "$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest; . " + quote(HELPER) + "; " + command],
            capture_output=True, text=True, timeout=30, check=False,
            env=dict(os.environ, NO_COLOR="1"),
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        return json.loads(result.stdout)

    def test_equal_v2_fingerprints_are_accepted(self) -> None:
        result = self.run_powershell(
            "$before='{\"schemaVersion\":2,\"sha256\":\"" + "a" * 64 + "\"}' | ConvertFrom-Json; "
            "$after=[pscustomobject]@{schemaVersion=[long]2;sha256=('a'*64)}; "
            "Assert-EmbeddingSourceFingerprint -Before $before -After $after -Phase 'packing'; "
            "@{accepted=$true} | ConvertTo-Json -Compress"
        )
        self.assertIs(result["accepted"], True)

    def test_different_fingerprints_report_the_phase(self) -> None:
        result = self.run_powershell(
            "$before=[pscustomobject]@{schemaVersion=2;sha256=('a'*64)}; "
            "$after=[pscustomobject]@{schemaVersion=2;sha256=('b'*64)}; "
            "$messages=@{}; foreach($phase in @('packing','consumer execution')) { "
            "try { Assert-EmbeddingSourceFingerprint -Before $before -After $after -Phase $phase; "
            "$messages[$phase]='accepted' } catch { $messages[$phase]=$_.Exception.Message } }; "
            "$messages | ConvertTo-Json -Compress"
        )
        self.assertEqual(result["packing"], "Source inputs changed during packing.")
        self.assertEqual(result["consumer execution"], "Source inputs changed during consumer execution.")

    def test_invalid_fingerprint_versions_and_hashes_are_rejected(self) -> None:
        result = self.run_powershell(
            "$good=[pscustomobject]@{schemaVersion=2;sha256=('a'*64)}; "
            "$cases=@("
            "[pscustomobject]@{name='old';value=[pscustomobject]@{schemaVersion=1;sha256=('a'*64)}},"
            "[pscustomobject]@{name='string';value=[pscustomobject]@{schemaVersion='2';sha256=('a'*64)}},"
            "[pscustomobject]@{name='bool';value=[pscustomobject]@{schemaVersion=$true;sha256=('a'*64)}},"
            "[pscustomobject]@{name='missingVersion';value=[pscustomobject]@{sha256=('a'*64)}},"
            "[pscustomobject]@{name='missingHash';value=[pscustomobject]@{schemaVersion=2}},"
            "[pscustomobject]@{name='shortHash';value=[pscustomobject]@{schemaVersion=2;sha256=('a'*63)}},"
            "[pscustomobject]@{name='upperHash';value=[pscustomobject]@{schemaVersion=2;sha256=('A'*64)}},"
            "[pscustomobject]@{name='newlineHash';value=[pscustomobject]@{schemaVersion=2;sha256=(('a'*64)+\"`n\")}}); "
            "$messages=@{}; foreach($case in $cases) { "
            "try { Assert-EmbeddingSourceFingerprint -Before $good -After $case.value -Phase 'packing'; "
            "$messages[$case.name]='accepted' } catch { $messages[$case.name]=$_.Exception.Message } }; "
            "try { Assert-EmbeddingSourceFingerprint -Before $cases[0].value -After $good -Phase 'packing'; "
            "$messages.invalidBefore='accepted' } catch { $messages.invalidBefore=$_.Exception.Message }; "
            "$messages | ConvertTo-Json -Compress"
        )
        self.assertEqual(set(result), {
            "old", "string", "bool", "missingVersion", "missingHash",
            "shortHash", "upperHash", "newlineHash", "invalidBefore",
        })
        for value in result.values():
            self.assertEqual(value, "Embedding source fingerprint is invalid.")

    def test_gate_compares_the_post_execution_snapshot_before_success(self) -> None:
        script = GATE.read_text(encoding="utf-8")
        loop = script.index("foreach ($tfm in $Framework)")
        capture = script.index("'source-after-execution.json'", loop)
        compare = script.index(
            "Assert-EmbeddingSourceFingerprint -Before $before -After $afterExecution -Phase 'consumer execution'",
            capture,
        )
        success = script.index("$summary.outcome = 'passed'", compare)
        self.assertLess(loop, capture)
        self.assertLess(capture, compare)
        self.assertLess(compare, success)


if __name__ == "__main__":
    unittest.main()
