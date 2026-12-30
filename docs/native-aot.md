# Native AOT qualification

Runtime libraries target .NET 8, .NET 10, and .NET 11. The principal samples
build for .NET 10 and .NET 11; their published runtime remains .NET 10.
Required release platforms are Windows/Linux x64 and ARM64; annotation,
cross-compilation, emulation and successful JIT execution do not satisfy those
runtime cells.

Packable projects enable trimming/AOT analysis through `Directory.Build.targets`.
The samples and qualification probes publish Native AOT explicitly. Use normal
NuGet restore with centrally managed package versions, matching native
toolchains, and the actual published binaries:

```powershell
pwsh -NoProfile -File eng\test-model-packages.ps1 -RuntimeIdentifier win-x64 -ArtifactsRoot D:\temp
pwsh -NoProfile -File eng\test-client-sample.ps1 -RuntimeIdentifier win-x64
pwsh -NoProfile -File eng\test-storage-native.ps1 -RuntimeIdentifier win-x64 -Framework net10.0 -DataRoot D:\xregistry-test-data
pwsh -NoProfile -File eng\test-git-interop.ps1 -RuntimeIdentifier win-x64 -Framework net10.0
```

For an offline model probe, pass `-DependencyFeed` with an absolute path to
a feed containing the runtime and Native AOT toolchain packs. The freshly
built xRegistry packages still come only from the probe's own feed.

On Windows, the scripts prepend the Visual Studio Installer directory so the
compiler can find `vswhere`. Do not inherit a `vcvars64` Platform setting for
ordinary managed builds. Linux compilation needs clang and zlib development
headers. Durable-storage tests require local ext4 rather than an overlay
filesystem; their CI job provisions a separate per-job ext4 data volume.

The model-package gate accepts an existing absolute `-ArtifactsRoot` parent
and creates a fresh child for its feed, consumers and cache. Use a short path
on Windows: the SDK's runtime-copy step can report a present file as missing
when its cache path reaches the 260-character Win32 boundary. The default
remains `artifacts\package-smoke`; selecting a parent does not reuse an old feed.

NuGet restore is lockfile-free. Native/RID and portable restores use isolated
project output and package-cache locations where the qualification scripts
require them; they do not replace central package versioning, NuGet audit, or
package-source mapping.

## Actual native execution

A native-publish runtime configuration can make
`RuntimeFeature.IsDynamicCodeSupported` false **even under CoreCLR**. That flag
alone is insufficient proof. Qualification probes also require
`IsDynamicCodeCompiled` to be false and
`JitInfo.GetCompiledMethodCount()` to be zero.

Native results are associated with the actual published artifact and hash. The
model-package, client-sample, storage-crash and Git drivers execute a real
managed negative control. It must fail native-only work before network/storage
side effects, or report non-native status for a sample's `runtime-info` command.

These checks do not authenticate an arbitrary untrusted executable's report.
Release receipts require the exact qualified source, package, runner, artifact,
and executed-case evidence described by the
[conformance](conformance.md) and [release](releasing.md) gates.

Every repository test project now includes the same opt-in
`NativeExecutionProofTests` through `Directory.Build.targets`; setting
`XREGISTRY_NATIVE_PROOF_PATH` captures that process's dynamic-code flags and JIT
count. Set a distinct proof path for each separately executed test host.
Evaluated compile items contain exactly one copy in each of the 16 projects.
At the common-proof checkpoint, the managed gate passed 10,852 cases plus
283 tooling tests.
The additional proof cases establish availability of the measurement, not
native execution or specification coverage.

## Reproducing complete native module suites

`eng\run_native_suites.py` publishes and executes all thirteen generic library
test projects for one framework/RID cell. Unlike the package-consumer probes,
it runs each complete native TUnit suite and its matching managed assembly.
Select an individual project while investigating a failure:

```powershell
python eng\run_native_suites.py --framework net10.0 --rid win-x64 --project XRegistry.Core.Tests --artifacts-root D:\temp --work-root D:\temp
```

Omit `--project` to run all thirteen suites, or repeat it to select several.
Use a separate invocation with `--supplemental` instead of `--project` to
run the OPC UA tests on all three frameworks and the Bridge and SampleHosting
tests on .NET 10 and 11. The driver passes the verified checkout as
`XREGISTRY_BRIDGE_TEST_ROOT` to both Bridge processes so detached builds
read the same tracked configurations and fixtures. This invocation always
checks discovery and records test identities. The `strict_conformance`
workflow input enables these runs
and the strict specification check. It does not change the ordinary CI gate.

Keep `dotnet`, Git and Python on `PATH`; Windows link fixtures use both `pwsh`
and `powershell.exe`. Install the File/OCI independent-oracle dependency
closure, with versions and hashes constrained by the existing oracle lock:

```powershell
python -m pip install --require-hashes --only-binary=:all: -c eng\requirements-oracles.lock 'jsonschema[format-nongpl]'
```

Missing tools or oracle dependencies fail the gate; they do not turn cases
into skips. Before publishing a suite, the driver checks for its required peer
settings and reports missing or wrong-kind paths without printing their
values. Models requires FFmpeg, MediaMTX, and GStreamer; ASP.NET Core requires
aiortc and a loopback TURN fixture; Federation requires the peers below.
Run `python eng\run_native_suites.py verify-fixtures` to check the settings
without building or requiring a clean checkout. Use `--project` to narrow the
check. The suite runner reports missing settings for all selected projects
before publishing any of them. Python paths must point to package roots
containing `aiortc` and `aiohttp`, or `paho.mqtt`, as appropriate. These checks do not import the
packages or determine whether the peers respond.
On Linux, suites that use writable file storage also check the scratch
filesystem before publishing, so an overlay-backed temporary directory
does not fail halfway through a suite.

Install the independent WebRTC peer into a dedicated fixture directory:

```shell
python3 -m pip install --require-hashes --only-binary=:all: \
  --target "$peer_directory" -r eng/requirements-webrtc-peer.lock
export XREGISTRY_TEST_AIORTC="$peer_directory"
```

The lock covers Linux x64 and Arm64 with CPython 3.12 or 3.13, and Windows
x64 with CPython 3.13. The pinned versions do not have a complete Windows
Arm64 wheel set. Resolving wheels for a target is not an interoperability run.

On an isolated Linux test host with `turnserver` on `PATH` and
`XREGISTRY_TEST_AIORTC` set, run the ASP.NET Core cohort through
`eng/test-webrtc-turn.py`. The wrapper waits for coturn to answer on loopback,
passes temporary credentials only to the fixture and test command, and
stops coturn when the command exits. Do not run two fixtures in the same
network namespace: the relay range is fixed at UDP ports 49200-49263.
The Linux native suite jobs provision this peer and use the same wrapper
for their native and managed runs. They also provision GStreamer 1.24.2
from Ubuntu 24.04 and verify the FFmpeg and MediaMTX archive hashes before
extracting the executables. The pinned FFmpeg listener answers RTSP/1.0
SETUP with `mode=record`; Ubuntu's FFmpeg 6.1 answers with `mode=receive`
and cannot serve as that fixture. Linux x64 and Arm64 install Paho by
wheel hash and verify the architecture of the digest-pinned Mosquitto
image. Linux x64 also installs the pinned OpenUSD wheel. Windows x64 jobs
verify and install FFmpeg, MediaMTX, and the locked Python peers. They extract the
verified Windows MQTT broker without running its installer and build the
loopback-only Pion TURN peer from `eng/turn-peer`. Windows
GStreamer, the Arm64 OpenUSD peer, and
Windows Arm64 MediaMTX also need separate provisioning.

```shell
python3 eng/test-webrtc-turn.py -- dotnet test \
  --project tests/XRegistry.AspNetCore.Tests/XRegistry.AspNetCore.Tests.csproj \
  -c Release --treenode-filter '/*/*/MediaSignalingHttpTests/*'
```

The package-consumer artifact verifier checks three distinct source
fingerprints: before packing, after packing, and after execution. Each
checkpoint must agree with the summary's source digest. It also distinguishes
the ordinary JIT control (both dynamic-code flags enabled) from the
feature-masked JIT control (both disabled); each must reject execution.
All three reports record the OS and .NET major version measured inside the
process, not just the requested RID and the compile-time target framework.
The native report must record real GET dispatches for both origin-wide and
mounted Registry discovery, not just a passing case name.
The runner records the native executable and managed control assembly hashes
before execution and rejects a run if either binary changes.
The downloaded-artifact verifier also compares first-party runtime assets
with their entries in the retained NuGet archives and requires each selected
package assembly to target the reported framework. Each archive's nuspec must
match the inventoried package ID and version. When the checkout is verified,
the nuspec repository and commit must also match it. Third-party archives are
not retained; their asset-to-archive checks run during restore.
The verifier checks each JSON document against the inventory using the same
bytes it parses, rather than relying only on the earlier file inventory scan.
Use `EmbeddingEvidence.py verify-matrix` with one `--cell FRAMEWORK RID SUMMARY`
per downloaded cell to check all twelve artifacts together. This requires the
same source fingerprint and exact NuGet package bytes across the matrix. It
does not attest that the source was a clean release commit.

Run `eng\test-embedding-packages.ps1 -PackOnly` once to produce a shared
development feed. Pass that run directory as `-PackageSourceRun` to each
consumer. Each consumer requires the producer's before/after pack fingerprints
to match its own source, copies the exact archives into its isolated feed, and
rechecks their hashes after testing. Feed verification checks that each
archive's NuGet ID and version match its filename and the recorded versions.
The native CI workflow uses one producer
artifact for all consumer jobs and verifies their twelve downloaded results
together against the original producer archive hashes and source fingerprint
using `verify-matrix --producer-run`. CI also requires each shared package's
NuGet repository and commit to match the workflow's selected source.
Before and after packing or consumer execution, CI verifies that the entire
tracked checkout has the expected commit and exact committed bytes. The
matrix job checks the retained commit and tracked-source digest from each
producer and consumer against its own verified checkout. It retains the
`--output` report with the checked source identity, exact package hashes,
and the summary and artifact-inventory hashes from each verified cell.
The report records development evidence, not release qualification.

The complete Federation suite needs an authenticated loopback MQTT broker,
Paho, and OpenUSD. Set `XREGISTRY_TEST_MQTT_PAHO` to the Paho package directory
and `XREGISTRY_TEST_OPENUSD_PYTHON` to the executable with `pxr` installed.
Install Paho from `eng/requirements-mqtt-peer.lock` into a fixture directory
and OpenUSD from `eng/requirements-openusd-peer.lock` into the Python
environment used by the fixture. Use `pip install --require-hashes
--only-binary=:all:` for both locks. The OpenUSD lock covers CPython 3.12
and 3.13 on Linux and Windows x64; the pinned release has no Arm64 wheels
for those platforms.
The fixture can start an isolated broker around the normal native suite driver:

```powershell
.\eng\test-mqtt-deployment.ps1 -PodmanWslLoopback -ScratchRoot D:\temp -Framework net10.0 -RuntimeIdentifier win-x64 -ArtifactsRoot D:\temp
```

Use `-FixtureCommand` and `-FixtureArguments` to run a different executable
in the same broker scope. Before running it, the wrapper completes a
loopback TLS handshake using the generated certificate and the `localhost`
name. The wrapper removes its broker and restores the
caller's MQTT settings when the executable exits. It uses Podman unless
`-ContainerRuntime docker` is selected; either runtime requires the broker
image to be present locally. On Windows, `-BrokerDirectory` instead uses
portable Mosquitto and `mosquitto_passwd` executables from the given directory.

`-PodmanWslLoopback` is for Windows with a Podman WSL machine. The fixture
requires the broker image to be cached and removes its broker and credentials
after the driver exits. With no framework or RID, the script still runs only
the scoped MQTT tests.

Both roots must already exist and be absolute paths. The artifact root gets a
fresh run directory; the work root supplies `TEMP`, `TMP` and `TMPDIR` for the
test processes. Use local NTFS/ext4 for storage tests. The selected RID must
match the actual host, and each process's proof must report that OS and process
architecture. Cross-compilation and emulated processes cannot qualify a cell.

The FileServer, client, and FederationBridge CI sample jobs retain a
`committed-source.json` alongside their runtime reports only after verifying
the same committed checkout before and after the sample run. The source record
includes hashes of the sample report and retained run log. The jobs require
output showing ILC execution with no IL or linker
diagnostics. The sample scripts use fresh build directories and take the
managed controls from those same builds, so a rerun does not reuse a prior
native compilation. Sample verifiers record the native executable and managed
assembly hashes and check that neither changes during execution. This does
not qualify the sample matrix or package feed.

To check the retained sample matrix, run `python eng\verify_native_samples.py`
with `--cell SAMPLE RID ARTIFACT` for each of `client`, `file-server`, and
`bridge` on each of the four RIDs, and `--output REPORT`. Run it from the
matching clean checkout. It checks all twelve source records, report and log
hashes, compile diagnostics, exact fixture check names and counts, and
reported native and managed runtime identities. It hashes the retained native
executable and managed assembly and compares them with the runtime report.
It also checks the executable's PE or ELF header for the expected platform
and architecture without running the downloaded binary. Windows executables
must not have a CLR header, Linux executables must have an entry point, and
managed controls must have a CLR header on both platforms.
The `native-sample-matrix` CI job runs this check on the downloaded artifacts
and retains the summary. It does not rerun the samples or qualify a release.

The driver requires a clean committed checkout. It computes the Git blob ID
and evidence SHA-256 from the same raw read of each tracked file and repeats
the inventory after every suite. A checkout with line-ending conversions that change
the committed bytes does not qualify. Ignored files outside known build,
test-result, and Python cache directories also block source verification.
For example, remove an ignored project-local `packages.lock.json` rather
than letting it influence restore without appearing in the source inventory.
Every publication uses a new build
directory, must execute ILC and must emit no IL warning or error. Native and
managed runs must pass every applicable case and produce identical
multisets of class, method and parameterized-case display names. The runner
accepts only the exact, checked-in Storage and Publication cases marked for
the other OS as exclusions. They remain in discovery and TRX but never count
as passing coverage. The TRX must also give the expected OS restriction as
the reason for each skip. On their owning OS, those same cases must appear
exactly once and pass. Missing, changed, duplicated, or unexpected skipped
cases fail the gate.
The same-process proofs must report the selected .NET major version and OS,
with matching process and OS architectures. The native proof requires zero
JIT compilations. The managed baseline must report non-native status with a
positive JIT count, and the converter must reject it without creating a receipt.

Each run retains source inventories and a summary; each suite retains publish
and execution logs, the actual native executable, both TRX files, process
proofs and a native receipt. The driver hashes the native executable and its
matching managed test assembly before execution and checks both hashes again
before writing the suite's evidence. CI retains both files for later comparison.
The development summary records the source commit and the executable,
managed-assembly, TRX, proof and receipt hashes; it is not a release attestation.
Use `python eng\run_native_suites.py verify-observed-run --run PATH --framework TFM
--rid RID` to verify retained evidence against a clean checkout. The verifier
rebuilds the observed test-ID report from the retained evidence and compares
its exact digest. It checks ILC execution and IL diagnostics in the exact
publish logs hashed during the original run, rejects linker diagnostics,
and re-derives each receipt from the original TRX and proof. Complete matrix
verification requires unique, matching execution IDs on the test definitions
and results, exactly one passing same-process proof test, and summary counters
that agree with the passing cases and verified OS exclusions. The
verifier also reruns the receipt converter on
each retained managed proof and requires the specific non-native rejection,
without writing into the evidence directory. Add `--require-complete` to
require all generic suites and discovery records, or `--supplemental` to verify
the separate binding and sample run. Native suite and embedding CI cells wait for their uploaded
artifact ID and digest to appear in the current run's artifact list. They then
download that exact archive, check its digest, and verify the downloaded evidence
before reporting success.
Use `verify-observed-matrix` with one `--cell FRAMEWORK RID RUN` per cell
to verify an entire retained suite matrix against one clean checkout. The
verifier checks tracked test project paths at any depth under `tests` before
opening the retained cells, so a nested project cannot silently fall outside
the matrix. Generated and untracked files are not part of this inventory. For
each framework, every project's checked discovery identities must agree
across Windows and Linux on both architectures. The matrix report also lists
mapped test IDs that lack a passing, unambiguous signature in any cell or
resolve to different signatures across frameworks. It lists selected
non-informative requirements with no test IDs or with unresolved test IDs
separately. A separate count identifies test IDs that passed in every
applicable cell on all frameworks and resolved to the same signature in
the verified OS exclusions. For requirements whose only test-ID gaps are
these exclusions, the report also identifies cells where none of the mapped
tests passed. Add `--require-requirement-coverage` to reject a matrix with
unmapped requirements, unresolved test identities or outcomes, or any
requirement without at least one passing mapped test in every cell.
For strict coverage, supply one `--supplemental-cell FRAMEWORK RID RUN` per
generic cell. Each pair must have the same source and ledger. A test ID
cannot match both runs. A Bridge or SampleHosting method is not expected on
.NET 8, but another mapped test must cover that requirement there.
Complementary OS-specific tests may together cover a requirement; a skip
never counts as a pass. This option does not qualify a release. CI runs
the ordinary matrix check after
all twelve suite jobs succeed and retains a development matrix report with
the checked source commit, checkout hash, discovery identities, and the
verified summary and observed-report hashes for each cell. When the suite,
packaged-consumer, and sample matrices pass, CI compares their tracked
checkout hashes and records all three verified report hashes in
`native-candidate-report`.
The consumer report identifies the exact producer package hashes. This
candidate report does not qualify a stable release.
The packaged-consumer verifier also rechecks each inventoried publish log
for fresh ILC execution and rejects IL or linker diagnostics.
The CI embedding matrix independently recomputes the producer input
fingerprint from the verified checkout before accepting the feed and
consumer artifacts.
For local verification of all three matrices together, run
`python eng\run_native_suites.py verify-candidate` with twelve
`--suite-cell FRAMEWORK RID RUN` entries, twelve
`--embedding-cell FRAMEWORK RID SUMMARY` entries, twelve
`--sample-cell SAMPLE RID ARTIFACT` entries, the original `--producer-run`
directory, and a new `--output` path. The command checks all three matrices
against one clean checkout and the packaged consumers against the original
feed. It recomputes the embedding input manifest from tracked
checkout files and requires it to match the producer's manifest. The embedding
matrix rechecks the producer archives and checkout proof after verifying the
consumer cells.
Pass `--expected-package-version` with the intended release version to
reject a feed containing a different version, even if its hashes and
consumer results otherwise agree. This check does not authorize publication.
Add `--require-requirement-coverage` and the twelve `--supplemental-cell`
entries to reject native suite coverage gaps before emitting the combined
development report. The sample executable checks cannot replace these tests.
The native suite CI matrix passes `--check-discovery` and
`--report-observed-test-ids`. Local invocations can pass the same flags.
`--check-discovery` requires every listed case to belong to the selected test
assembly and compares TUnit's native and managed
discovery records by case UID and signature and checks that every listed case
has an unambiguous TRX result. It rejects discovery files that changed after
listing. A separate identity digest hashes the reconciled records in UID
order so host comparisons are independent of listing order and formatting. The observed ledger report rechecks both test binary hashes and
revalidates the native and managed process proofs. It checks that both
retained TRX files pass, agree on executed
cases, include the same-process proof test, and support the reported method
groups, even without discovery records.
When discovery is enabled, it also checks those records
against the TRX cases and reports distinct signature counts. It maps test IDs only from
the same selected sources as the stable release gate, verifies the ledger,
scope and lock against the captured source hashes, and counts the superseded
historical requirements it excluded. Per-requirement diagnostics identify
missing test IDs, ambiguous groups or signatures, and groups whose signatures
were not checked. Platform-excluded cases count toward group and signature
ambiguity, but not toward passing case counts. A group with no passing cases
is listed separately as a discovery-only match. A checked group with one signature records a SHA-256
digest of its project, assembly, class, method, arity, parameter types, and
return type. A ledger test ID of `signature:<lowercase SHA-256>` selects
that exact signature, even when the corresponding short method ID is
ambiguous. The digest covers the sorted-key, ASCII-escaped UTF-8 evidence
JSON (two-space indentation and a trailing newline) of `project`, `className`, `methodName`,
`assemblyFullName`, `methodArity`, `parameterTypeFullNames`, and
`returnTypeFullName`. A selector with no passing cases remains unmatched
for execution evidence. Discovery cannot detect a test omitted from both
lists, and matching a selector does not qualify a release.
A failed suite remains failed while later suites run; a source change aborts
the remaining suites. Neither a partial run nor a receipt inside a failed
summary qualifies that cell.

The `native-module-suites` job in `aot.yml` schedules all twelve framework/RID
cells and uploads evidence after failure as well as success. Linux jobs
provision a separate ext4 test-data volume. The Linux Arm64 cells use the
OpenUSD 26.5 Python fixture built on a native Arm64 runner by
`openusd-fixture.yml`, because PyPI does not publish that wheel. The builder
verifies the upstream source archive against its SHA-256 and records the
source revision and build environment. Both framework cells download the
same artifact by ID, verify its digest and archive checksum, and check that
the fixture can load `pxr` and create an Sdf layer before running the suites.
The same workflow builds OpenUSD from source on Windows Arm64 with pinned
oneTBB source and a native CPython 3.13 interpreter. Both Windows architectures
download their own GStreamer 1.24.2 and Python GI bundle from
`gstreamer-fixture.yml`. The builder verifies the source archive and upstream
MinGW portability patch, builds the required RTSP/RTP plugins, and records the
MSYS2 package inventory. The
consumer checks the archive, Python architecture, library version, plugins,
and loopback bind before publishing the native suites. Windows Arm64 also
downloads the same pinned FFmpeg build as Windows x64, for its own architecture,
and builds MediaMTX 1.21.4, Mosquitto 2.1.2, and the existing TURN peer as
native Arm64 executables. Both Windows architectures use the same authenticated
MQTT and loopback TURN fixture launchers. `webrtc-fixture.yml` builds the four
missing Arm64 WebRTC wheels (`aiohttp`, `av`, `cryptography`, and `google-crc32c`)
from pinned sources. It links PyAV to the shared Arm64 build of the pinned
FFmpeg release and builds Cryptography with pinned OpenSSL. Both Arm64
qualification jobs download the same wheel artifact and reconstruct its
hash-locked requirements before installing or running it. Before uploading
the artifact, the builder verifies that the peer can send and decode a
640x480 H.264 frame over loopback. The Windows Arm64 fixture negotiates H.264
because its pinned FFmpeg build does not include the VP8 encoder (`libvpx`).
Other platforms retain their default codec negotiation.
The retired WoT JSON-LD oracle runs
in the managed gate only; the Federation suite exercises the production
processor on both runtimes without loading the oracle dependencies.
OPC UA, sample-hosting and bridge tests run separately from the generic
suites when `strict_conformance` is selected. Scheduling these cells does not
establish that they pass, review requirement mappings or promote a package's
qualification status.

The driver passed complete Core and Models suites at
`18728752587a11d9fabc1af1b95426c2d3a57bc5` on both .NET 8 and .NET 10/
Windows x64: 756 and 1,006 native cases respectively, with matching complete
managed case inventories. Their receipts aggregate 268 and 332 methods.
Both native processes reported Windows x64 with zero JIT compilations; both
frameworks' managed baselines reported non-native status with positive JIT
counts and were rejected without receipts. Source inventories remained
unchanged. Evidence is retained in `D:\temp\native-suites-mfdnfwlc` (.NET 8)
and `D:\temp\native-suites-rh3auxlv` (.NET 10). These selected subsets do not
qualify a complete thirteen-project cell.

The complete .NET 10/Windows x64 cell subsequently passed at
`1bdfa6fa3a9416c479dc21ff748daaf07ab24828`: all thirteen suites executed
5,082 native cases and matching complete managed baselines. Every publication
ran ILC without IL diagnostics; native processes reported zero JIT compilations,
and every managed control was rejected without a receipt. The source inventories
remained identical. `D:\temp\native-suites-p15lg48q` retains the passing summary
and each suite's executable, case reports, proofs and hashes. This is a complete
development cell, not requirement-level release qualification.

## Current evidence and uncovered cells

The complete Validation suite at `5b956dc878d7bab7c9755e3368eae80203d5ec35`
passed on Windows x64 under .NET 8 and .NET 10: 5,736 cases and 994 methods per
framework. The runs include the Protobuf declaration-scope, import-visibility,
cross-syntax enum, adjacent-literal, typed-constant, reserved-range,
option-target and leading-decimal corrections, RPC empty statements, grammar
token-kind checks, file-wide package scope, explicit unpacked-field constraints
and enum option policy outcomes, floating-default radix checks, character and
Unicode scalar decoding, and byte-preserving hexadecimal/octal escape decoding.
Text consumers check UTF-8 after adjacent literals are combined; bytes defaults
retain arbitrary octets. The refreshed runs also include message-only `lazy`,
64-bit integral `jstype`, singular declaration options, shared option-name
grammar, decoded NUL rejection in `json_name`, RPC `idempotency_level` and
field/enum-value `debug_redact` checks. The current runs also cover authored
`map_entry` rejection, shared native-option scope checks, scalar generator hints
and Avro 1.12 protocol alias ownership across named types and within records
and anonymous requests. These cases ran alongside the earlier API,
Smithy and Avro checks. Both publications ran ILC without
IL diagnostics. Native executable, managed control, report, proof and receipt
hashes match; regenerated receipts and complete native/managed case inventories
agree. Both managed proofs were rejected, and source inventories remained
unchanged. Both native proofs report zero JIT-compiled methods; the matching
managed controls report 4,024 under .NET 8 and 4,005 under .NET 10.
The source inventory SHA-256 is
`360c137b22f727d663d010f51c36e6e486c19e06f2378dea7219aa875ee77df4`.
Evidence is retained at
`D:\temp\xregistry-validation-5b956dc-net8\native-suites-h2p843lp` and
`D:\temp\xregistry-validation-5b956dc-net10\native-suites-me_xvqrb`.
These selected-project runs do not refresh other platforms or complete
thirteen-suite cells, or promote requirement-level qualification.

The complete Models suite at `58743c8cb8d15caf78688571dd4b1010b8da4960`
passed on Windows x64 under .NET 8 and .NET 10: 1,144 cases and 354 methods per
framework. This includes the packaged Media model, inherited options and
deprecation checks, strict description-reference syntax and bounded deferred
runtime obligations. Both publications ran ILC without IL diagnostics.
Native executable, managed control, report, proof and receipt hashes match;
regenerated receipts and complete native/managed case inventories agree.
Both managed proofs were rejected, and source inventories remained unchanged.
Evidence is retained at
`D:\temp\xregistry-models-58743c8-net8\native-suites-4_55d6s1` and
`D:\temp\xregistry-models-58743c8-net10\native-suites-k5uz97x3`.
These selected-project runs remain development evidence. They do not execute
media connectors, establish receiver compatibility, refresh other native
platforms or promote requirement-level qualification.

The package-only model consumer at `6b3aa357b7a79b49f3dddb4f2b05935130c7c416`
passed natively on Windows x64 under .NET 8 and .NET 10 using a fresh local feed
and package cache. Each run checked eleven exact source hashes, compiled every
built-in model, resolved the new Media snapshots and confirmed that Media stays
outside the general composite. Both managed controls were rejected, neither
publication emitted IL diagnostics, and the package nuspecs identify that exact
source commit. Package, native executable, managed control and log hashes are
retained in
`D:\temp\xregistry-media-package-6b3aa35\ebd09c9dea8a43cd8a12cd0db1013e43\artifact-audit.json`.
This is selected-package evidence, not a refreshed native TUnit matrix or
per-requirement qualification.

The [corrected matrix at `e502e5d`](https://github.com/marcschier/xregistry-dotnet/actions/runs/41133118088)
completed all four .NET 10 cells successfully on Windows/Linux x64 and ARM64.
Each downloaded cell passed all thirteen suites, with 9,118 native cases and
2,636 methods. Each retained managed control DLL matches its summary hash.
Native executable, TRX, proof and receipt hashes also match; complete native/managed case
inventories agree, managed proofs are rejected, publications have no IL
diagnostics, and source inventories remain unchanged. The artifacts are retained
under `D:\temp\xregistry-native-41133118088-<rid>-net10` for each corresponding
RID; the Linux ARM64 run directory is `native-suites-68p2vdvt`.
This demonstrates the managed-assembly retention rule for all thirteen suites.

At the same source, the downloaded Windows/Linux x64 and ARM64 .NET 8 cells
each passed nine suites and 7,675 cases, including all 4,563 Validation cases.
Their retained managed controls, proofs and receipts match their recorded hashes.
AspNetCore, HTTP, Federation and Git still fail publication with IL2026/IL3050 diagnostics from
`JsonOptions.CreateDefaultTypeResolver`. The first Windows ARM64/.NET 8 job
failed during SDK installation with an internal CLR error, before any harness
ran. Its isolated retry completed all suite publications and has the same nine
passed suites and four JSON-host failures as the other .NET 8 cells. The retry's
retained artifacts were audited for exact binary/control/report/proof/receipt
hashes, complete case parity, rejected managed proofs, unchanged source and the
two specific IL diagnostics in each failed publication. Its evidence is retained
at `D:\temp\xregistry-native-41133118088-win-arm64-net8\native-suites-fa8tjf8s`.
These results belong to `e502e5d`, before the subsequent scoped-selector
changes. They remain development evidence with `releaseQualified: false`;
no per-requirement native qualification has been promoted.

The Models suite at `d2fafe7e95b3716d568efbe0c8630cb0ab619d85` passed on
Windows x64 under both frameworks: 1,032 cases and 336 methods per framework.
All four canonical Media validation methods ran, including the byte/hash-checked
embedded publisher vectors and model. Complete native/managed inventories,
binary/control/report/proof/receipt hashes, regenerated receipts, unchanged
source and rejection of managed proofs were verified; neither publication
emitted IL diagnostics. Evidence is retained at
`D:\temp\xregistry-models-d2fafe7-net8\native-suites-3j4_btqw` and
`D:\temp\xregistry-models-d2fafe7-net10\native-suites-t00sbyja`.
These selected-project runs do not establish provider media accuracy, receiver
compatibility or full model-type coverage.

The later selector source at `f72e125cbe71fd82a03d45cc75b55777c83a13df`
passed the complete Validation suite on Windows x64 under both .NET 8 and
.NET 10: 4,820 cases and 845 methods per framework, including presence-text
comparisons and unquoted numeric left operands. Both publications ran ILC
without IL diagnostics, complete native/managed case inventories agree, and
managed proofs are rejected. Native executable, managed control, TRX, proof and
receipt hashes match; source inventories remain unchanged. Evidence is retained
at `D:\temp\xregistry-validation-f72e125-net8\native-suites-kohfj26m` and
`D:\temp\xregistry-validation-f72e125-net10\native-suites-8yvy_pmc`.
These selected Validation runs do not qualify complete thirteen-suite cells or
promote requirement-level evidence.

The earlier [native matrix at `1bdfa6f`](https://github.com/marcschier/xregistry-dotnet/actions/runs/41054105332)
completed with 32 successful jobs and four failed jobs. All four .NET 10
complete-suite cells passed on Windows/Linux x64 and ARM64, as did the 28
separate package, sample and storage jobs. Each .NET 8 complete-suite cell
failed the IL diagnostic gate for AspNetCore, HTTP, Federation and Git test
hosts. The other nine suites passed in each failed cell, including the File/OCI
oracle cases after their hashed dependencies were installed. A failed
thirteen-project summary does not qualify a .NET 8 cell.

The retained suite artifacts are in `D:\temp\xregistry-native-modules-1bdfa6f`.
They include failure evidence; Linux test volumes unmounted successfully.
All eight downloaded summaries were audited against their retained native
executables, TRX files, proofs and receipts, including complete managed/native
case inventories and rejection of managed proofs. This run did not retain the
managed assemblies themselves; their recorded hashes cannot be independently
rechecked. The corrected run above demonstrates the replacement upload rule.
These results belong to `1bdfa6f`, before the WoT closure contract source
reconciliation at `514f6eac` was retained locally. They do not establish
native qualification against that later source inventory or complete
requirement mappings.

The earlier [native matrix at `c7ff014`](https://github.com/marcschier/xregistry-dotnet/actions/runs/41044488180)
passed all 28 jobs on Windows/Linux x64 and ARM64: eight generic package-consumer
cells, four model-consumer jobs executing both frameworks, eight storage cells,
and four jobs each for the client and bridge samples. The .NET 10 storage jobs
also executed the durable HTTP probe. Generic consumer receipts are described
in [consumer embedding](consumer-migration.md#current-evidence-and-limits).
These jobs qualify their development probes, not the complete native TUnit
suites or every specification obligation.

The eight generic consumer artifacts each contain 27 passed cases, zero
IL diagnostics or JIT compilations, both rejected managed controls and matching
executable hashes. Their raw before/after source inventories agree; comparison to the
source commit respects the repository's declared Git text line-ending rules.
The downloaded reports and binaries are retained at
`D:\temp\xregistry-native-matrix-c7ff014`. Four reports for each of the client,
bridge and durable HTTP samples and eight process-crash/restart reports also
passed.
This refresh replaces the older package-consumer checkpoint at `ecd2a3b`;
it does not refresh every module's full-suite receipt.

The complete Federation TUnit suite passed 626 native cases on .NET 10/Windows
x64 at `6d143c4456a9d5d9f369e9c62daebbefc770d12a`, including all 157 scoped,
document-local and JSON Pointer WoT resolver cases. Publication ran ILC with zero
IL diagnostics.
The same process reported `nativeAot: true` and `jitCompiledMethods: 0`; its
managed control reported `nativeAot: false` and 3,981 JIT-compiled methods and
was rejected by the receipt converter.

The run is retained locally at `D:\temp\xregistry-fed-native-6d143c4`, with its
publish/run logs beside that directory. `receipt.json` records 242 distinct
passed methods, zero failed and zero skipped; parameterized executions are
combined using their worst outcome, so the method count differs from the 626
executed cases. The native executable's SHA-256 is
`2b0755f9cfb9204617872a0457200784b35c0199e3964a7a2fab19f9ad095eb9`.
This is one full-suite development cell, not a package-consumer receipt, a
reviewed requirement mapping or completion of the eight-cell native matrix.
The matching .NET 8 publication still emits the two framework JSON warnings
described below and is not qualified.

The complete Models TUnit suite passed 954 native cases on .NET 10/Windows x64
at `af72b7f60433be4fab9e81285e4a6c006915fd73`, including all 43 incremental
assignment cases. ILC ran with zero IL diagnostics. The same-process proof
reported native execution with zero JIT compilations; the managed control
reported false/3,981 and was rejected without creating a receipt.
`D:\temp\xregistry-models-native-af72b7f` retains the proof, TRX and receipt,
with publish/run logs beside the directory. Its receipt records 313 distinct
passed methods, zero failed and zero skipped. Executable SHA-256:
`1b5edadb01828e064b4f67ee8cfbdde7947451a8995298fa68ce8684d9c82d73`.
This establishes execution of the pure allocator, not a durable incremental
publication adapter or complete profile qualification.

Complete Server and Storage.File suites passed natively on .NET 10/Windows x64
at `f97af1b91ac79e3a02a2eb19736230b8b69bf2c5`: 886 and 32 cases respectively,
including all 28 incremental publication cases and all three file-backed
deletion/restart cases. Both publications ran ILC with zero IL diagnostics.
Both execution proofs reported native status with zero JIT compilations;
managed controls reported false/3,997 and were rejected without creating receipts.
The Server suite's two reflection-based byte-equivalency assertions were
replaced with ordered byte equality before publication; no warning was suppressed.

The runs are retained in `D:\temp\xregistry-server-native-f97af1b` and
`D:\temp\xregistry-storage-native-f97af1b`, with publish/run logs beside them.
Each contains its proof, TRX and converted receipt. Server's receipt records
415 distinct passed methods; Storage.File's records 30. Neither has a failed or
skipped method. Executable SHA-256 values are
`b55c799ef46da65bbd35219519bc20af0267f083cdba7d7778e062e627459648`
for Server and
`de0fc0a455b0ddd7ede5e5bf31fa3f62572765451a7689481d55c437d0272f53`
for Storage.File. This establishes one native publication/durability cell.
Incremental reference selection, the other native cells and requirement-level
release qualification remain open.

The subsequent profile-selection checkpoint
`c19673704e3bc8add83c23fed9d2c9f2979afa14` refreshed complete Models and
Federation suites in the same native cell. Models passed 985 cases, including
all 31 incremental selector cases; Federation passed 636 cases, including all
10 incremental provider cases. Both ran ILC with zero IL diagnostics and
reported native execution with zero JIT compilations. Models' managed control
reported false/3,981; Federation's reported false/3,982. Both were rejected
without creating receipts.

Evidence directories are `D:\temp\xregistry-models-native-c196737` and
`D:\temp\xregistry-fed-native-c196737`, with publish/run logs beside them.
Their receipts aggregate 329 and 250 distinct passed methods respectively,
with zero failed or skipped. Executable SHA-256 values:
`de3ffaff376242c3894db9d6f9fcb47964aedb476322fa5695121af0cb6b0a4a`
for Models and
`f2432873cb0d070a0c0e0a7e1a26ac4701eae570545385fbc694fbeddd29cb4d`
for Federation. These runs cover parsed incremental selection and scoped
acquisition. They do not establish complete URI/context processing, refreshed
Server/Storage.File execution at this newer source, other platforms or
requirement-level release qualification.

Later live HTTP workflows exposed and corrected missing Core error arguments
and over-rejection of uninlined document-view navigation. At
`306e6cd6d494de9b6cf0f5e47563dbd4c2d5e43f`, the complete HTTP suite passed
421 native cases on .NET 10/Windows x64, including all 28 TM/TD incremental
workflow cases. ILC ran with zero IL diagnostics. The same-process proof
reported native execution with zero JIT compilations; the managed control
reported false/3,999 and was rejected without creating a receipt.

`D:\temp\xregistry-http-native-306e6cd` retains the TRX, proof and receipt,
with publish/run logs beside it. The receipt aggregates 136 distinct passed
methods, with zero failed or skipped. Executable SHA-256:
`d91381b9a232e66547cba3d241de5591ac3c74cdc71cbdbf1704f7e393e6ed3d`.
This qualifies the tested live HTTP workflow on in-memory persistence, not a
durable HTTP restart workflow, another platform or complete Server/Federation
suite execution at this source.

The HTTP suite was refreshed at `449d22934f72c1608f764adee0397c8b05b321ae`
with actual file-backed deletion/restart workflows. All 427 native cases passed
on .NET 10/Windows x64, including all 34 incremental HTTP workflow cases.
Six of those cases reopen `LocalFileStore`, its persistence adapter and the
HTTP host through three lifetimes, preserving greater-than-64-bit allocation
after retained history, Resource deletion or Group deletion.
ILC ran with zero IL diagnostics. The same-process proof reported native
execution with zero JIT compilations; the managed control reported false/3,999
and was rejected without creating a receipt.

`D:\temp\xregistry-http-native-449d229` retains the TRX, proof and receipt,
with publish/run logs beside it. The receipt aggregates 137 distinct passed
methods, with zero failed or skipped. Executable SHA-256:
`e27420657888bb185ff6e9b41560bbc60fd527bab51938f5eb3f6187ae3e363a`.
This extends the tested HTTP path to orderly file-store close/reopen; it does
not qualify crash or power-loss behavior, other platforms, refreshed package
consumers or complete execution of the other module suites at this source.

After common proof inclusion at
`c7ff0146084dd85272e13073a00f5706a276139f`, the complete Core suite passed
756 native cases on each of .NET 8 and .NET 10/Windows x64. Both publications
ran ILC without IL diagnostics; both same-process proofs reported native
execution with zero JIT compilations. Managed controls reported false/4,005
and false/3,999 respectively and were rejected without creating receipts.

Evidence directories are `D:\temp\xregistry-core-native-c7ff014-net8` and
`D:\temp\xregistry-core-native-c7ff014`, with publish/run logs beside them.
Each receipt aggregates 268 distinct passed methods, zero failed and zero
skipped. Executable SHA-256 values:
`7ded8561d97ebc401a37f876cf974f4fd1475ddd087cb72e61f62d2f7bc855e5`
for .NET 8 and
`f1903e361214ee771213945c2cb5b579f8d0a00158b452d223ce223666af90df`
for .NET 10. These two Core cells do not qualify other module suites, the
remaining platforms or reviewed specification requirements.

The complete Models suite was then refreshed at
`611fb0be03be89d9a005437a65ba29aae9b796d8`: 1,006 native cases passed on
each of .NET 8 and .NET 10/Windows x64, including all 76 Media Endpoint cases.
Those cases cover every declared producer streamformat, exact-case open
codec identifiers and the absence of a codec/format compatibility matrix.
The full managed gate passed 10,894 cases plus 283 tooling tests.
Both native publications ran ILC without IL diagnostics, reported zero JIT
compilations and rejected their managed controls, false/4,006 and false/3,999.

Evidence directories are `D:\temp\xregistry-models-native-611fb0b-net8` and
`D:\temp\xregistry-models-native-611fb0b`, with publish/run logs beside them.
Each receipt aggregates 332 distinct passed methods, zero failed and zero
skipped. Executable SHA-256 values:
`97657b8df7c7ee1ea945bc42388d5e9f671feed42fac1639674775eeac5493fb`
for .NET 8 and
`5c81a0cb37a46301e469f657fccfcb16e410a6758dac526b20e70052dc788825`
for .NET 10. Three W26 successor blocks now map to reviewed public tests;
the complete model-type matrix and provider/receiver execution remain pending.
No requirement was promoted to native qualification or global semantic review.

The module-level receipts below are historical and have not been refreshed
against the complete successor source set. Do not treat their counts as
qualification of the current implementation.

| Windows x64 native suite | .NET 8 | .NET 10 |
| --- | --- | --- |
| Core model, metadata, queries and numbers | 750 passed | 750 passed |
| Models, including Message/Endpoint materialization | 750 passed | 750 passed |
| Server, including final Message/Endpoint admission | 834 passed | 834 passed |
| Federation and producer model/capture constraints | Not refreshed | 458 passed |

The successful executables have native PE headers, no CLR directory and no IL
warnings; hashes are in `artifacts\resume-final-native-images.json`. Validation
429/TFM, OCI 270/TFM, File 93/TFM and Git 155/TFM are separate module receipts.
The .NET 8 Git test host emitted two ASP.NET framework IL warnings and is not
described as warning-free. No shipping package-consumer IL warning was
suppressed.

An earlier eleven-package run at `artifacts\embedding\29c45e4bd888` passed 25 native
consumer cases per Windows x64 TFM and ordinary/feature-masked JIT rejection
controls. The source fingerprint is
`5328167584619aded4223746a71c1fe2ea0d48f201513a4e49cc7a61cc0946e5`.
The three principal samples pass 17/14/6 checks; native storage passes 28 tests
and six process-crash/restart cases. Reference Git smart-HTTP interoperability
passes 26 cases and 56 exchanges on each Windows x64 TFM.

The historical source oracle passed 976 explicit cases with 38 OPC-UA
exclusions through SPEC-020. The combined ledger now retains 1,835 historical
blocks and 2,424 successor blocks. Of the successor blocks, 580 still require
review, 1,705 have no mapped test, and none has native evidence. Their count
does not establish conformance.
The strict tooling retains rejected receipts for a concurrently changed
protected ledger and for pytest subtest/XML accounting disagreement.

The passing matrix does not cover every module-level binding, federation,
interoperability or performance case. Full native requirement receipts,
unimplemented profiles, peer limitations and release approvals remain open.
The outstanding work is tracked in the
[roadmap](roadmap.md#native-platforms-and-package-consumers). Older checkpoint
receipts and before/after narratives are retained in the
[changelog](changelog.md#package-consumer-checkpoints).

## .NET 8 HTTP test dependency warning

System.Text.Json 10.0.x declares its reflection-default getter through
`FeatureSwitchDefinition`. ILC 8 does not fold that newer declaration to the
configured constant. ASP.NET Core 8 therefore retains
`JsonOptions.CreateDefaultTypeResolver` during analysis and emits IL2026/IL3050
even when the published runtime configuration disables JSON reflection.
The current-source reproduction used ASP.NET Core/ILC 8.0.33 and the pinned
System.Text.Json 10.0.12. Changing routes to raw `RequestDelegate` does not
remove framework JSON initialization.

The `XRegistry` package includes a `buildTransitive` compiler substitution for
.NET 8 Native AOT publication. It substitutes only
`JsonSerializer.get_IsReflectionEnabledByDefault()` and only when the compiler
feature `System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault` is
`false`; the resulting getter returns that same configured value. Managed
builds, .NET 10 builds and reflection-enabled publication are unchanged.
Repository project builds import the same targets. This supplies the older
compiler's feature-switch representation without suppressing diagnostics,
enabling reflection or changing dependency versions.

A disconnected HTTP request can raise `ConnectionResetException` before its
`RequestAborted` notification arrives. The adapter aborts that transport instead
of treating it as a storage failure. Disconnect fixtures register the callback
before signaling readiness and observe cancellation while the application
pipeline remains active; Kestrel can retire the token when that pipeline
returns. A TCP send half-close alone does not establish peer disconnection.

The retained historical runs above remain failed. Only a fresh source-matched
run with zero IL diagnostics, actual native execution and complete
native/managed case parity can qualify a corrected cell. The shared native
proof also asserts that JSON reflection is disabled in a genuine native
process. Earlier clean-cache Client/Core consumers used framework JSON and
passed 31 native Kestrel checks; see
[HTTP compression](http-compression.md) for that separate evidence.

The generic all-package consumer also uses framework JSON on .NET 8.
Federation and Publication no longer force a System.Text.Json 10.x dependency
into an ASP.NET Core 8 application. Fresh Windows x64 development consumers
pass all 27 cases on both target frameworks with zero IL warnings, while both
managed controls fail native-only work as required. The source and package
receipts are identified in
[consumer embedding](consumer-migration.md#current-evidence-and-limits).
This correction does not change the TUnit host's own dependency graph or
qualify unexecuted platforms.
