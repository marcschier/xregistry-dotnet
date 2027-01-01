# Native File sources and OCI layout publication

`FileDocumentTreeReader` supplies exact, caller-owned streams to
`DirectoryMapping` without running an HTTP server. The selected root uses an
absolute `file` URI with no remote authority, query, fragment or credentials.
Already OS-mounted shares can be addressed through a local path; remote UNC
authorities are not accepted by the pinned binding.

The direct `FileDocumentTreeReader.Open(Uri)` seam and `FileRegistrySource`
now use the same original-spelling locator validation. `System.Uri` repair of
malformed percent escapes cannot open an existing literal-percent directory.
Encoded separators are rejected before UTF-8 decoding.
Valid `%25` escapes are decoded once; a literal `%2e%2e` filename is not a
parent traversal. Original encoded dot aliases remain rejected even when a
`Uri` was constructed from a native path. Foreign native path forms and legacy
drive-bar spelling fail explicitly rather than selecting a different root.
An encoded drive-relative prefix is also rejected after decoding. A POSIX
name containing a pipe is not treated as a Windows drive unless the pipe
follows a drive letter.

Windows traversal holds ancestor handles without delete sharing and opens each
component with reparse-point checks. Linux traversal uses directory-relative
`openat` with no-follow flags and `statx` regular-file/type checks. An `O_PATH`
descriptor pins each leaf without opening a device, socket or FIFO for I/O.
Only a verified regular file is reopened through `/proc/self/fd`. It does not
normalize or URI-decode a mapping href into another path.
Access denials and link violations report `policy_denied`. Native I/O failures,
including a sharing violation while opening an OCI index, report `unavailable`.

Every opened Windows root component, internal directory and file is checked
against its canonical handle-reported name. Internal comparison is anchored to
the captured canonical root, rather than a mutable drive-letter mapping; mapped
drive roots can therefore retain their File locator without treating a different
resolved tree as the same object. Case and short-name aliases cannot silently
select another spelling. Dedicated root/intermediate/file case regressions
supplement reparse and boundary tests.

The portable mapping limit counts 4,096 Unicode scalar values, not UTF-16
code units. Native file systems can impose shorter component or byte limits.
Linux checks the opened descriptor name and verifies that the pinned parent
directory lists the exact spelling. A normalizing mount can echo the requested
name through `/proc/self/fd` even though the directory lists only another
Unicode spelling. The reader rejects that alias as `invalid_package` before
reading the file. It compares names rather than inode numbers, so distinct
hard links remain valid. Each component check inspects at most 65,536 entries
before reporting `limit_exceeded`. Linux deployments must provide access to
the process's descriptor links and directory listings.

To exercise real NFC lookup on Linux, install FUSE 3, `pyfuse3` and `trio`
and run the built File suite in an isolated mount namespace:

```sh
unshare -Urm python3 eng/test-file-normalization.py -- dotnet test --no-build \
  -c Release --project tests/XRegistry.File.Tests/XRegistry.File.Tests.csproj --max-parallel-test-modules 1
```

The fixture lists one composed name but accepts both composed and decomposed
lookups. The ordinary filesystem control creates two distinct hard links.

The reader checks file size on the opened handle and verifies size/mtime again
on stream disposal. A non-empty read that reaches end of file before the
captured length reports `InconsistentSnapshot`, even if the length and
timestamp are later restored. A positive partial read alone is valid. A missing
file is null to the mapping adapter; permissions, links, invalid types and
exhausted limits are not represented as missing files. An unrepresentable
native component reports `limit_exceeded`. If the reader detects a change
on close, `inconsistent_snapshot` takes precedence over a size mismatch.

`registry.json` must contain a Registry record with `xid` set to `/`.
The mapping layer verifies descriptor length/SHA-256 before parsing or
returning content and distinguishes empty Documents from documentless Versions.
When the selected context supplies a root SHA-256, the reader checks it before
parsing. Otherwise it computes the hash from the captured root bytes. That hash
does not prove that a live directory is an immutable filesystem snapshot.

A metadata reference either embeds a complete record or index or points to a
separate file. A tree can combine both forms, but a single reference cannot.
Inline targets have no storage path. Their containing file's verified bytes pin
them. Loading a file charges its inline targets to the shared object and work
budgets, including targets outside a selective read. Their semantics are checked
only when visited. Inline nesting is bounded per containing file. A separately
referenced file starts a new inline-depth count.

Captured Registry, Group, ordinary Meta and Version metadata is checked against
the compiled model before it is cached or returned, including conditional
required fields and scalar rules. Version checks merge the owning Group's
instance `constraints` with its Group-type defaults, enums and equals rules
without changing stored metadata. Document requests perform these checks before
opening domain bytes. The storage representation's omitted navigation and
configuration fields do not waive validation of ordinary metadata. Filtered
definitions are cached by effective model identity; owning Group reads reuse the
pinned metadata cache.

For `hasdocument: false`, ordinary model-admitted fields named like the Resource,
`<RESOURCE>base64` or `<RESOURCE>url` remain metadata. Their exact JSON and
literal nulls are retained without base64 decoding or URI acquisition, while
their declared types still apply. The storage descriptor remains `none` and a
Document request still fails as unsupported. This does not permit inline bytes
or a conflicting URL on a detached local Document of a document-bearing type.

A relative URI target constraint that needs an explicitly authorized Registry context fails
with `UnsupportedOperation`; reading the mapping does not authorize a network
fetch or establish that target's model. An absolute URI/URL is exempt from the
Core `target` aspect and does not cause implicit acquisition. System timestamps use Core's full
RFC3339 grammar, including leap seconds, permitted offsets and sub-tick
fractions, rather than a narrower `DateTimeOffset` parser.

Complete Version collections and Resource views check their default flags,
ancestry, retention, single-root and `matchversions` constraints before
returning. The `createdat`, `modifiedat` and `semver` modes also require one
ordered ancestry chain. A non-sticky default identifies the newest leaf by
`createdat`, with case-insensitive Version ID ordering for ties. A Resource
limited to one Version cannot have a sticky default.

Exact Version reads verify the selected ancestor chain and the complete index's
retention bound. Every inline sibling in the opened index must agree with
Meta's default and have valid ancestry within the index. Checking an unrelated
inline chain stops at an external entry without opening its file.
A model with cross-Version constraints requires sibling Version
metadata too, never unrelated domain bytes. A manual read without those
constraints does not establish default selection across unvisited siblings.
Ancestry depth and work are bounded; matching numbers remain exact and timestamps
compare normalized instants without truncating their fractions. The returned
storage metadata retains its original representation.

`DirectoryMapping.ValidateAsync` explicitly walks the whole internal closure,
verifies every local Document including empty files, and returns the root hash,
closure class and counts of distinct metadata/local-document files. Its metadata
count does not include inline records or indexes. It does not build a full JSON
response, enumerate unreferenced project files, follow catalog/provenance links
or retrieve external-only domain Documents. Linked
snapshots can retain those external descriptors; offline-complete snapshots
reject them even during an ordinary metadata read that visits the descriptor.
Budget, context, cancellation and integrity failures return no partial
validation receipt. Ordinary selective reads do not prove unvisited closure.
For publication, `DirectoryMapping.PreparePublicationAsync` checks the full
tree before returning any files. It rejects paths that collide under Unicode
default case folding and retains each referenced file once, without changing
its spelling or bytes. Inline records do not allocate files. The producer can
copy the returned `Paths` using `OpenReadAsync` without reopening the input.
The returned tree does not make a live source atomic or authorize writes to
the destination.

To install a prepared tree, give `FileDocumentTreePublisher.PublishAsync`
an existing private parent directory authorized by the host and a new,
single-component snapshot name:

```csharp
var prepared = await DirectoryMapping.PreparePublicationAsync(reader);
var published = await FileDocumentTreePublisher.PublishAsync(
    prepared, authorizedParent, "snapshot-42", cancellationToken);
```

The publisher writes only reachable files to a fresh sibling staging
directory, checks their exact names through the File reader, then renames
the directory without replacing an existing destination. Use a local
filesystem with atomic same-directory rename. Keep other writers out of the
parent and staging area, never advertise `.xregistry-stage-` names and retain
old directories while readers use them. The returned URI names a complete
tree. This operation does not switch a moving alias or promise crash durability.

An interrupted file read reports `inconsistent_snapshot`; a short read
that returns bytes is progress, not a failure. A stable EOF followed by a
descriptor size or digest mismatch reports `integrity_error`.
Directory Mapping checks for cancellation after opening, reading, and
closing a source stream. It discards the result if cancellation occurs
at any of those boundaries.
If both the read and stream close fail, the close failure is available on
the original exception as `Data["DirectoryMapping.StreamDisposeFailure"]`.

Captured include material also uses `RegistryModel.CompileCaptured`: malformed
original directives and contradictions with known locally authored/imported
members fail before child reads. Original and resolved sources and `modelbase`
remain distinct capture context. The returned `modelbase` retains its fragment.
Include-document identity ignores that fragment but retains the query. No
mutable include is re-fetched, and unretained external include provenance is not
claimed independently verified.
When `modelbase` is a `file:` URI, the capture can retain supported native
path spellings. Same-document includes still check the captured definitions;
the mapping opens neither those targets nor any external include target.
Local include and Resource import chains honor the read session's depth limit
as well as the model compiler's own limits.

A Federation `model` read returns the interpreted model with the original
source and any captured resolved source. If `entity.model` is absent, the
mapping returns its compiled model. The mapping does not fetch includes or
rewrite `registry.json`. Model comparison and read construction use the same
work budget.

The reader tests include the three dot-alias regressions. Their Linux x64
Native AOT execution is reader evidence, not qualification of the local
publisher.

## Explicit source dispatch

`FileRegistrySource` implements `IFederationReadSource` and `IAsyncDisposable`.
It owns both a `FileDocumentTreeReader` and exactly one `DirectoryMapping` or
`OciSnapshot` session. It does not infer a format from files or fall back after
an error.

```csharp
await using var source = await FileRegistrySource.OpenAsync(
    endpoint: new Uri("file:///D:/snapshots/catalog/"),
    layout: FileRegistryLayout.OciLayout,
    reference: "release",
    authorizedRoot: new Uri("file:///D:/snapshots/"),
    budget: new FederationReadBudget(),
    cancellationToken: cancellationToken);

FederationReadResult result = await source.ReadAsync(
    new FederationReadRequest(
        FederationOperation.Document, "/dirs/main/files/sample"),
    cancellationToken);
```

The public factory overloads are:

```csharp
ValueTask<FileRegistrySource> OpenAsync(
    Uri endpoint, FileRegistryLayout layout, string? reference = null,
    Uri? authorizedRoot = null, FederationReadBudget? budget = null,
    CancellationToken cancellationToken = default);

ValueTask<FileRegistrySource> OpenAsync(
    Uri endpoint, string layout, string? reference = null,
    Uri? authorizedRoot = null, FederationReadBudget? budget = null,
    CancellationToken cancellationToken = default);

ValueTask<FileRegistrySource> OpenAsync(
    string endpoint, string layout, string? reference = null,
    Uri? authorizedRoot = null, FederationReadBudget? budget = null,
    CancellationToken cancellationToken = default);

ValueTask<FileRegistrySource> OpenProfileAsync(
    CatalogAdvertisement advertisement, Uri authorizedRoot,
    FederationReadBudget? budget = null,
    CancellationToken cancellationToken = default);
```

`FileRegistryLayout.DocumentTree` corresponds to exactly `document-tree` and
**forbids** a reference, including an empty or null-valued reference field in a
catalog entry. `FileRegistryLayout.OciLayout` corresponds to exactly
`oci-layout` and **requires** an explicit tag or digest. The string endpoint
overload requires an actual `file:` URI, not an implicitly interpreted native
path.

A direct factory invocation explicitly authorizes the selected root. The
optional `authorizedRoot` narrows it to an already approved enclosing directory;
`root-other` is not contained by `root`. The catalog helper always requires a
caller-supplied boundary: an advertisement never grants filesystem permission.
Original URI spellings, strict UTF-8 percent decoding, controls, separators,
dot/parent aliases, remote authorities, Windows streams/device names and
canonical Windows names are checked before binding bootstrap. Linux child
selection is relative to the opened authorization anchor; Windows retains the
existing no-delete-sharing ancestor pins.

`Context.Source` remains the selected File locator. `Context.FileOrigin`
records the selected layout, the original File root SHA-256 and whether the
source guarantees an immutable filesystem snapshot. The raw File reader
reports no such guarantee. The origin remains attached to detached results,
including catalog-selected and producer results, and does not become Core
metadata.

The selected root hash initially appears in both `Context.RootSha256` and
`Context.FileOrigin.RootSha256`. A captured Core graph has its own root bytes
and hash. Reconstructing that graph retains the original File root separately.
If a caller supplies a File root commitment, the reader rejects a mismatch
before interpreting the selected root. OCI contexts also retain the verified
root digest in `Revision` and the original selector in
`RequestedRevision`. OCI's `Context.IsImmutable` describes the verified
content-addressed graph, not an immutable filesystem volume or an atomic
upstream capture. `Capabilities` and the non-null compiled `Model` come from
the selected binding. Both layouts retain a producer-owned federation
capability without invoking a catalog crawler. OCI raw configs are not exposed
as API entities.

For external-only OCI Documents, the shared read returns an unfetched
`ExternalDocument` with `{"kind":"external","uri":"..."}`, no `Document` bytes,
and the pinned File/OCI context plus resolved Version XID. This matches the
shared DirectoryMapping/HTTP source contract used by bridge redirects. Native
`OciSnapshot.ReadAsync` still reports `Unavailable` for external bytes; no File
or OCI operation implicitly fetches the locator.

One source accepts one active operation at a time. Reentry and disposal during
an active read are rejected. Disposal closes the binding, tree and authorization
anchor; already returned owned JSON and document bytes remain usable.

Generic catalog selection accepts both absolute path forms returned by
`System.Uri`: `/...` and Windows drive forms such as `C:/approved/`.
Four independent locator cases cover drive, localhost, mapped-drive and POSIX
advertisements. Selection still does not authorize a filesystem read; the File
helper validates original spelling and the explicit boundary before opening it.

## Explicit local OCI publication

`FileOciLayout.PublishAsync` is a **producer operation**, not mutation through
`IFederationReadSource`. It accepts an already coherent, validated
`OciSnapshotPackage`, writes actual local OCI files and returns only after the
entrypoint has completed the required durability barriers.

```csharp
FileOciLayoutPublicationResult receipt = await FileOciLayout.PublishAsync(
    package,
    destination: new Uri("file:///D:/snapshots/published/"),
    reference: "release",
    authorizedRoot: new Uri("file:///D:/snapshots/"),
    options: new FileOciLayoutPublicationOptions(),
    cancellationToken: cancellationToken);
```

Full signature:

```csharp
ValueTask<FileOciLayoutPublicationResult> PublishAsync(
    OciSnapshotPackage package, Uri destination, string reference,
    Uri? authorizedRoot = null,
    FileOciLayoutPublicationOptions? options = null,
    FederationReadBudget? budget = null,
    CancellationToken cancellationToken = default);
```

The destination must already be an ordinary authorized directory. Empty new
layouts and existing valid layouts are supported. The publisher creates only
its `blobs`/`sha256` directories, content-addressed files, OCI controls, a
persistent `.xregistry-oci.lock`, and individually named temporary files. It
never recursively removes a directory or garbage-collects old snapshot objects.

Merging a local OCI entrypoint retains unknown string-valued annotations,
including empty keys/values permitted by OCI's annotation rules. They remain
non-authoritative metadata; duplicate JSON keys, invalid annotation value types
and graph/entrypoint limits still fail.

Publication order:

1. Verify the selected local filesystem and real directory barriers, then
   acquire an exclusive OS-backed writer lease for the directory.
2. Read and validate existing layout controls, prepare the bounded entrypoint
   merge, and reject duplicate selected tags or capacity failures before
   updating any reference.
3. Stream each required object through exact size/SHA-256 verification into a
   private same-directory temporary file, flush it, and place it without
   replacement. Existing digest files are verified and flushed, never rewritten.
4. Flush the blob directories and root before publishing the selected reference.
   Recheck controls for observed changes outside the writer lease.
5. Flush the prepared entrypoint, atomically replace its name, then flush the
   selected directory and parent directory before acknowledging success.

Windows uses retained no-follow/no-delete-sharing directory anchors and
handle-relative NT rename. The Win32 rename wrapper does not support the needed
destination-directory handle contract. Linux uses `openat`, `mkdirat`,
`renameat2`, `unlinkat`, `statx`, `flock` and `fsync`. Object identity and mount
checks are performed on opened handles. Symlinks, reparse points, device objects
and multiply linked files are rejected.

The writable policy is intentionally narrower than File reads:

- Windows: a fixed local **NTFS** volume with working file/directory flushes.
- Linux: the **ext4** driver, confirmed against the opened mount's identity;
  network, overlay and memory filesystems are unsupported.
- Publication directories, files and the selected directory's parent must be
  on the same qualified filesystem/mount. Choose a directory *inside* a mounted
  filesystem, not its mountpoint.

An inability to establish those guarantees produces an explicit failure, not
a best-effort durability claim. No SQLite, Server or Storage package dependency
was introduced, and the Storage durability helper was not moved or refactored.
Writers must honor the directory lease. These guarantees do not prevent a
filesystem owner or privileged non-cooperating process from deliberately
corrupting its own files. Windows readers can also cause explicit sharing
failures rather than the writer bypassing their handle protections.

### Reference preservation and bounds

Other entry descriptors and top-level entrypoint annotations are preserved.
Updating one tag replaces exactly its selected entry atomically. Duplicate
entries for that tag are `Ambiguous`, even when their digests match; publication
does not silently repair them or choose another tag. Digest publication retains
an existing eligible root entry or adds an untagged entry when needed.

Both existing and resulting `index.json` are bounded to **256 descriptors and
1,048,576 exact UTF-8 bytes**. Existing whitespace counts toward input size.
The resulting merge is checked after encoding, not estimated from character
counts. `MaxEntryPointDescriptors` and `MaxEntryPointBytes` may lower those
bounds, not raise them. Old roots and unrelated OCI artifacts are retained but
not recursively acquired or revalidated; the newly published package's closure
is the operation's content guarantee.

`FileOciLayoutPublicationOptions.Limits` defaults to finite 16-MiB objects,
256-MiB cumulative bytes, 32,768 requests/objects and 4,000,000 work units.
Streaming buffers are 64 KiB; exact empty documents remain zero bytes and never
become the two-byte OCI placeholder. The default operation/observer timeout is
two minutes, configurable up to ten minutes. Native filesystem calls still
complete under the operating system's I/O contract.

The receipt exposes `Context`, `EntryPointSha256`, `ObjectsWritten` and
`ObjectsReused`. Its context identifies the OCI layout and Registry root
digest, but does not assert an immutable filesystem snapshot. The Registry
root digest is distinct from the hash of mutable `index.json`.

### Cancellation, faults and acknowledgement

`Checkpoint` is an optional trusted host callback at `WriterLocked`,
`ObjectsDurable`, `BeforeReferenceCommit`, `ReferenceReplaced` and
`ReferenceDurable`. It supports progress, cancellation and fault injection, but
does not replace any native durability operation. Artifact metadata is never
executed as a callback.

Cancellation before reference replacement propagates without acknowledging a
new reference; immutable unreferenced objects may remain. After a possibly
visible replacement, I/O failure, deadline or cancellation produces
`FederationException(Unavailable)` with diagnostic
`publication_ack_unknown`. It must not be interpreted as rollback.
`ReferenceDurable` occurs after the native barriers, and success follows that
checkpoint. A competing writer receives `Unavailable` / `writer_busy`.
Unsupported barriers/storage and observed control changes are explicit failures.
Only owned, still-temporary files are removed during cleanup.

## Qualification and bounded scope

The tests live in `FileDocumentTreeReaderTests.cs`, `FileRegistrySourceTests.cs`
and `FileOciLayoutPublicationTests.cs`.
Read tests use the independent frozen mapping and OCI corpora, not writer output
as their sole oracle. Actual publication is inspected through `OciSnapshot`
and the frozen `tools\oci_examples.py` subprocess for both linked and
offline-complete packages.

| Requirement | Public test evidence |
| --- | --- |
| Explicit modes and references, no fallback | `FrozenLayoutsDispatchExplicitly`, `ReferenceRulesAndUnknownLayoutsFailBeforeReads`, `SelectedLayoutNeverFallsBack` |
| Uniform unfetched external Document contract through File OCI dispatch | `LinkedOciFileSourceReturnsTheSharedUnfetchedDocumentDescriptor` |
| File origin, supplied root commitments and producer results | `EveryFileReadRetainsTheLayoutAndFilesystemGuarantee`, `SuppliedFileRootCommitmentsAreVerifiedAndRetained`, `MismatchedFileRootCommitmentsRejectBeforeRootInterpretation`, `FileBackedProducerResultsRetainOriginOutsideCoreMetadata`, `CapturedGraphRetainsOriginalFileRootSeparatelyFromGraphCommitment` |
| Observed early end of file and valid empty or end reads | `ObservedPrematureEndIsInconsistentSnapshot`, `CapturedLengthAndEmptyReadReturnNormalEndOfFile` |
| Caller authorization and original path safety | `AuthorizedBoundaryIsComponentAware`, `CatalogAdvertisementsRequireAnExplicitAuthorizedBoundary`, `UnsafeOriginalLocatorsCannotBecomeNormalizedAuthorizedPaths`, `AuthorizedRootsAndSelectedRootsNeverFollowReparseOrSymbolicLinks` |
| Drive-relative and legacy drive prefixes, POSIX pipe names | `DriveRelativeUrisCannotBecomePosixRoots`, `EscapedLegacyDrivePrefixesAreRejectedOnBothPlatforms`, `EscapedAbsoluteDriveRemainsAbsoluteOnlyOnWindows`, `PosixNamesContainingPipesAreNotWindowsDrivePrefixes` |
| Owned lifetimes and error cleanup | `OwnedSourceAndReturnedResultsHaveSeparateLifetimes`, `FailedBootstrapClosesBothOwnedRootAndBoundaryAnchors` |
| Actual durable local publication and exact bytes | `FreshLayoutPublishesExactBytesAndDurableReference`, `IndependentPythonOracleAcceptsActuallyPublishedLayout` |
| No overwrite of bad content-addressed files | `ExistingCorruptDigestBytesAreNeverOverwrittenOrPublished` (wrong size and same-size corruption) |
| Retained references and exclusive writer | `ExistingReferencesArePreservedAndSameReferenceMovesAtomically`, `OneDirectoryHasOneActiveWriter`, `UnrelatedEntryMetadataAndTopLevelAnnotationsArePreservedWithoutAcquisition` |
| Exact input/output entrypoint bounds | `EntryPointDescriptorLimitPreservesAll256EntriesAndRejectsTheNextReference`, `ExistingEntryPointExactByteLimitIncludesWhitespace`, `OutputByteLimitIsCheckedAfterMergeAndBeforeAnyReferenceUpdate` |
| Failure, cancellation and unknown acknowledgement | `InjectedFailuresRetainOldSelectionOrReportUnknownAcknowledgement`, `CancellationBeforeAndAfterReferenceReplacementHasDistinctOutcomes`, `ObservedControlChangesBeforeCommitCannotBeOverwritten`, `PrecancelledPublicationAndExpiredCheckpointCannotAcknowledgeAReference` |

Build outputs are isolated from shared project PDBs:

The current File suite passes **all 147 cases on Release net8.0 and on
Release net10.0**. An earlier source revision passed all 73 cases in the
net10.0 win-x64 Native AOT executable, whose PE has no CLR directory. That
native run does not qualify the current source.

```powershell
dotnet test --project tests\XRegistry.File.Tests\XRegistry.File.Tests.csproj -c Release -f net8.0 --artifacts-path artifacts\file-integration-build --no-ansi --results-directory artifacts\file-integration-build\results\net8
dotnet test --project tests\XRegistry.File.Tests\XRegistry.File.Tests.csproj -c Release -f net10.0 --artifacts-path artifacts\file-integration-build --no-ansi --results-directory artifacts\file-integration-build\results\net10

$env:VSInstallerPath = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
$env:PATH = "$env:VSInstallerPath;$env:PATH"
dotnet publish tests\XRegistry.File.Tests\XRegistry.File.Tests.csproj -c Release -f net10.0 -r win-x64 -p:PublishAot=true --artifacts-path artifacts\file-integration-build -o artifacts\file-integration-build\native\win-x64
& .\artifacts\file-integration-build\native\win-x64\XRegistry.File.Tests.exe --no-ansi --results-directory artifacts\file-integration-build\results\native-win-x64
```

The Windows native evidence executes real NTFS barriers; it does
not claim physical power-loss testing, network/overlay durability, or executed
Linux/ARM64 qualification of the publisher. Destination-directory creation
and complete sample composition remain host responsibilities.

### Linux x64 execution

An earlier relocated File suite passed all 75 cases on .NET 10 Linux x64
Native AOT, including the actual local OCI publisher on an isolated ext4
volume. The non-root container had a read-only root, no external network, and
no installed .NET runtime. Its published output carries the unchanged mapping,
OCI and Python-oracle fixtures instead of finding a sibling checkout.
This run does not qualify the current source. ARM64, mapped-share and physical
power-loss qualification are also not covered by this evidence. See the
[roadmap](roadmap.md#durability-and-performance).
