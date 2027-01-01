# Specification provenance and requirement inventory

Run from the repository root:

```powershell
python eng\specification\manage.py verify
python eng\specification\manage.py check
python -m unittest discover -s tests\Tooling -v
pwsh -NoProfile -File eng\test-specification.ps1
```

`verify` checks every pinned file's path, byte length and SHA-256 against
`eng/specification-lock.json`, including the retained source license. It rejects
unlisted files and does not need a sibling specification checkout or network.
`check` also rejects stale generated requirement/report outputs.

`test-specification.ps1` runs **three separate independent pytest invocations**:
the frozen original corpus, the active corrected corpus and selected
working-draft examples. Dependencies are
provisioned from `eng/requirements-oracles.lock` using `--require-hashes`; the
runner never installs packages or uses a live sibling specification checkout.
The first two runs select the seven explicit HTTP/File/Git/OCI/catalog/federation standard
modules. The corrected run also selects active
`tools/test_implementation_[a-z0-9_]+.py` regression files. Manifest `testIds` are
provenance metadata, never executable selectors.

After `verify_corpus` succeeds, `run_corrected_oracles.py` materializes a new
`artifacts/specification-oracles/<mode>-<id>/overlay` from all locked original
paths, including `LICENSE`, and overlays only `correction_records`' active heads
in corrected mode. Added regression files are included. Every copy is a separate
file; source permissions and links are not propagated. All temporary test/Git
stores stay in that run's artifact directory. Original files, all historical
corrections, the lock/scope, manifest and existing requirement ledger are hashed
before and verified again after execution, including failure paths. Overlay
mutation, missing/unlisted files and links also fail the run.

The `draft` run copies only files from the selected Federation revision.
It runs seven modules for Federation, MQTT, deployment, Registry, WoT and
Publication, without corrections. Windows runs all cases. On other systems
the runner excludes the Windows device-name case and, on case-sensitive
filesystems, the filename-alias case. It verifies the exact deselected node
IDs and lists them in `platformExclusions`. Neither counts as a pass.
The receipt identifies the commit and pinned successor inventory. Tests of OPC UA references in
these examples do not establish companion specification conformance.

The first two runs contain OPC-UA-named parameter cases, so their fixed selector is
`-k "not opcua"`; no OPC-UA helper is imported by the module inventory. External
pytest configuration, conftests, plugin autoload and inherited Python/pytest
options are disabled. Every selected module must execute nonempty tests. The
runner reconciles actual collected node IDs and setup/call/teardown outcomes
against pytest XML case identities and totals. Empty runs, skips/xfails,
failures, errors, missing reports, different frameworks, unexpected deselections
and nonzero exits cannot produce a passing receipt.

Each run retains its own `report.json`, `results.xml`, `accounting.json`,
`control.json`, `pytest.log` and `LICENSE`. Reports include the correction-manifest
hash, every overlay file's origin/hash/size, protected before/after hashes, exact
module list and selector, actual runtime versions, and separate XML/collection
counts. The CI `specification-oracles` job invokes the PowerShell wrapper and
uploads these reports even on failure; it never adds the original and corrected
pass counts together.

```powershell
python -B eng\specification\run_corrected_oracles.py --mode corrected
python -B eng\specification\run_corrected_oracles.py --mode original
```

`--output` accepts only a new run directory beneath
`artifacts/specification-oracles`; existing outputs are never reused.
`--timeout-seconds` defaults to 600 and is capped at 900 per invocation (also
available as `test-specification.ps1 -TimeoutSeconds`). Logs are capped at 8 MiB,
XML at 16 MiB, and cancellation terminates the owned Windows Job/POSIX process
group, with bounded cleanup waits. These checks validate the supplied Python
oracle corpus, **not .NET conformance or native qualification**.

The baseline run executed 898 in-scope cases successfully and explicitly
deselected 38 OPC-UA-named cases. Nine existing OpenAPI-validator deprecation
warnings were retained; no .NET conformance credit is derived from those
Python results.

The initial `import --snapshot <directory>` accepts only the exact frozen
manifest hash in `scope.json`. It validates all inputs before copying, excludes
presentation artwork, and refuses to overwrite changed source evidence or a
different lock. A specification correction therefore needs an explicit reviewed
successor lock/scope, not a silent import of today's upstream branch.

Evidence-backed changes can instead be captured with
`capture_corrections.py --source <approved-spec-checkout> --case SPEC-NNN
--reason <explanation> --test <regression-test> <explicit-paths...>`.
Corrected bytes live separately under `tests/Conformance/Corrections`; neither
the original corpus nor previously captured corrections are overwritten.
`correction_records(root, original)` still returns one **active** record per path,
so active model resources and clause extraction use the latest verified successor.
`verify` checks the original inventory and every historical corrected file, not
just active heads, and rejects unlisted files, path aliases, links and collisions.

Correction manifest version 2 has exactly `schemaVersion`,
`baselineManifestSha256` and an ordered `entries` list. Each entry retains the
version 1 fields `case`, `path`, `originalSha256`, `sha256`, `bytes`, `file`,
`sourceCommitBeforeCorrections`, `reason` and `testIds`, and requires two more:

| Entry for a path | `predecessorSha256` | `predecessorCase` |
| --- | --- | --- |
| First correction of a frozen source | Frozen source hash | `null` |
| First correction of an added source | `null` | `null` |
| Subsequent correction | Immediately preceding correction's hash | Its case |

`originalSha256` always remains the frozen hash, or `null` for an added source.
Each path's cases must strictly increase as `SPEC-NNN`, without reuse, branching
or reordered predecessors. Different paths may share a case and interleave in
the list. Inventory paths use canonical forward slashes; `file` must be exactly
`tests/Conformance/Corrections/<case>/<path>`. Reasons and regression test IDs
must be nonempty, test IDs unique, and each file and the manifest at most 32 MiB.

Version 1 manifests remain readable without changes. The first capture that
adds records upgrades the manifest to version 2, retaining **all** existing
entries in their original order and adding the first-entry predecessor fields
above. Recapturing the active case with identical bytes does not rewrite or
migrate anything, including the recorded commit, reason and test IDs. Different
bytes under an already captured case fail explicitly; use a higher case for
that path. Earlier cases cannot be reused once a successor is active.

Capture validates the entire proposed history and all inputs before writing.
The shared `validate_corrections(root, original, document, pending=...)` preflight
accepts a map of new canonical evidence-file paths to bytes and returns the same
active-record map without writing. Capture creates new files exclusively, then
atomically publishes the manifest. Detected publication failures remove only
newly created artifacts; cleanup failures are reported explicitly. This is not
a multi-file crash-recovery protocol: interruption can leave unlisted artifacts,
which verification rejects rather than silently adopting or deleting.

## Active sources

`freeze_successors.py` selects merged `04cfc2b2` and pins the 19 open PR
heads from December 30, 2026. Use `sources()` for the current composition.
`historical_sources()` reproduces the previous selection. The older intake
notes below describe those snapshots.

| Documents | Selected input |
| --- | --- |
| Core and HTTP | #873; merged Unicode comparison rules and selected #860, #864, #865, #868–#870 and #872 clauses |
| Model and Events | #860 with #863–#865 Group constraints |
| Message | #866 with #867 inference and #871 native declarations |
| Endpoint and Pagination | Merged main |
| Schema and CloudEvents | #723, including its example corrections |
| Federation, bindings, Publication, Registry, WoT and OpenUSD | #571, including the deployment sections in Federation and the individual bindings |
| Descriptor, API and Media Endpoints | #796, #715 and #716 respectively |

At `e1584f3b`, #571 changes the OPC UA binding, Federation specification
and design, and Registry specification. The previous selection at `351e3fb1`
remains the clause source for unchanged documents. At `b9a231e3`, #796
clarifies producer-defined Descriptor property names. The model, example
and generated schemas are unchanged from `88c92f9a`.

For a `retainedFrom` entry, the freezer compares the bytes acquired at both
commits before writing the manifest. The verifier requires the earlier file at the same
repository path, with the same owner, kind, length and digest. Only
review-only entries can share that file. The draft runner uses the new
commit's inventory, not a fallback to the previous revision.

The query flag proposal #827 is retained for comparison with the selected
view indicators. The #859 schema-generation note is informative. The
OpenUSD model in #571 uses `ximportresources`, unlike the one in #796.
Neither the superseded sources nor the new selections confer qualification.
When retiring a supplemental obligation, retain the previous inventory as
`tests/Conformance/Reviews/<sha256>.semantic.json`. The generator checks its
digest and reconstructs the obligation against the original source before
archiving the review.

## Historical working-draft model sources

An unmerged draft model must not change the correction manifest: any manifest
change invalidates requirement reviews, even when the model is outside the
normative oracle. `eng/draft-models.json` records each draft model's source
GitHub repository (the repository that contains the pinned commit), source
commit, path and SHA-256. The model synchronizer copies only bytes whose digest
matches that entry from `tests/Conformance/DraftSources`.
`python -B eng\sync_models.py --check` rejects missing or changed sources.

A packaged draft model is an implementation input, not a released requirement
or conformance result. Its API validation and operation behavior still require
separate implementation and tests.

The selected API model uses the Git blob from PR #571 at `b6a3e152`. The
previous `14c29119` snapshot remains packaged as `api-legacy` with its original
CRLF bytes and hash. That snapshot matches the commit's LF Git blob after line
ending normalization, but is not byte-identical to it.

The HTTP/1.1, HTTP/2 and HTTP/3 model branches are pinned as review-only
artifacts from PR #571 head `a1da400e` in `eng/specification/successors.json`.
`sync_models.py` packages those source files without changing them, but
`BuiltInRegistryModels` does not add their versioned selectors to the compiled
models.

The Media Endpoint and Message snapshots select the exact PR #571 Git blobs at
`b6a3e152`. The earlier `811de7d2` snapshots remain packaged as `-legacy`
resources. The selected Endpoint snapshot already uses the corrected
`/messagegroups` target. Both Media Message include locators still resolve to
the active corrected Message model, not to the packaged Media Message snapshot
whose `query` is a string map. Model synchronization takes the HTTP `query`
array definition from the retained `upstream-4165ba00` model and preserves the
other SPEC-020 fields.
The Media model and its protocol options are byte-identical at both revisions.

PR #775 merged `HTTP` as the selector for all HTTP versions at `c196b8c`.
PR #571 at `b6a3e152` removes the versioned branches from its Endpoint and
Message models and refreshes the embedded Media snapshots.
The compiled models and HTTP-specific runtime rules now use the complete
`HTTP` selector without regard to case. Other protocol identifiers retain their
authored spelling and follow the applicable model; explicit Media validation
requires a supported Media selector. These changes have not yet been executed.

The Endpoint and Message prose at `upstream-c196b8c4` is retained as a
review-only successor. It contains the selector correction as well as later
Message status and MQTT content-type changes relative to `801aaf21`. The
Endpoint and Message normative composition remains at `upstream-d290b1ec`;
retaining this successor does not transfer its predecessor's reviews or
establish execution evidence.

The Registry model uses a separately frozen successor artifact.
`SUCCESSOR_MODELS` in `eng/sync_models.py` selects
`pr571-d757328e/workingdrafts/models/registry/model.json` from the verified
successor inventory rather than the historical correction chain. That model
and its selected specification both define the advertisement discriminator as
`binding`. A missing selected artifact rejects synchronization; it does not
silently restore the historical `name` vocabulary. This selection does not
rewrite either retained source or transfer earlier requirement evidence.

Retained draft sources and packaged model resources disable Git text conversion.
Their pinned hashes cover the retained bytes, including CRLF line endings where
present. Tooling checks the retained files' Git attributes and staged blob hashes
as well as their worktree bytes, so a locally passing copy cannot hide
normalization in a fresh checkout. Do not change provenance hashes to accommodate
line-ending conversion.

## Review workflow

The previously reviewed merged-source snapshot is frozen at
`801aaf218a3d954c87f5014eb00c37aff93c001b`. Its retained snapshot includes the
nine merged normative documents, domain models, all sixteen domain schema
outputs, the generator, its tests and the OpenAPI template. The nine normative
documents are byte-identical to the selected `upstream-d290b1ec` sources, so
their existing source-qualified clauses and reviews remain selected.
`freeze_successors.py` verifies this equality before writing anything; a
different normative document requires an explicit composition change rather
than transferring its predecessor's evidence. The newer snapshot's files are
review-only inputs, not duplicate requirements or an implicit override.

The earlier successor composition was:

| Documents | Selected source |
| --- | --- |
| Core, model, HTTP, events, Endpoint, Message, Schema, and CloudEvents | `upstream-d290b1ec`, verified byte-identical through frozen `801aaf21` |
| Pagination | `pr689-7af5c684`; the merged predecessor remains available with its archived reviews |
| Registry, OpenUSD, API, Media Endpoints, federation, HTTP federation, mapping, File, Git, OCI and Publication | `pr571-d757328e` |
| OPC UA binding | `pr571-f69085fb`, including the canonical `deprecated` event correction |
| WoT | `pr571-890b4a62` |
| Publication design | `pr571-d757328e`, selected informative design rather than a normative document |
| MQTT and downstream deployment binding profiles | `pr571-a20aed15` |
| Descriptor model and bundle behavior | `pr796-2791038c` |

The WoT closure schema and regression source at `pr571-aafe5b18` are a narrow
artifact supplement. The corrected schema permits an empty authored `href`
whose captured effective base identifies an external document. It retains the
eight canonical operators already specified by the selected WoT source.
The files and license remain review-only in the extraction inventory; the
normative composition and historical schema bytes are unchanged. Retaining
this artifact does not implement closure validation.

The OPC UA source at `pr571-2c460f9a` is a review-only supplement for the W28
alias document-view correction. Only its section 8.2 alias clause is selected;
the active binding source remains `pr571-f69085fb`. A provenance test requires
the retained files to differ only in that clause.

The OPC UA source at `pr571-da752b20` is a review-only supplement for the W29
deprecation-event precedence correction in section 9.1. A provenance test
requires it to differ from `pr571-2c460f9a` only in that clause. The active
binding source and the selected alias correction do not change.

The Publication source at `pr571-b9fcc009` is a review-only supplement for
the W30 reference comparison correction. Only the corrected reference-ID
comparison is selected; `pr571-d757328e` remains the active Publication source.
A provenance test requires the retained files to differ only in that clause.

The HTTP selector models at `a1da400e`, PR #715 and PR #716 remain separate
review-only inputs. Approved clause-level proposal selections are documented in
[specification feedback](../../docs/spec-feedback.md). Neither the newer merged
artifact snapshot nor a composition refresh marks requirements implemented or
qualified.

The alignment intake retains the changed merged files at `4165ba00` and
review inputs from all nine selected non-draft PRs. The MQTT, deployment, and
Descriptor specifications add normative requirements without replacing an
active document. The Pagination draft replaces the merged Pagination selection,
but not the HTTP binding selection. The #799 Events document replaces the
previous active Events successor. The earlier successor's reviewed rows live
in the content-addressed archive; the historical baseline is unchanged.
The #799 Core and HTTP documents remain review-only except for their exact
transaction-ID blocks. The event schema remains review-only.
The pinned #802 Primer is informative and does not add active obligations.
Its eight pruning scenarios are executable evidence for Core retention.
HTTP regressions also cover its binary attribute and sorted map guidance.
Select overlapping clauses only after comparing each proposal with its merge
base, merged main, and overlapping proposals. For an additive clause in a
review-only normative file, `selectedBlocks` lists the inclusive line ranges
of complete extracted blocks. The ledger keeps each block's original line
numbers, section, and whole-file hash. This selects the JSON `binary` clause
from #677 and the type namespace clause from #789 without selecting the rest
of either Core source. Model synchronization selects the verified merged HTTP query declaration
from this snapshot.
For overlapping normative text, `replaces` pairs a selected block's `new`
range with an `old` range in a named normative successor at the same path.
Both ranges must match complete extracted obligations. The explicit
retirement command archives the old row without retiring other blocks from
that source. The #689 HTTP `Content-Type` clause and six RFC 6266
`Content-Disposition` clauses use this selection; the binary header clause
is additive. The map-key encoding section replaces the prior header-name
clause and adds its separately extracted encoding and decoding obligations. `DocumentResponseUsesAttachmentFilenameAndNativeMediaType`
checks the quoted Resource ID on Resource and exact Version GET and HEAD
responses and on Resource Document PUT and POST responses.
`DocumentPatchRequiresDetailsAndDoesNotChangeTheDocument` checks why the
filename rule does not  to PATCH: the Document route rejects PATCH,
and `$details` PATCH returns metadata without changing the Document bytes.
The #715 API format consistency block replaces its #571 counterpart. The
ledger retains #715's exact wording and documents the conflict with the
unchanged model; the approved API-specific comparison leaves Core unchanged.
Nine independent #716 Media blocks cover model composition, role options,
Message exclusion, passive reads, SRT Stream IDs, WebRTC signaling references,
the pinned WHEP dependency, and SDP declaration syntax. The competing codec
compatibility provisions remain review-only under the no-matrix decision.
The Descriptor format and profile files referenced by
[xregistry/spec#796](https://github.com/xregistry/spec/pull/796) are retained
from [cloudevents/spec#1406](https://github.com/cloudevents/spec/pull/1406)
as dependency evidence. The CloudEvents proposal is not an independent
implementation target.

The approved `a20aed15` Publication, Registry domain, HTTP Federation,
Directory Mapping, File, Git, and OCI specifications replace their
`d757328e` clauses. The older sources and review archives remain available.
Review status and implementation evidence for the new clauses are recorded
independently of the archives.

The tooling suite reproduces all four Avro schemas retained from
[xregistry/spec#789](https://github.com/xregistry/spec/pull/789) using its
pinned generator, the merged `4165ba00` Message model, and the retained
`801aaf21` Endpoint and Schema models. This checks the selected Avro artifacts
separately from the historical multi-format baseline. It does not activate the
proposal's Core namespace clause in the requirements ledger.

After an intentional source refresh, use
`python eng\specification\manage.py generate --retire-superseded` to archive
requirements from retained sources that are now review-only. This explicit
operation verifies each retired clause against its original source and writes
a content-addressed review archive under `tests/Conformance/Reviews`. The active
ledger records the archive's path and hash; later generation verifies those
bytes. Historical clauses and missing or modified source evidence cannot be
retired through this command. Ordinary generation still rejects disappearing
requirements.

`generate` extracts uppercase normative keywords from prose blocks and table
rows in the seventeen explicitly listed normative documents. It records
content-derived IDs, exact line ranges, section paths, source hashes and family
owners. Fenced examples and HTML comments are not keyword requirements.

Extraction is deliberately **not semantic completeness**. One block can contain
multiple obligations; algorithms, schemas and examples can impose requirements
that keyword extraction misses. Review each family and its artifact inventory
and map actual public test cases. Do not fabricate case IDs.

Record a supplemental obligation in `semantic-obligations.json` when the
keyword inventory misses behavior grounded in an active normative document.
Each entry identifies the source `path`, whole-file `sha256`, inclusive
`lines`, `section` and a reviewer-written `text` with explicit requirement
strength. Use the ledger's source path, including the full retained corpus
path for a successor. Cite the normative clause that gives a referenced
schema or example its force; review-only material cannot introduce a
requirement. Generation preserves existing keyword IDs and adds supplemental
rows as unreviewed and pending. After semantic sign-off, any change to the
supplemental inventory requires explicit reset and repeat review.
Release scope selection and native evidence mapping reject a ledger that
does not match the current supplemental inventory.

Edit each requirement's `review` and `implementation` fields in
`tests/Conformance/requirements.json`. Reviewed rows need a rationale and
applicable roles. Implemented rows need reviewed test IDs. `generate` preserves
these fields, rejects removed IDs and changed reviewed-source hashes, and
regenerates `docs/conformance.md`.

The root `semanticCoverageReviewed` value stays false until the complete
procedural/artifact inventory has actually been reviewed. Changing it is a human
review assertion, not an automatic result of keyword extraction or test counts.
Any correction-manifest byte change, including history-only changes or migration,
changes `correctionsSha256`. Completed semantic reviews and reviewed/informative
rows in an otherwise pending ledger require explicit reset and repeat review.
An entirely unreviewed ledger must be regenerated before `check` succeeds;
regeneration does not turn pending work into qualification evidence.

## JSON-LD expansion vectors

Run the internal WoT replacement processor against the pinned W3C JSON-LD 1.1
expansion manifest with `python eng\test-jsonld-vectors.py --archive <archive>
--work-root <scratch-directory>`. The script's help lists the archive URL. The
script verifies the archive digest before extracting fixtures and the upstream
license. It writes the fixture hashes, one result per manifest entry, and a
same-process runtime record for .NET 8, .NET 10, and .NET 11. To also compare local
Native AOT builds of `XRegistry.JsonLd.VectorProbe`, pass `--native-probes
<net8-executable> <net10-executable> <net11-executable>`. The script requires matching native OS
and process architectures, the expected runtime major, zero JIT-compiled
methods, and byte-identical reports from the matching managed controls.
This comparison does not verify the executables' source provenance or
qualify a release. Context resolution uses
only extracted fixtures. The
vector probe disables the WoT-specific handling that preserves URI templates
as text on semantic Form targets for later routing.
Captured context URI policy checks the authored spelling before URI
normalization or context lookup. IPv6 scope identifiers and numeric IPv4
spellings that would be reinterpreted are rejected without acquiring a document.

The gate compares positive outputs and exact negative diagnostics. For each
matching positive vector it records the encoded UTF-8 byte count and verifies
that the exact budget preserves the output and one byte less is rejected.
It records JSON-LD 1.0-only cases as out of scope. Passing this gate does not establish
authored-occurrence parity or qualify the production WoT path for Native AOT.
Captured graph discovery, retained Thing Model lineage, bound Publication replay,
projection selection, form routing, definition relocation, envelope preparation,
and standalone WoT readers use the bounded processor. The retired processor
and its packages are confined to the Federation test project for differential
and regression tests.

For a processor-only Native AOT diagnostic, publish `XRegistry.JsonLd.VectorProbe`
for the host RID with `PublishAot=true`, `TrimmerSingleWarn=false` and
`IlcTreatWarningsAsErrors=true`. Run the resulting executable with the
verified fixture `tests` directory, an output JSONL path, and a new runtime
proof path. Compare the report with the managed report for the same framework
and fixture set. Check the native proof for zero JIT-compiled methods, the
expected runtime major and OS, and matching process and OS architecture.
The managed control must report a positive JIT count and `nativeAot: false`.
This diagnostic uses project references and does not qualify packaged consumers.

## Native execution receipts and release

`release` first performs consistency checks. Stable release requires at least
one applicable requirement in the selected inventory and rejects incomplete
semantic review, missing implementation or qualification evidence, missing native cells,
and changed or invalid execution receipts. Each applicable requirement needs
passing evidence in all twelve .NET 8, 10 and 11 Windows/Linux x64/Arm64 cells.

`python eng\specification\manage.py status` retains the combined ledger counts
and reports `releaseScope` separately, using the stable gate's source selection.
Its totals exclude superseded requirements and do not verify native receipts.
Use `python eng\specification\manage.py release --strict` to run the stable
specification gate against an alpha checkout without changing `version.json`.
If semantic review is still incomplete, the gate reports how many selected
clauses need review, implementation, or qualification, and lists remaining
implementation counts by owner. These counts exclude superseded requirements.

A receipt referenced by `nativeEvidence` contains `schemaVersion: 1`,
`framework`, `rid`, `nativeExecutable: true`, `passedTestIds`, `failedTestIds`
and `skippedTestIds`. The report's SHA-256 must match; failures/skips must be
empty and all mapped tests must be in the executed pass list. CI must produce
receipts from actual runner/native-process evidence, not synthesize green data.
Receipt structure and hashes are consistency checks, not signatures or proof
against a malicious release operator.

The stable gate rejects even a complete set of schema 1 receipts because
they do not bind the evidence to the release source. For local strict
qualification, pass `--native-cell FRAMEWORK RID RUN` and
`--supplemental-cell FRAMEWORK RID RUN` once per cell to `release --strict`.
The first directory contains all 13 generic suites. The second contains
OPC UA plus Bridge and SampleHosting on the frameworks they target (.NET 10
and 11). Each `RUN` is a retained suite directory, not a matrix summary.
Keep these directories outside the checkout: the verifier requires
the exact clean commit and the ledger already checked by the release gate.
It checks the raw native and managed results,
discovery records, and passing requirement coverage. Do not mix detached
matrix evidence with ledger receipt entries.

With detached evidence, selected requirements must be reviewed and
implemented before the matrix is checked. They need not claim qualification
in the committed ledger before the corresponding executions exist.
The detached check does not change ledger status or qualify package archives,
packaged consumers, or samples. A green provenance check is not conformance.
