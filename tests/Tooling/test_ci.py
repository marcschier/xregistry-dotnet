# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Offline contract checks for the managed CI scheduling and diagnostics."""

from pathlib import Path
import re
import shutil
import subprocess
import unittest


ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")


class ManagedCiWorkflowTests(unittest.TestCase):
    def test_tooling_installs_locked_oracle_dependencies_before_running_generators(self) -> None:
        job = WORKFLOW.split("  tooling:", 1)[1].split("  managed:", 1)[0]
        install = "python -m pip install --require-hashes --only-binary=:all: -r eng/requirements-oracles.lock"
        self.assertIn(install, job)
        self.assertLess(job.index(install), job.index("python -m unittest discover -s tests/Tooling"))

    def test_windows_managed_tests_use_single_module_scheduling(self) -> None:
        self.assertIn("if: matrix.os == 'windows-latest'", WORKFLOW)
        self.assertIn("run: ./eng/test.ps1 -NoBuild -MaxParallelTestModules 1", WORKFLOW)
        self.assertIn("if: matrix.os != 'windows-latest'", WORKFLOW)
        self.assertIn("run: ./eng/test.ps1 -NoBuild", WORKFLOW)

    def test_managed_test_diagnostics_are_uploaded_even_after_failure(self) -> None:
        self.assertIn("name: Upload managed test diagnostics", WORKFLOW)
        self.assertIn("if: always()", WORKFLOW)
        self.assertIn("uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9", WORKFLOW)
        self.assertIn("TestResults/**", WORKFLOW)
        self.assertIn("if-no-files-found: ignore", WORKFLOW)


class ArtifactVisibilityTests(unittest.TestCase):
    @unittest.skipUnless(shutil.which("pwsh"), "PowerShell 7 is required")
    def test_wait_retries_only_missing_ids_and_requires_the_uploaded_digest(self) -> None:
        script = r"""
$ErrorActionPreference = 'Stop'
$env:GH_TOKEN = 'fixture-token'
$env:GITHUB_API_URL = 'https://api.github.com'
$env:GITHUB_REPOSITORY = 'example/repo'
$env:GITHUB_RUN_ID = '12'
$digest = 'a' * 64
$state = @{}

function Invoke-RestMethod {
    param($Uri, $Headers, [switch]$FollowRelLink, $MaximumRedirection, $TimeoutSec)
    if ($Uri -ne 'https://api.github.com/repos/example/repo/actions/runs/12/artifacts?per_page=100' -or
        -not $FollowRelLink -or $Headers.Authorization -ne 'Bearer fixture-token') { throw 'Unexpected listing request' }
    $state.calls++
    @{artifacts = @(@{id = 24; expired = $false; digest = "sha256:$digest"})}
    if ($state.outcome -eq 'mismatch' -or ($state.outcome -eq 'delayed' -and $state.calls -eq 3)) {
        $hash = if ($state.outcome -eq 'mismatch') { 'b' * 64 } else { $digest }
        @{artifacts = @(@{id = 42; expired = $false; digest = "sha256:$hash"})}
    }
}

function Start-Sleep {
    param($Seconds)
    if ($Seconds -ne 2) { throw 'Unexpected retry interval' }
    $state.sleeps++
}

foreach ($case in @(
    @{outcome = 'delayed'; calls = 3; error = '*'},
    @{outcome = 'mismatch'; calls = 1; error = '*does not match*'},
    @{outcome = 'missing'; calls = 15; error = '*did not appear*'}
)) {
    $state.outcome = $case.outcome
    $state.calls = 0
    $state.sleeps = 0
    $failure = ''
    try { & (Join-Path eng Wait-GitHubArtifact.ps1) -ArtifactId 42 -ArtifactDigest $digest }
    catch { $failure = $_.Exception.Message }
    if ($failure -notlike $case.error -or ($case.outcome -eq 'delayed' -and $failure) -or
        $state.calls -ne $case.calls -or $state.sleeps -ne ($case.calls - 1)) {
        throw "Unexpected $($case.outcome) result: $($state.calls) requests, $($state.sleeps) waits; $failure"
    }
}
"""
        result = subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-Command", script],
                                cwd=ROOT, text=True, capture_output=True, timeout=20)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


class NativeSuiteCiWorkflowTests(unittest.TestCase):
    def setUp(self) -> None:
        workflow = (ROOT / ".github" / "workflows" / "aot.yml").read_text(encoding="utf-8")
        self.job = workflow.split("  native-module-suites:", 1)[1].split("  native-module-matrix:", 1)[0]
        self.matrix = workflow.split("  native-module-matrix:", 1)[1].split("  native-embedding-feed:", 1)[0]
        self.candidate = workflow.split("  native-candidate-evidence:", 1)[1].split("  native-model-consumers:", 1)[0]
        self.samples = workflow.split("  native-storage:", 1)[1]
        self.sample_matrix = self.samples.split("  native-sample-matrix:", 1)[1]

    def test_native_sample_matrix_verifies_downloaded_reports_before_upload(self) -> None:
        matrix = self.sample_matrix
        self.assertIn("needs: [native-storage, native-client-sample, native-bridge-sample]", matrix)
        for prefix in ("native-client-sample", "native-file-server", "native-bridge-sample"):
            self.assertIn(f"pattern: {prefix}-*", matrix)
        self.assertEqual(matrix.count("digest-mismatch: error"), 3)
        self.assertIn("Get-ChildItem -LiteralPath $root -Force).Count -ne 12", matrix)
        self.assertIn("python eng/verify_native_samples.py @cells --output $report", matrix)
        self.assertLess(matrix.index("The downloaded native sample matrix failed verification"),
                        matrix.index("name: native-sample-matrix-report"))

    def test_native_samples_retain_source_proof_only_after_matching_checks(self) -> None:
        for sample, output in (
            ("file-server", "file-server-native/${{ matrix.rid }}/evidence"),
            ("client-sample", "client-native/${{ matrix.rid }}"),
            ("bridge-sample", "bridge-native/${{ matrix.rid }}/evidence"),
        ):
            with self.subTest(sample=sample):
                step = self.samples.split(f"./eng/test-{sample}.ps1", 1)
                before = step[0].rsplit("        run: |", 1)[1]
                after = step[1].split("      - name:", 1)[0]
                self.assertIn("$before = python ./eng/run_native_suites.py verify-source --commit $env:GITHUB_SHA", before)
                self.assertIn("$after = python ./eng/run_native_suites.py verify-source --commit $env:GITHUB_SHA", after)
                proof = '"$evidence/committed-source.json"'
                self.assertIn(f"$evidence = 'artifacts/{output}'", after)
                self.assertIn("Tee-Object -FilePath $log", after)
                self.assertLess(after.index("python ./eng/specification/native_publish.py $log"), after.index(proof))
                self.assertIn("sampleRunLogSha256 = $logHash", after)
                self.assertLess(after.index("Get-FileHash -LiteralPath"), after.index(proof))
                self.assertIn("sampleReportSha256 = $reportHash", after)
                self.assertLess(after.index("$before -cne $after"), after.index(proof))
                self.assertIn(f"path: artifacts/{output}" if sample != "client-sample" else
                              f"            artifacts/{output}/committed-source.json", step[1])
                if sample == "client-sample":
                    self.assertIn(f"artifacts/{output}/native-executable.bin", step[1])
                    self.assertIn(f"artifacts/{output}/managed-control.dll", step[1])

    def test_native_suite_workflow_declares_every_framework_rid_cell_once(self) -> None:
        cells = re.findall(r"rid: (\S+)\s+framework: (\S+)", self.job)
        expected = {(rid, framework) for rid in ("win-x64", "win-arm64", "linux-x64", "linux-arm64")
                    for framework in ("net8.0", "net10.0", "net11.0")}
        self.assertEqual(len(cells), 12)
        self.assertEqual(set(cells), expected)
        self.assertIn("fail-fast: false", self.job)
        self.assertIn("runs-on: ${{ matrix.os }}", self.job)
        self.assertIn("fetch-depth: 0", self.job)

    def test_native_suite_workflow_retains_failure_evidence_and_unmounts_its_own_volume(self) -> None:
        invocation = re.search(r"\$suiteCommand = @\(\s+'eng/run_native_suites\.py'\s+([^)]*)\)", self.job)
        self.assertIsNotNone(invocation)
        self.assertIn("'--check-discovery'", invocation.group(1))
        self.assertIn("'--report-observed-test-ids'", invocation.group(1))
        self.assertIn("if: always()\n        id: suite-artifact\n        uses: actions/upload-artifact@", self.job)
        for path in ("*/*.json", "*/*/*.json", "*/*/*.log", "*/*/results/**", "*/*/control-results/**", "*/*/native/**"):
            self.assertIn("artifacts/native-suites/" + path, self.job)
        self.assertIn("if-no-files-found: error", self.job)
        self.assertIn('sudo umount "$RUNNER_TEMP/xregistry-suites-work"', self.job)
        self.assertIn("if: always() && runner.os == 'Linux'", self.job)

    def test_native_suite_workflow_installs_hashed_oracle_dependencies_before_execution(self) -> None:
        install = "python -m pip install --require-hashes --only-binary=:all: -c eng/requirements-oracles.lock 'jsonschema[format-nongpl]'"
        self.assertIn(install, self.job)
        self.assertLess(self.job.index(install), self.job.index("$suiteCommand ="))
        self.assertNotIn("-r eng/requirements-oracles.lock", self.job)

    def test_native_suite_workflow_wraps_linux_runs_with_the_hashed_webrtc_peer(self) -> None:
        provision, execute = self.job.split("- name: Publish and execute complete generic native and matching managed suites", 1)
        provision = provision.split("- name: Provision the isolated Linux WebRTC peer", 1)[1]
        self.assertIn("if: runner.os == 'Linux'", provision)
        self.assertLess(provision.index("systemctl mask coturn.service"), provision.index("apt-get install"))
        self.assertIn('--require-hashes --only-binary=:all: --target "$peer" -r eng/requirements-webrtc-peer.lock', provision)
        self.assertIn('"$peer" >> "$GITHUB_ENV"', provision)
        self.assertIn("if ($IsLinux) {\n            $turnCommand = @('eng/test-webrtc-turn.py', '--', 'python') + $suiteCommand", execute)
        self.assertIn("} else {\n            python @suiteCommand", execute)

    def test_linux_native_workflow_nests_both_fixtures_around_the_same_run(self) -> None:
        provision, execute = self.job.split("- name: Publish and execute complete generic native and matching managed suites", 1)
        provision = provision.split("- name: Provision the Linux MQTT peers", 1)[1]
        mqtt, usd = provision.split("- name: Provision the Linux x64 OpenUSD peer", 1)
        self.assertIn("if: runner.os == 'Linux'", mqtt)
        self.assertIn("-r eng/requirements-mqtt-peer.lock", mqtt)
        pins = {rid: (arch, digest) for rid, arch, digest in re.findall(
            r"(linux-\w+)\)\s+arch=(amd64|arm64)\s+digest=([0-9a-f]{64})", mqtt)}
        self.assertEqual({rid: pin[0] for rid, pin in pins.items()},
                         {"linux-x64": "amd64", "linux-arm64": "arm64"})
        self.assertNotEqual(pins["linux-x64"][1], pins["linux-arm64"][1])
        self.assertIn('docker pull --platform "linux/$arch" "$image"', mqtt)
        self.assertLess(mqtt.index("docker image inspect"), mqtt.index('"$GITHUB_ENV"'))
        self.assertIn("if: matrix.rid == 'linux-x64'", usd)
        self.assertIn("-r eng/requirements-openusd-peer.lock", usd)
        self.assertIn("-FixtureCommand python -FixtureArguments $turnCommand", execute)

    def test_linux_native_workflow_verifies_model_peers_before_exposing_them(self) -> None:
        provision = self.job.split("- name: Provision Linux RTSP and RTP peers", 1)[1]
        provision = provision.split("- name: Provision Windows x64 FFmpeg and MediaMTX peers", 1)[0]
        self.assertIn("if: runner.os == 'Linux'", provision)
        self.assertIn("Gst.version()[:3] != (1, 24, 2)", provision)
        self.assertIn("Gst.ElementFactory.find(name)", provision)
        for rid, target, ffmpeg in (("linux-x64", "amd64", "linux64"), ("linux-arm64", "arm64", "linuxarm64")):
            self.assertRegex(provision, rf"{rid}\)\s+arch={target}\s+mediamtx_sha=[a-f0-9]{{64}}\s+"
                                        rf"ffmpeg_arch={ffmpeg}\s+ffmpeg_sha=[a-f0-9]{{64}}")
        self.assertLess(provision.index("sha256sum --check"), provision.index("tar -xzf"))
        self.assertLess(provision.index("sha256sum --check"), provision.index("tar -xJf"))
        self.assertLess(provision.index("tar -xJf"), provision.index('>> "$GITHUB_ENV"'))
        self.assertIn("XREGISTRY_TEST_GSTREAMER_PYTHON=/usr/bin/python3", provision)

    def test_windows_x64_workflow_checks_archive_digests_before_extraction(self) -> None:
        provision = self.job.split("- name: Provision Windows x64 FFmpeg and MediaMTX peers", 1)[1]
        provision = provision.split("- name: Provision the isolated Linux WebRTC peer", 1)[0]
        self.assertIn("if: matrix.rid == 'win-x64'", provision)
        self.assertEqual(len(re.findall(r"Sha256 = '[0-9a-f]{64}'", provision)), 2)
        self.assertLess(provision.index("Get-FileHash"), provision.index("Expand-Archive"))
        self.assertLess(provision.index("Expand-Archive"), provision.index("$env:GITHUB_ENV"))

    def test_windows_x64_workflow_validates_the_locked_python_peers_before_export(self) -> None:
        provision = self.job.split("- name: Provision Windows x64 Python peers", 1)[1]
        provision = provision.split("- name: Publish and execute complete generic native and matching managed suites", 1)[0]
        self.assertIn("if: matrix.rid == 'win-x64'", provision)
        self.assertIn("pip install --require-hashes --only-binary=:all:", provision)
        for lock in ("webrtc", "mqtt", "openusd"):
            self.assertIn(f"-r eng/requirements-{lock}-peer.lock", provision)
        self.assertLess(provision.index("import aiortc"), provision.index("$env:GITHUB_ENV"))

    def test_windows_x64_workflow_runs_the_verified_broker_without_installing_a_service(self) -> None:
        provision, execute = self.job.split("- name: Publish and execute complete generic native and matching managed suites", 1)
        provision = provision.split("- name: Provision the portable Windows x64 MQTT broker", 1)[1]
        self.assertIn("if: matrix.rid == 'win-x64'", provision)
        self.assertLess(provision.index("Get-FileHash"), provision.index("& $extract"))
        self.assertIn("$archive 'mosquitto.exe' 'mosquitto_passwd.exe' '*.dll'", provision)
        self.assertIn("-BrokerDirectory $env:XREGISTRY_MQTT_BROKER_DIRECTORY", execute)
        self.assertIn("-FixtureCommand $env:XREGISTRY_TURN_PEER -FixtureArguments $turnCommand", execute)

    def test_windows_x64_workflow_uses_the_locked_loopback_turn_peer(self) -> None:
        build = self.job.split("- name: Build the independent Windows x64 TURN peer", 1)[1]
        build = build.split("- name: Provision the portable Windows x64 MQTT broker", 1)[0]
        self.assertIn("if: matrix.rid == 'win-x64'", build)
        self.assertIn("working-directory: eng/turn-peer", build)
        self.assertIn("go build -mod=readonly -trimpath", build)
        self.assertLess(build.index("go mod verify"), build.index("$env:GITHUB_ENV"))

    def test_native_suite_workflow_retains_the_hashed_managed_control_assembly(self) -> None:
        upload = self.job.split("name: Retain native suite source, binary, case and rejected-control evidence", 1)[1]
        self.assertIn("if: always()", upload)
        paths = re.search(r"(?m)^          path: \|\n((?:            .+\n)+)", upload)
        self.assertIsNotNone(paths)
        self.assertIn("artifacts/native-suites/*/*/build/bin/**/XRegistry.*.Tests.dll",
                      [line.strip() for line in paths.group(1).splitlines()])

    def test_native_suite_workflow_rebuilds_evidence_from_the_uploaded_artifact(self) -> None:
        download = self.job.split("- name: Download the retained native suite evidence", 1)[1]
        download, verify = download.split("- name: Rebuild the native suite report from the downloaded evidence", 1)
        self.assertIn("artifact-ids: ${{ steps.suite-artifact.outputs.artifact-id }}", download)
        self.assertIn("digest-mismatch: error", download)
        self.assertIn("verify-observed-run --run $entries[0].FullName", verify)
        self.assertIn("--framework '${{ matrix.framework }}' --rid '${{ matrix.rid }}' --require-complete", verify)

    def test_same_job_evidence_downloads_wait_for_the_exact_uploaded_artifact(self) -> None:
        workflow = (ROOT / ".github" / "workflows" / "aot.yml").read_text(encoding="utf-8")
        embedding = workflow.split("  native-all-package-consumers:", 1)[1].split("  native-embedding-matrix:", 1)[0]
        for job, evidence, upload in ((self.job, "native suite", "suite-artifact"),
                                      (embedding, "embedding", "embedding-artifact")):
            with self.subTest(evidence=evidence):
                before, download = job.split(f"- name: Download the retained {evidence} evidence", 1)
                setup, wait = before.split(f"- name: Wait for the uploaded {evidence} evidence to be listed", 1)
                self.assertIn("actions: read", setup)
                self.assertIn(f"id: {upload}", setup)
                self.assertIn(f"ARTIFACT_ID: ${{{{ steps.{upload}.outputs.artifact-id }}}}", wait)
                self.assertIn(f"ARTIFACT_DIGEST: ${{{{ steps.{upload}.outputs.artifact-digest }}}}", wait)
                self.assertIn("Wait-GitHubArtifact.ps1 -ArtifactId $env:ARTIFACT_ID -ArtifactDigest $env:ARTIFACT_DIGEST", wait)
                download = download.split("- name:", 1)[0]
                self.assertIn("github-token: ${{ github.token }}", download)
                self.assertIn("run-id: ${{ github.run_id }}", download)
                self.assertIn("digest-mismatch: error", download)

    def test_native_suite_workflow_checks_cross_host_discovery_after_every_cell_succeeds(self) -> None:
        self.assertIn("needs: native-module-suites", self.matrix)
        self.assertIn("pattern: native-module-suites-*", self.matrix)
        self.assertIn("digest-mismatch: error", self.matrix)
        self.assertIn("verify-observed-matrix @cells --output $report", self.matrix)
        self.assertIn("path: ${{ runner.temp }}/native-suite-matrix-report.json", self.matrix)

    def test_candidate_report_requires_all_verified_same_run_matrices(self) -> None:
        self.assertIn("needs: [native-module-matrix, native-embedding-matrix, native-sample-matrix]", self.candidate)
        self.assertIn("pattern: native-*-matrix-report", self.candidate)
        self.assertIn("digest-mismatch: error", self.candidate)
        self.assertNotIn("run-id:", self.candidate)
        self.assertIn("$suite.sourceSha256 -cne $embedding.trackedSourceSha256", self.candidate)
        self.assertIn("$suite.sourceSha256 -cne $sample.trackedSourceSha256", self.candidate)
        self.assertIn("$sample.sourceCommit -cne $env:GITHUB_SHA", self.candidate)
        self.assertIn("sampleMatrixSha256 = (Get-FileHash -LiteralPath $samplePath", self.candidate)
        self.assertIn("releaseQualified = $false", self.candidate)


if __name__ == "__main__":
    unittest.main()
