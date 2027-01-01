# Native OCI snapshots

**Linux x64 source-specific evidence:** 185 OCI cases passed in a
.NET 10 Linux x64 Native AOT executable, without an installed .NET runtime or
external network access. This includes the independent Python producer oracle.
The executable ran as a non-root user with a read-only container root and
isolated writable test directories. This receipt predates the current escaped-XID
source and is not source-matched Linux qualification for those changes. ARM64
and live remote-registry qualification are not covered.

`XRegistry.Bindings.Oci` targets the [version-1 native OCI snapshot draft](https://github.com/xregistry/spec/blob/351e3fb1d5860c2c8c10ec0ec178958f9130d7bb/workingdrafts/bindings/oci.md)
in `tests\Conformance\Successors\pr571-351e3fb1\workingdrafts\bindings\oci.md`
(SHA-256 `248203f0e3d0a5e6b40bac708b0a43645ac5bb46c2e6133bd19cafe572077c05`).
The original source remains immutable under `tests\Conformance\Sources`.
It targets `net8.0`, `net10.0` and `net11.0`, with trimming/AOT analysis
enabled. It does not run Docker,
ORAS, Git, Python, containers, archive extraction, or domain-document code.
Python is an independent **test oracle only**.

The package implements the **native resolver**, **producer** and
**compatible artifact copier** roles for native xRegistry snapshots.
All three support nested indexes. ORAS is an independent peer, not a package component or a
prerequisite for reading or publishing. The package is not an xRegistry HTTP server. It does not
reinterpret directory-mapping records as OCI metadata or manufacture URLs for
an HTTP facade.

## Public integration contract

| Interface | Contract |
| --- | --- |
| `OciSnapshot.OpenAsync(IOciObjectReader, reference, budget, cancellationToken)` | Resolve one explicit tag/digest once, verify and pin the root, and compile captured model material without external acquisition. |
| `OciSnapshot.OpenLayoutAsync(IDocumentTreeReader, reference, budget, cancellationToken)` | Use the caller's safe root-relative tree. Read `oci-layout` and bounded `index.json`; the latter is an entrypoint, not the Registry root. File may compose this directly. OCI never references File. |
| `IOciObjectReader` / `OciObjectResponse` | Distinct manifest and blob acquisition, fixed `NativeRegistryContext`, and transferred exact-stream ownership. Null means absent; other failures are explicit. The caller owns the reader. |
| `OciSnapshot.ReadAsync(FederationReadRequest)` | Registry/Group/Resource/Meta/Version metadata, complete collections, unique literal label selection, model, capabilities, and embedded documents. Only `DocumentView` is supported. |
| `OciReadResult` | `Target` retains requested identity; `SelectedXid` retains selected/resolved identity; `Context` retains the snapshot pin. Metadata is in `Value`, selected by `JsonPointer`. Document bytes are in `Document`. |
| `OciSnapshot.ReadExternalDocumentDescriptorAsync(target)` | Explicitly return an **unfetched** external descriptor with resolved Version and snapshot context. This is not successful byte retrieval. |
| `OciReadResult.ReadExternalContentAsync(content, budget, cancellationToken)` | Verify a caller-authorized stream against the captured `size` and `digest` pair, if supplied. The caller owns the stream. |
| `OciSnapshot.ValidateAsync()` | Exhaustive required-closure and semantic validation, separate from selective reads. Returns distinct object/index/manifest/config/document counts. |
| `IFederationReadSource` implemented by `OciSnapshot` | Adapt materialized Core views into shared complete collection/entity envelopes, and external Document modes into explicit unfetched `{"kind":"external","uri":"..."}` descriptors. Navigation is rebased into the returned envelope; raw configs are never exposed as API metadata. |
| `OciRepository.Parse` / `ParseProfile` | Validate the repository locator, explicit reference and advertisement parameters; build exact Distribution manifest/blob URIs. |
| `OciDistributionClient` | Origin-policy-controlled HTTPS reader and separately invoked `IOciPublisher`. Credentials come only from an explicit provider. |
| `OciSnapshotInput` / `OciSnapshotWriter.CreateAsync` | Capture immutable portable records and exact documents, construct a deterministic native graph, and validate it through the same reader before making it publishable. |
| `OciSnapshot.CreateCopyAsync` | Validate the selected closure and retain its original bytes without reserializing, regrouping shards or following external locators. Use the returned package after closing the source. |
| `OciSnapshotPackage` / `IOciPublisher` | Owned immutable objects and bottom-up publication; commit the selected reference last. `CreateLayoutEntryPoint` supplies a bounded single-root layout entrypoint for a safe File host. |

OCI checks for cancellation after opening a response and after each
stream read, including EOF. It does not accept bytes returned after
cancellation. Local layout bootstrap also checks after closing each
entrypoint, before interpreting the bytes.

### Local layout composition

```csharp
// The host supplies and owns a safe FileDocumentTreeReader or another exact tree.
IDocumentTreeReader tree = selectedTree;
await using var snapshot = await OciSnapshot.OpenLayoutAsync(
    tree, "release", new FederationReadBudget(), cancellationToken);

var result = await snapshot.ReadAsync(
    new FederationReadRequest(
        FederationOperation.Document, "/dirs/main/files/sample"),
    cancellationToken);

using var bytes = result.Document!.OpenRead();
// Each OpenRead() has an independent position and lifetime.
```

Layout names are only `oci-layout`, `index.json`, and
`blobs/sha256/<validated lowercase hex>`. IDs never become native paths.
Containment, symlink/reparse-point protection, stable-handle reads and observed
filesystem mutation belong to the supplied tree reader. No filesystem policy is
duplicated in OCI.

An omitted layout reference is a convenience for exactly one distinct eligible
advertised root. Native advertisements always require an explicit reference.
Duplicate tags are ambiguous even if their digests match. A direct digest may
select a stored root absent from the entrypoint. Other roots and unrelated blobs
do not enter the selected closure.

### HTTPS Distribution

```csharp
var repository = OciRepository.Parse("oci://registry.example.org/team/catalog");
var policy = new RegistryHttpConnectionPolicy(repository.Origin);
using var transport = new OciDistributionClient(repository, policy,
    new OciDistributionOptions
    {
        AuthorizationProvider = repositoryCredentials,
        RequestTimeout = TimeSpan.FromSeconds(30)
    });
await using var snapshot = await OciSnapshot.OpenAsync(
    transport, "release", cancellationToken: cancellationToken);
```

The owned-client constructor reuses `XRegistry.Client`'s DNS and
actual-connection policy. The alternative caller-owned `HttpClient` constructor
is an explicit transport trust seam: its handler must enforce that policy and
disable redirects, decompression, ambient credentials, cookies and proxies.
Supplying a policy object does not retrofit an arbitrary handler. Default
authorization/cookie/proxy-authorization/Host headers are rejected, including
ones added after construction.

Indexes and manifests use `/v2/<repository>/manifests/<reference-or-digest>`,
advertising both standard OCI media types. Configs, documents and placeholders
use `/v2/<repository>/blobs/<digest>`. Exact bytes, descriptor size and SHA-256
are verified before parsing or returning data. SHA-256 and SHA-512
`Docker-Content-Digest` evidence is checked independently; an absent header does
not replace or prevent computing the SHA-256 pin.

Tags are never re-resolved after selection. A missing pinned descendant cannot
trigger a retry at a newer root. Redirects are not followed and produce
`policy_denied`; Bearer token negotiation produces `unsupported_operation`.
In a local layout, a tag only matches descriptors with the OCI index media
type and xRegistry Registry artifact type. An unrelated artifact with
the same tag does not make the selection ambiguous.
Unqualified selection requires one distinct eligible root digest. If
multiple entries advertise that digest, their declared sizes must agree.
Provide repository-authorized credentials rather than relying on implicit token
realm acquisition. There is no plaintext fallback. Upload-session locations
must remain inside the explicitly authorized HTTPS repository before credentials
or data are sent.

## Native data semantics

The reader checks schema/media/artifact types, annotation versions and roles,
ordered two/three-control entity indexes, native descriptor edges, exact range
partitions, sorted full-XID keys, duplicate entries, node/edge agreement and
finite traversal. Required graph objects cannot use `urls`, `data`, `platform`
or `subject`. Unknown profile annotations and required kinds are not ignored.
Unknown non-profile string annotations, including empty keys/values permitted
by OCI's annotation map rules, are ignored as non-authoritative metadata.
That does not relax the version-1 `io.xregistry.oci.*` allow-list, duplicate-key
rejection, or any canonical routing rule.

Every index, including the layout entrypoint, is limited independently to **256
descriptors and 1,048,576 exact UTF-8 bytes**. Whitespace and final newlines
count. Shards may be smaller than these limits; collections are not capped at
256 entities. Selective reads validate only their consumed path and do not
download unrelated Version documents. Successful lookup is not a claim that
unvisited closure is valid.

The original `modelsource`, full `model`, and include-resolved
`resolvedmodelsource` result field are retained separately. The portable config
uses the profile's `modelresolved` spelling. The real `RegistryModel` compiler
interprets the captured resolved source, preserving `ximportresources` type
identity; no runtime model types or substitute model compiler are generated.
Original include URLs are provenance, not consumption instructions. Local
include and Resource import chains honor the read session's depth limit
as well as the model compiler's own limits. Declared empty and imported
collections are retained.

The frozen independent fixture's full model declares Meta `xref` as local
`xid`, whereas Core's general model declares `url`. Validation accepts that
specific native narrowing when comparing effective models, but does not rewrite
the captured full model. Alias type identity comes from the compiled original
import graph, never structural schema equality.

Metadata results are Core document views with actual response-local `#` JSON
Pointers. A standalone Meta read returns its owning Resource and Versions in
`Value`, with `JsonPointer == "/meta"`; `defaultversionurl` therefore names an
existing target in the returned document. Resource metadata is not a projection
of default Version attributes. Nested extension data named `self` is preserved.

Core validation's normalized, owned metadata is retained separately from exact
captured configs. Document views use UTC timestamps, completed-entity defaults,
and active conditional attributes from that shared validation result. Owning
Group `equals` constraints see the Group's normalized defaults as well.
Neither validation nor materialization rewrites content-addressed config bytes,
their original XID spelling, or the selected root.

Complete Version-set validation compares the normalized values of statically
defined `matchversions` attributes, including nested object attributes.
Timestamp equality compares instants without truncating fractional seconds;
`.120000000Z` and `.12Z` agree, while `.120000001Z` does not. Timestamp-looking
ordinary strings remain ordinal strings, and numeric matching uses Core's exact
`RegistryNumber` semantics. Core forbids `matchversions` inside conditional
branches, arrays, maps or wildcard definitions; OCI does not invent a second
conditional metadata engine.

Native storage/document-mode restrictions are checked again after defaults
are applied. A model default cannot introduce a forbidden navigation/document
field or an external locator on an embedded Version. Normalized document media
types are used consistently by native reads, external descriptors and producer
context checks; absent content type without a model default still has the
profile's existing `application/octet-stream` behavior.

Aliases retain source identity and unexpanded Meta `xref`, even when dangling
or targeting another alias. Alias Versions metadata and enumeration report
`unsupported_operation`/`cannot_doc_xref`. Document reads follow at most one
same-Registry, same-Resource-model-type hop; dangling and second-hop targets are
`not_found`. Label selection uses default-Version labels for Resources and
one-hop aliases, checks all necessary shards, and compares literal values
case-insensitively without wildcards or Unicode normalization.

For an API alias, a selective Document or label lookup checks the consumed target
Version's format against the referring API Group. When the target exists and is
not itself an alias, `ValidateAsync()` checks every target Version and their
case-insensitive format equality. An `api` Resource in another Group remains
subject to its model-declared rules.

`embedded` documents retain exact opaque bytes, domain content type, and
optional original `base`/`origin`. These URIs never become the OCI acquisition
context. Missing content type returns `application/octet-stream` without
rewriting metadata. A zero-byte document is present content, not an unused
layer. The OCI unused layer is exactly `{}` (two bytes), is itself verified in
full closure validation, and is never returned as domain content.
`metadata-only` agrees with `hasdocument: false` and cannot return a document.
`external` agrees with an absolute credential-free Core document URL and is
allowed only in a linked snapshot. Native `OciSnapshot.ReadAsync` document reads
return `unavailable` for external content; the explicit native descriptor method
retains `mode`, `url`, `contenttype` and any captured `base`, `size` and
`digest`. If the caller separately retrieves the bytes,
`ReadExternalContentAsync` reports `integrity_error` on a length or digest
mismatch. Without the pair it accepts bounded content of any length, including
zero, without asserting integrity. It never substitutes the retrieval URL for
the base used to resolve references inside the document.

Document-form names belong to the Document plane only when the Resource model
has `hasdocument: true`. On a metadata-only Resource, model-admitted attributes
named its singular, `<RESOURCE>base64` or `<RESOURCE>url` remain ordinary
metadata. Their declared types, defaults, nested values and captured nulls are
preserved; no base64 decoding, URL acquisition or external descriptor is inferred
from the spelling. Effective Core defaults still take precedence over a missing
or null value when the model defines a default. Actual document-capable
Versions retain the detached-field and external-locator restrictions.
This Core-aligned field-plane clarification is implemented; the OCI
prose/oracle successor to SPEC-005 is a separately verified capture from
Mapping's SPEC-014 correction.

The `IFederationReadSource` adapter deliberately returns
`FederationReadResult.FromExternalDocument` with the shared
`{"kind":"external","uri":"..."}` shape instead. It resolves and validates the
selected Version under the existing operation guard, preserves the resolved
XID and snapshot context, and does not fetch external bytes or the unused
placeholder. The adapter retains the optional `base` and paired `size` and
`digest` fields. API and OpenUSD readers check the `sha256:` digest against
authorized bytes. They reject a descriptor containing both `digest` and
Mapping's `sha256`. No storage-derived base is invented. This is mode dispatch,
not a catch/retry fallback for `Unavailable`; actual acquisition failures still
propagate unchanged.

An offline-complete snapshot contains every required internal object and every
declared embedded document. It does not recursively capture catalog
advertisements, original include URLs, descriptive links or domain dependencies.
No claim of publisher authenticity is inferred from a digest.

### Escaped Core XIDs and routing-key scope

XIDs are URI paths, while singular IDs and collection-map keys are decoded
Core identifiers. OCI now delegates component validation to
`RegistryId.ParseEscaped`: one strict decoding pass, the existing 384 encoded /
128 decoded component bounds, and no encoded separators, invalid Unicode or
decoded percent character. Original request `Target` is retained; returned
`SelectedXid` and metadata retain the selected stored entity's spelling.
Metadata map keys and response-local JSON Pointers use decoded IDs.

Containment, descriptor/config correspondence and model identity compare
decoded ordinal identity. Sibling uniqueness applies Core's case-insensitive
comparison to decoded IDs. **Stored index ordering, range
bounds, exact bytes and digest verification remain serialized-byte operations.**
Already stored objects are never rewritten to normalize an incoming selector.

New producer output canonicalizes known Core `entity.xid` and Meta `xref`
fields and routing keys: ASCII unreserved characters remain literal; other
allowed ID characters use uppercase percent escapes (`:` -> `%3A`, `@` ->
`%40`). Under the SPEC-005 unreleased-draft correction, this URI spelling is
required for internal graph identity annotations and finite range boundaries.
Portable config XIDs may retain URI-equivalent spellings. Arbitrary extension strings,
domain URLs, document base/origin and document bytes are not rewritten.

Selective lookup normalizes the selector once and follows exactly one interval
at each level. It does not enumerate the Registry or probe alternate spellings.
Consumed noncanonical graph annotations are `invalid_package`, not a cue to
retry another representation or rewrite an existing content-addressed object.

The original frozen draft specified bytewise ordering without a canonical URI
spelling. Arbitrarily partially escaped stored
keys can sort into intervals different from every normal selector spelling.
For example, `/items/%61%3Aone` sorts before the boundary `/items/a`, while its
URI-equivalent selectors `/items/a:one` and `/items/a%3Aone` sort after it.
SPEC-005 closes that implementability gap without changing serialized-byte
ordering or the 256-descriptor/1-MiB bounds. Earlier noncanonical draft layouts
require explicit migration or regeneration and new propagated digests; they
are not silently treated as conforming. Original baseline evidence is retained.
A selective result still validates only its consumed path, not every unvisited
object; full closure/conformance claims require `ValidateAsync`.

## Producer and publication

```csharp
// These are already coherently captured portable OCI records and exact bytes.
var input = new OciSnapshotInput(capturedRecords, capturedDocuments);
var package = await OciSnapshotWriter.CreateAsync(input,
    new OciWriteOptions(), cancellationToken);

// A separate, explicitly authorized producer operation, not a federation write.
await package.PublishAsync(publisher, "release",
    cancellationToken: cancellationToken);
```

Records follow the frozen `oci-record.schema.json`: one Registry config with
`snapshot`, `modelresolved`, and its model/source/capabilities metadata; separate
Group, Resource, Meta and Version configs; and Version `document.mode`. The
document map has exactly the embedded Version XIDs. Missing parents, Meta,
defaults, documents, extra document mappings, contradictory types/constraints,
aliases with Versions, and false offline-complete claims are rejected.

Use the constructor directly for a source snapshot held under a read lease.
For a mutable source with a never-reused generation covering every record,
configuration change and document, use `OciSnapshotInput.CaptureAsync`.
It reads the generation before and after the capture callback copies the
input. A missing or changed generation fails with `inconsistent_snapshot`
before the writer receives an input. Neither callback should publish data.
If the source offers neither guarantee, do not publish a complete snapshot.
The writer does not turn a Registry epoch or a sequence of mutable API reads
into snapshot isolation. Input collections are copied and their values are
immutable. Contradictory document context produces `inconsistent_snapshot`.
Producer capabilities must already describe the read-only view; mutation flags
are rejected rather than silently retained or rewritten.

For an uncaptured document, set the Version's URL field to the result of
`OciSnapshotInput.ResolveExternalLocator(reference, retrievalBase)`. Supply
the original retrieval base for relative references, not `document.base`
or the OCI repository URL. The writer still rejects relative config values.
Resolving the locator does not fetch it or grant permission to do so.

Producer validation resolves Group metadata before Version constraints, so
input enumeration order cannot hide a Group default or change `equals`
semantics. Construction still emits the captured portable configs, with only
the already specified canonical Core routing-field transformations.

The writer uses sorted property names, safe UTF-8 JSON escaping, normalized
exact number tokens, deterministic ordering, and deterministic range splitting.
It preserves array order and opaque document bytes. This reproducibility is a
producer choice, not a globally standardized semantic digest. Routing splits
before either configured/normative limit; an impossible entry, fixed entity
index or shard control fails with `limit_exceeded`.

Construction and publication share the reader's graph/record constraints.
After exhaustive validation, publication writes blobs using Distribution's
upload protocol, then child manifests/indexes by digest, then the root, and
finally the explicit tag/reference. No automatic publication retry occurs.
Failures can leave harmless unreferenced immutable objects. A lost response
after a mutation can have an unknown remote outcome; it is not proof of rollback.
Set `OciDistributionOptions.ReuseExistingBlobs` to check the destination
repository with HEAD before uploading each blob. The publisher skips upload
only when the response confirms the digest and supplies one valid, matching
`Content-Length`. Missing evidence or an
unsupported HEAD falls back to upload; contradictory evidence or policy
failure stops publication. To permit cross-repository mounts, set
`BlobMountSource` to a different repository on the same origin that the caller
is authorized to read. A `201` must confirm the digest; a `202` continues with
the returned, destination-scoped upload session. The client never infers a
mount source or follows a redirect.

For a local layout, the safe File host can stream `package.Objects` to their
digest-derived locations, write `oci-layout` version `1.0.0`, and atomically
publish `package.CreateLayoutEntryPoint(reference)` last. This helper creates a
single-root entrypoint; merging/preserving existing tags and safe durable
filesystem publication remain the File host's responsibility.

## Bounds, errors and lifetimes

A snapshot uses one cumulative `FederationReadBudget` across bootstrap,
subsequent reads and validation. Defaults are 16 MiB per object, 64 MiB total
input/result bounds, 4,096 requests/objects, 1,000,000 work units and depth 64.
Producer defaults allow 256 MiB cumulative work bytes, 32,768 requests/objects
and 4,000,000 work units. Callers may choose finite limits; format index limits
cannot be raised.

Retained normalized metadata has an additional aggregate bound using the same
`MaxTotalBytes` ceiling, separately from actual acquired/staged byte accounting.
This prevents repeated model defaults from expanding a small set of input
records into unbounded cached metadata. Work for normalized JSON values is
charged to the cumulative work budget. Exact input-byte counters are not
inflated by those semantic copies.

Bootstrap charges captured and interpreted model traversals and their comparison
to the same work budget. A model read charges each model and source copy before
encoding. If the work or result-size limit is exceeded, the read returns an error
without opening another object or returning partial metadata.

Exact objects are buffered only within these bounds, then returned as owned
read-only streams through `FederationDocument`/`OciSnapshotObject`. A result's
bytes and JSON survive source/session disposal. A session rejects concurrent
operations, callback reentry and disposal during an active operation. Disposal
clears caches but does not dispose caller-owned readers. Cancellation is
propagated; HTTP deadlines also cover body consumption.

Data/access failures use `FederationException.Code`: `not_found`, `ambiguous`,
`unsupported_binding`, `unsupported_version`, `unsupported_operation`,
`integrity_error`, `invalid_package`, `inconsistent_snapshot`, `limit_exceeded`,
`policy_denied` or `unavailable`. Invalid public constructor arguments and
session misuse retain ordinary .NET argument/disposal/operation exceptions.
Budget exhaustion never returns a truncated collection or an asserted unique
match.

## Evidence and current boundaries

To copy an existing snapshot, use `var copy = await snapshot.CreateCopyAsync(token)`
and `await copy.PublishAsync(destination, reference, cancellationToken: token)`.
Authorize the destination independently. Copying follows the selected root's
containment edges, not referrers, unrelated roots or the source layout index.
The destination can use a new tag without changing the root digest. The
managed Distribution fixture checks every uploaded byte and reopens the
copied layout: 99 objects for `offline` and 98 for `linked`, including
44 indexes, 25 typed configs and a zero-byte document in each.

On Windows x64, ORAS 1.4.0 copied the frozen `offline` layout using
`oras cp --from-oci-layout --to-oci-layout`. A separate ORAS 1.3.0 run
published the same layout to a disposable Distribution 3 registry over
loopback HTTP and copied it back by digest. The pinned Python validator
independently verified both layouts at root digest
`sha256:c937f902c54ca9c63e510bab3b4ec07ec3775ad338ac030ac93d916a736efba6`.
The original and returned inventories matched, and all 99 reachable objects
were byte-identical, including four Documents and the zero-byte Document blob.
The .NET File and OCI bindings validated the actual returned layout by digest
on .NET 8 and .NET 10. They rejected tag and unqualified selection because
the copied root descriptor did not advertise the xRegistry artifact type.
This tests the copier against one registry, not authenticated HTTPS or
arbitrary Distribution deployments.

The [isolated repository HTTPS fixture](git.md#repository-https-fixture)
also runs with `--project tests/XRegistry.Oci.Tests/XRegistry.Oci.Tests.csproj`.
The full OCI suite needs `python` on `PATH` for the independent oracles.
The owned client reads a manifest and blob with a repository-scoped grant.
The fixture rejects anonymous access, verifies that the client refuses an
untrusted certificate and checks that a redirect to another repository is
not followed. A separate authorized client reads a linked URL on the same
origin without sending the repository grant.

In a separate loopback test, the .NET writer built a snapshot from the frozen
records and documents and published it using `OciDistributionClient` over
certificate-pinned HTTPS to Distribution 3.1.2. The client reopened the tag
and verified the new root and its 91-object closure, including all four
Documents. This test used no repository credentials or cross-repository mounts.
With `ReuseExistingBlobs` enabled, a second publication to a new tag reused all
30 blobs, including the zero-byte blob, without starting an upload. Both
.NET 8 and .NET 10 reopened the new tag and verified the same 91-object closure.
A separate Basic-authenticated HTTPS run mounted all 30 blobs into another
repository and verified the same closure on both frameworks. When the mount
source did not contain the zero-byte blob, Distribution returned `202` and
the client completed the upload. An anonymous read was denied. This fixture
does not qualify repository-specific permission scopes or Bearer negotiation.

The earlier metadata-only field-plane suite passed **all 270 OCI tests on each
managed TFM**. Its cases cover ordinary object/string/URL-looking
values, nested and top-level nulls, missing/null default inputs, wrong types,
actual document-field rejection, complete closure and producer/read round
trips, typed timestamp/number matching, defaults and conditional
materialization, Group-default constraints, consistent document media,
post-normalization native rules, bounded expanded metadata, unknown non-profile
annotations, and explicit unsupported-view/root-absence outcomes. Independent
original/SPEC-005 producer oracles and existing graph/publication/credential
controls also run.

The current Windows Release suite passes 598 cases across .NET 8 and .NET 10.
These managed results do not qualify the current source for native execution,
Linux, ARM64 or feed consumption. NativeAOT and trimming analyzers remain enabled.

The explicit project is `tests\XRegistry.Oci.Tests\XRegistry.Oci.Tests.csproj`,
using CPM-pinned TUnit 1.74.0 and Microsoft.Testing.Platform. It links the
unchanged independently expected fixtures, and copies the frozen Python oracle
and Apache-2.0 license into test output only. Authored malformed graph fixtures
are independently re-addressed test data, not writer output used as its own
oracle. The seven actual packaged models are also exercised through native
snapshot construction and reads.

The complete corrected URI/producer suite passes **230 cases** in Windows x64
Native AOT executables on both TFMs, with zero IL warnings. Existing File
composition suites pass **75/75** on each target and in a Windows native
executable. Native executables run with an empty `DOTNET_ROOT_X64`; a managed
apphost control fails under the same setting.

The current package references
Client and Federation; the parent's Client dependency brings SharpZipLib 1.4.2
transitively. OCI does not use it for document wrapping or decompression.

| Normative surface | Public test evidence |
| --- | --- |
| Root selection and exact model bootstrap | `FrozenRootsPinExactBytesAndPreserveCapturedModel`, `DigestSelectsAnUnadvertisedRootAndUnqualifiedSelectionIsAmbiguous`, `LayoutSelectionRejectsDuplicateTagsEvenWhenDigestsMatch` |
| Pin stability, no newer-root repair | `MovingATagCannotChangeTheSelectedRootOrRepairMissingDescendants`, `WrongRouteAndMovedTagCannotRepairAMissingPinnedManifest` |
| Descriptor, media, artifact, annotation and JSON rules | `ProfileRulesRejectMalformedRootAndControlEdges`, `StrictJsonFailuresAreReportedAfterIndependentReaddressing`, `DistributionRejectsContradictoryTransportEvidence` |
| Exact 256/257 and byte bounds | `LayoutIndexDescriptorCountHasAnExactInclusiveLimit`, `CollectionIndexCountIncludesEveryDescriptorWithoutTruncating`, `RootIndexLimitCountsExactUtf8IncludingWhitespaceAndMultibyteText` |
| Sorted ranges, exact boundary, selective trace | `InvalidRangePartitionsAreNotAbsence`, `InvalidLeafKeysAndEmptyShardsCannotBecomeSuccessfulEnumeration`, `AnExactShardBoundarySelectsTheRightIntervalWithoutReadingTheLeftPayloads`, `FrozenVersionLookupReadsOnlyItsRoutingPathAndPayload` |
| Full required closure vs selective success | `FrozenClosureMatchesIndependentInventory`, `MissingUnvisitedPayloadFailsClosureNotSelectiveRead`, `AnOfflineCompleteClaimCannotHideAnExternalVersionInAnUnvisitedBranch` |
| Core views, model/source/imports/empties | `StandaloneMetaPointersResolveInsideReturnedDocument`, `RegistryViewPreservesImportedAndEmptyModelCollections`, `OriginalIncludesRemainProvenanceAndResolvedImportsNeverFetchNetworkModels`, `EveryPackagedModelProducesACompleteNativeSnapshotWithoutRuntimeModelGeneration` |
| Default, aliases and type identity | `FrozenDefaultUsesV1NotNewerV2AndImportedAliasesKeepSourceIdentity`, `AliasMetadataRemainsUnexpandedEvenWhenUnresolvable`, `StructurallyIdenticalResourceTypesDoNotAuthorizeLocalAliases` |
| Resource/Version constraints | `FullClosureRejectsContradictoryCoreRecordSemantics`, `ExhaustiveValidationEnforcesCrossVersionAndCoreIdentityConstraints`, `VersionReadsDischargeOwningGroupEqualsConstraints` |
| Exact opaque, binary, zero, metadata-only and external documents | `MetadataOnlyAndZeroByteDocumentsAreDistinct`, `OpaqueOciLookingDomainBytesAreNotParsedCompressedOrRewritten`, `ExplicitExternalDescriptorRetainsSnapshotAndResolvedIdentityWithoutAcquisition`, `EmbeddedBaseAndOriginAreNotSnapshotLocatorsAndOpaqueBytesRemainUnchanged` |
| Complete label selection | `CompleteLabelSelectionChecksLaterShardsAndDefaultLabels`, `ARequiredMissingShardCannotBeReportedAsAUniqueLabelMatch`, `LabelValuesAreLiteralCaseInsensitiveAndNeverUnicodeNormalized` |
| Shared federation/result context | `FederationSourceMaterializesCompleteEnvelopesRatherThanExposingStorageConfigs`, `ProducerResolutionSignalUsesTheActualFieldAndDoesNotCauseCatalogRetraversal` |
| Shared external Document descriptors, unchanged native APIs and no unavailable-error fallback | `FederationExternalDocumentsUseTheSharedDescriptorWithoutChangingNativeReads`, `FederationAcquisitionUnavailableIsNotRetriedAsAnExternalDescriptor` |
| Escaped selectors, stored spelling, decoded IDs and local pointers | `EscapedSelectorRetainsRequestSpellingAndSelectsTheFrozenIdentity`, `LiteralAndEscapedSelectorsResolveTheSameStoredColonAndAtIdentity`, `MetadataUsesDecodedIdsAndLocalPointersButPreservesStoredXidSpelling`, `FederationEnvelopeRetainsStoredCollectionIdentityAndDecodedNavigation` |
| Strict one-pass URI syntax, exact component bounds and identity collisions | `EscapedSelectorsRejectSeparatorsDoubleDecodingAndInvalidEncoding`, `MalformedStoredUriKeysFailBeforeAcquiringAnyCollectionMember`, `EncodedSelectorsKeepCoreDecodedAndEncodedComponentBounds`, `EscapedSelectorIdentityRemainsCaseSensitive`, `FullValidationRejectsSiblingUriAliasesEvenWhenTheirDescriptorsShareADigest` |
| Canonical producer keys and bounded cross-shard selection | `ProducerCanonicalizesCoreXidsButNotDocumentBytesUrlsOrExtensionStrings`, `EquivalentInputXidSpellingsProduceTheSameCanonicalGraph`, `CanonicalUriKeysKeepBytewiseShardOrderingAndBoundedAliasLookup`, `NoncanonicalRoutingKeysAndBoundsAreRejectedWithoutRewritingPinnedObjects`, `LegacyNoncanonicalShardKeysRequireExplicitMigration` |
| Budgets, cancellation, concurrency and ownership | `BootstrapBudgetsHaveInclusiveExactLimits`, `CapturedModelBootstrapHonorsInclusiveSharedWorkLimits`, `ModelReadsChargeCopiedValuesAndHonorInclusiveWorkLimits`, `ModelReadsHonorInclusiveResultSizeAndCancellation`, `WorkDepthAndResultExhaustionNeverReturnPartialSuccess`, `CancellationReentryAndDisposalKeepOwnershipAndAllowLaterSequentialReads`, `ConcurrentReadAndDisposalAreRejectedUntilTheOwningReadCompletes`, `ResponseBodyDeadlinesAndCallerCancellationDisposeTheOwnedStream` |
| HTTPS routes, credentials and token/redirect denial | `DistributionUsesManifestAndBlobRoutesAndPinsTagOnce`, `UnauthorizedRedirectAndTokenFlowNeverForwardCredentials`, `AmbientCredentialsAddedAfterConstructionAreNotSent` |
| Deterministic coherent producer, 999 entities and byte-driven splits | `EquivalentInputsProduceIdenticalRootsAndInputOwnershipPreventsTornCaptures`, `WriterPartitionsLargeCollectionsWithoutA256EntityCap`, `WriterSplitsByExactBytesBelowTheDescriptorLimitAndRejectsImpossibleEntries`, `WriterSplitsImmediatelyBeforeTheIndependentExactEncodedIndexBoundary` |
| Independent writer validation and publication | `IndependentPythonOracleAcceptsProducedLayouts`, `PublisherCommitsReferenceOnlyAfterEveryBlobAndChildManifest`, `DistributionPublishesOrdinaryBlobsAndNestedManifestsBeforeTheSelectedTag`, `UploadSessionDestinationsRequireIndependentRepositoryScopedAuthorization` |

Commands, from the repository root:

```powershell
dotnet test --project tests\XRegistry.Oci.Tests\XRegistry.Oci.Tests.csproj -c Release -f net8.0 --no-ansi --results-directory tests\XRegistry.Oci.Tests\TestResults\net8
dotnet test --project tests\XRegistry.Oci.Tests\XRegistry.Oci.Tests.csproj -c Release -f net10.0 --no-ansi --results-directory tests\XRegistry.Oci.Tests\TestResults\net10

$env:VSInstallerPath = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
$env:PATH = "$env:VSInstallerPath;$env:PATH"
dotnet publish tests\XRegistry.Oci.Tests\XRegistry.Oci.Tests.csproj -c Release -f net10.0 -r win-x64 -p:PublishAot=true -o tests\XRegistry.Oci.Tests\bin\native\win-x64
& .\tests\XRegistry.Oci.Tests\bin\native\win-x64\XRegistry.Oci.Tests.exe --no-ansi --results-directory tests\XRegistry.Oci.Tests\TestResults\native-win-x64
```

Windows native discovery needs the Installer directory on this process's PATH
so Visual Studio's internal `vswhere.exe` invocation resolves. Setting an
MSBuild property alone does not change that process PATH; no manual
`vcvarsall` setup or system-wide environment edit is required.

**Intentionally unsupported or host-owned:** token negotiation and redirects;
external-content acquisition; relative URI-target validation requiring separately
authorized context (absolute URI/URL values are exempt from Core `target`);
source coherence acquisition before producer input;
signatures/referrers and arbitrary domain dependency capture; local filesystem
durability/entrypoint merging; HTTP facades and write-through federation. These
are not advertised as native resolver capabilities.

**Qualification boundaries:** the Windows native executables are exercised,
not merely published. They do not establish current-source Linux/ARM64
execution or live remote-registry interoperability. Arbitrary
noncanonical legacy graph annotations now require explicit migration.
The 185-case Linux receipt remains source-specific evidence for its recorded
revision. Test HTTP handlers execute exact Distribution protocol flows without
remote mutation. Outstanding platform and remote evidence is tracked in the
[roadmap](roadmap.md#native-platforms-and-package-consumers).

The frozen Python oracle continues to qualify original fixtures. The reviewed
SPEC-005 successor also checks canonical graph annotations, decoded config
identity and exact-byte bounds. All 394 affected independent mapping/OCI
regressions pass with the corrected literal graph keys and unchanged
Document bytes. DirectoryMapping/File/Git tests directly exercise
escaped entity, collection, alias and Document selection through the shared
interpreter.

`IndependentCorrectedPythonOracleResolvesEscapedProducedDocument` now runs the
retained SPEC-005 Python successor against sharded .NET producer output from
both literal and escaped input identities. It checks full graph acceptance,
the unchanged snapshot pin and requested selector, canonical resolved identity,
and exact Document bytes. The original oracle runs separately; its files are not
replaced. All 22 writer-test executions pass across net8.0 and net10.0,
including these four executions.

### Frozen provenance

The approved baseline manifest is
`1ac85c1403324e1ea5bf2d50fe5d5d567aa2c5cc272e27eb3645c6679ddc6bdb`.
`eng\specification\corrections.json` records explicit successor artifacts; the
following hashes describe the immutable original baseline, not SPEC-005.

| Artifact | SHA-256 |
| --- | --- |
| OCI normative working draft | `3baa6cf9820d0aff7630e23cd6fa52090dda248906854ee9256016b19880a26f` |
| Independent `expected.json` | `b768b0e5ec7402dfd5ad3bbea4a408badfa63075c07749b81f9f3b0608b4eaf4` |
| Frozen `tools\oci_examples.py` | `f65861e11332b8a61441ee247a33d3cd3193820bfe875da9624af63e04110d00` |
| Frozen `tools\federation_examples.py` | `a489c9e7b755a5e1b9e86b0d9328262edb9579e513dbe64a09039403338286aa` |
| OCI graph schema | `40ba8201e1d5bfd323281b9959c08012deb9f266ac52ee8a5fde4a91fe016b73` |
| OCI record schema | `bddb245dca0f8592b7895654dbb159803078bd76d40259f68d4833682afc212b` |

The offline fixture root is
`sha256:c937f902c54ca9c63e510bab3b4ec07ec3775ad338ac030ac93d916a736efba6`
(99 objects); the linked root is
`sha256:dff871378d2678ee851fb7d97bae5a6b69b05c3d668f224a2f97127e8e8dee88`
(98 objects). Each has 44 indexes, 25 manifests and 25 configs. Their independently
expected bytes, not values regenerated by the .NET writer, anchor the reader
tests.
