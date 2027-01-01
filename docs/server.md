# Server engine and HTTP adapter

For a minimal application composition, start with
[Integrate xRegistry into ASP.NET Core](aspnetcore-integration.md).

This is a working, bounded core integration, not a claim that the entire frozen
specification/working-draft plan is complete. Both libraries target net8.0 and
net10.0 with the repository's strict trimming/NativeAOT analyzers.

The explicitly OpenUSD-compatible model has bounded atomic publication
checks for authoritative identity, verbatim names, current roots, declared
dependencies, local digests and plugin declarations. Opaque artifacts bypass
format collaborators without fabricated validation flags. One-hop borrowed
roots are checked in both mutation directions, with private referring Groups
kept out of reverse-error details. See [OpenUSD current boundaries](openusd.md);
collision-only identifiers and native USD format
validation are not claimed complete.

Catalog publication rules are shared with Federation and selected by explicit
Resource compatibility identity. The FileServer `registry` and `all` choices
use trusted server presets that add that declaration to detached model sources;
ordinary compilation, original packaged bytes, custom `ModelFile` input and
persisted custom models remain unchanged. See [catalog publication](catalog.md).

The Descriptor preset checks inline `opcuawriter` metadata without contacting
an OPC UA server. It validates typed Publisher IDs, writer IDs and names, and
metadata version ranges. Verifying that a writer ID and name identify the
same configured DataSetWriter requires native configuration or message evidence.
Consumers can use `RegistryDomainRules.ValidateDescriptorBundle` to check a
bundle's embedded representations and selected WoT affordances. Check the
HTTP status, response media type, authorization, and freshness separately.
`DescriptorBundleAcquirer.AcquireMetadataAsync` reads ordinary metadata from
the supplied Registry URL. It validates the status, media type, and portable
shape without fetching linked entries. Pass the expected Version XID to
reject a Resource alias that has moved to another default.
Descriptor identities must use the model's `descriptorgroups` and
`descriptors` collections. Group and Resource IDs do not choose an entry
profile.
For direct same-Registry retrieval, `DescriptorBundleAcquirer.AcquireAdvertisedAsync`
checks the status, media type, exact Version, and selected entry metadata.
If the bundle includes `bundleurl`, it must identify the retrieved bundle. The client
uses the configured Registry client's authorization and does not follow redirects
or retry against the current default.
Set `DescriptorBundleDocument.PreserveExactBytes` in the authorized
reader to bundle JSON as Base64 when exact source bytes matter, such as
for projection provenance. JSON and WoT selectors are still validated,
and the larger encoded representation counts against the bundle limit.
`AcquireNegotiatedAsync` instead requests the bundle media type at the
unchanged Descriptor URL. It rejects ordinary JSON or a different Version
without retrying.
All three acquisition methods require a complete HTTP 200 without
`Content-Range` and one unambiguous `Content-Type` for the expected
representation, with UTF-8 if a charset is declared.
Linked documents in a bundle also require a concrete media type with no
repeated parameters. A document interpreted as JSON must be UTF-8 even when
embedded as Base64 or supplied as a linked WoT document with an alternate
media type. The server and consumer check the same rule.
Their `IfMatchAsync` variants take a strong ETag from the same bundle
representation, not the ordinary metadata tag. A failed precondition or
a `200` with a missing or different strong tag returns no bundle.
The `WithEvidenceAsync` variants return the verified bundle, its exact
request URI, and its strong ETag if one was supplied. They do not promote
a weak or malformed validator to a reusable tag.
Descriptor correlation callbacks must also supply unambiguous UTF-8
`application/json` for ordinary Descriptor metadata and direct bundles.
The server checks media-range parameters even when they appear after `q` in
`Accept`. If none of the requested ranges match, it returns `406`.
Ordinary Descriptor Resource reads, including HEAD and conditional
responses, use `Cache-Control: private, no-store`: the Resource URL can
select a different default Version on the next request. Bundles also use
`no-store` because the server does not establish combined freshness for
the linked documents.
`RegistryDomainRules.SelectDescriptorThingModel` matches decoded WoT event
types exactly against ordinary Descriptor metadata. It requires either a
match on the named entry or one unambiguous Thing Model match. It does not
retrieve the model or validate the event payload.
`DescriptorBundleAcquirer.ReadBundledThingModel` reads that entry from a
bundle that matches the selected Version and entry metadata. It returns the
linked representation and uses `baseurl` when present, otherwise the entry
URL. Base64 preserves source bytes; embedded JSON supplies a JSON value,
not proof of the original bytes. This API does not fetch links, expand
JSON-LD, or validate event payloads.
`AcquireThingModelAsync` can instead pass the selected entry's exact URL to
an explicit reader when no bundle is supplied. Both paths return the
selected model declaration when the entry supplies an affordance selector.
`RegistryDomainRules.SelectDescriptorWotPayloadSchema` gives an event's
`dataschema` priority. Otherwise it selects the exact named or sole schema
entry and rejects ambiguity or a missing required schema. It validates
Descriptor selector syntax but does not read the selected schema or verify
linked affordance targets.
`DescriptorBundleAcquirer.ReadBundledWotPayloadSchema` checks the matching
bundle and reads a selected embedded schema, preserving its effective base.
An event `dataschema` remains external even when a bundle entry has the same
URL. Linked affordance checks still apply; neither schema nor payload
semantics are validated here.
Direct and negotiated bundle acquisition apply the caller's JSON byte limit
during response reading, before parsing the bundle.
`AcquireWotPayloadSchemaAsync` uses the embedded schema when selected.
Otherwise it passes the exact authored reference once to a caller-supplied
reader. The reader controls authorization, redirects, and fragment handling;
an unavailable schema does not trigger fallback.
For external schemas, the reader's explicit base takes precedence over its
effective retrieval origin. Otherwise the selector's document URI is used
without its fragment, preserving the original URI spelling. External Thing
Models and OpenUSD assets use the same base precedence.
Descriptor HTTP URLs and linked bundle retrieval URLs must not contain user
information. Supply credentials through the reader's authorization policy.
`ValidateBundledWotPayloadAsync` checks the matching bundle and linked
affordances before passing the one required schema and exact payload bytes
to a publication-profile validator. It does not infer a wire schema from the
Thing Model or retry with another schema.
`RegistryDomainRules.ResolveDescriptorOpcUaWriterIdentity` reconciles decoded
source and native identifiers with one exact `opcuawriter` entry. Publisher
types and writer names must agree exactly. If a writer name is present, the
caller must confirm its uniqueness and any writer ID pairing from Publisher
configuration. The helper does not decode Part 14 messages.
`ReadDescriptorOpcUaJsonNetworkIdentity` reads the identity headers of a
Part 14 JSON NetworkMessage containing one DataSetMessage. It requires the
configured native PublisherId type when the envelope provides its string
value; it does not guess the type or validate other envelope fields.
`ResolveDescriptorOpcUaDataSetMetadata` compares event and Descriptor
versions independently across the full `UInt32` range and compares DataSet
names exactly against supplied native metadata or configuration.
`ValidateDescriptorOpcUaPublicationMetadata` rejects shared version fields in
the event context or selected writer entry when a payload schema is selected.
Native version fields inside the payload are unaffected.
`ResolveDescriptorOpcUaWotMessageContext` checks the combined profile's native
message type and `opcuasequence` against any retained DataSetMessage fields.
The native counter does not establish CloudEvents Sequence semantics.
`ResolveDescriptorOpcUaWotJsonNetworkContext` reads those fields from the
sole DataSetMessage in a retained JSON NetworkMessage. It does not use
the outer message type or fields inside `Payload`.
`ResolveDescriptorOpcUaWotJsonBinding` combines Thing Model and schema
selection with writer reconciliation and native message context checks
against the same already selected Processing Descriptor.
`ValidateBundledOpcUaWotJsonPayloadAsync` verifies that bundle and passes
the same complete NetworkMessage used for header checks to the configured
payload validator. A missing schema or conflicting header stops validation
without trying another schema.
`DescriptorOpenUsdAssociations.Resolve` selects one exact `usdasset` entry
and checks its anchor and field targets against a caller-supplied composed
stage. Explicit targets take precedence over by-name matches. An unresolved
explicit target is reported separately; an omitted payload field is skipped.
The portable path check rejects invalid ASCII prim segments before probing
the stage. The stage remains responsible for Unicode identifier resolution.
The helper does not retrieve assets, compose stages, or write USD values.
`DescriptorBundleAcquirer.AcquireOpenUsdAssetAsync` reads the root asset from
the matching Descriptor bundle or an explicitly authorized reader. It
preserves source bytes and the effective base URL for dependency resolution;
the root bytes alone do not establish that the stage can be composed.
`DescriptorOpenUsdAssociations.ResolveAsync` passes that exact asset to a
caller-supplied stage composer, checks prims in the resulting stage, and
disposes it on success or failure. Dependency authorization and OpenUSD
composition remain the composer's responsibility.
For captured Asset Containers, `OpenUsdDeclaredClosure.Plan` walks the
declared `dependson` graph from the root and returns the reachable exact
Versions. The traversal depth limit applies to the shortest declared path
from the root to each artifact. When the Group omits `rootlayer`, pass `null` to select the sole
captured `RootLayer`. A supplied identifier must name that same layer.
An unlisted package member resolves to its captured package.
The planner and Registry reject malformed selectors before acquisition or
publication, respectively. Acquisition verifies that the named member exists.
The captured inventory rejects Resource IDs that collide under Core's
case-insensitive sibling uniqueness rule. `assetidentifier` matching remains
case-sensitive. Artifact roles must match the OpenUSD `assetkind` vocabulary
exactly, including `SubLayer`.
An exact Registry Version XID cannot replace the authored `assetidentifier`
in that inventory. Version XIDs select which bytes to acquire, not which
authored asset those bytes represent.
`OpenUsdDeclaredClosure.AcquireFromSelectionsAsync` also accepts Resource
XIDs. It pins the default Version named by captured Meta and reads that
exact Version under the same source context. A missing default stops
acquisition. On a mutable source, final metadata reads check that each
acquired Version and each selected default still agree with the original
observations. If previously observed metadata disappears or becomes
unavailable, the reader reports an inconsistent snapshot. An authorization
denial remains a denial. The checks do not establish an atomic snapshot,
and the reader never selects a replacement Version.
When the source is an opened Publication, the reader rechecks retained access
to every acquired artifact before returning the closure.
Cancellation stops waiting for an asynchronous source read or external
reader. A late response cannot complete a canceled closure.
For delegated Documents, the captured Resource type's singular name
determines the Core URL attribute. The external reader receives the captured
reference only when it matches that attribute. If the read source supplies
local bytes instead of the declared external reference, acquisition rejects
the inconsistent capture even when the bytes match the digest. It also
rejects a mismatched or undeclared external reference without a resolver.
A relative reference still requires a captured base, and an external
descriptor must provide size and SHA-256 together or omit both.
A captured size larger than the remaining closure result budget rejects
before external retrieval.
An artifact's supplied base and origin must be absolute URIs without
embedded credentials. Delegated acquisition preserves the returned document
base when supplied and uses the effective retrieval origin otherwise.
Malformed digest metadata rejects before Document reads. If retrieved bytes
do not match the declared digest, acquisition returns an integrity error
without returning a partial closure.
When the caller supplies artifact bytes directly, resolution and package
member extraction check the artifact's declared role and verify any digest
before returning bytes.
The `USDZ/1.0` Document format identifies a package independently of its
composition role; when no format is declared, the `Package` role identifies it.
Missing dependencies and identifiers empty after normalization block the plan.
The plan retains its own copy of each reachable artifact's authored
dependency list.
`OpenUsdDeclaredClosure.AcquireAsync`
reads those exact Versions and checks any declared digest. The result byte
limit covers the sum of retained artifact lengths, not just each artifact.
Cancellation stops waiting for an outstanding artifact read and prevents
further acquisition. The reader remains responsible for stopping its work.
Before returning
the closure, it checks each acquired package's layout and verifies that each
package-backed dependency can be read by its exact member name. Selectors
that share an outer or nested archive use the same inventory pass and
intermediate member bytes. The entire inventory must fit the remaining
object budget before individual entries are checked. Before reading member payloads at each archive
level, the closure checks that every requested entry exists and that their
combined sizes fit the remaining byte budget after accounting for unread
siblings at outer levels. It verifies each final member's
CRC-32 in fixed-size chunks without retaining its bytes. A missing digest does
not establish integrity.
Neither acquisition method discovers authored arcs. Use
`OpenUsdDeclaredClosure.PrepareCompositionAsync` with a non-fetching
inspector to check [authored references](openusd.md) before opening a stage.
The opt-in `NativeOpenUsdCompositionResolvesAPrimFromAnAcquiredLayer` test
uses `XREGISTRY_TEST_OPENUSD_PYTHON`, a Python executable with the `pxr` module,
to compose an acquired sublayer or USDZ member reference with native OpenUSD.
The test composer stages only the fixture files; the library does not provide
a native resolver.
`OpenUsdPackageMembers.ReadAsync` reads one exact entry from acquired
package bytes without writing files or resolving a URL. It rejects compressed
or encrypted entries and unsupported file extensions. Each file's data must
start on a 64-byte boundary. It rejects duplicate exact names anywhere in the
archive, checks the selected entry's CRC-32, and applies byte and object limits.
It checks cancellation between chunks while reading and checksumming the
selected member.
The cumulative byte limit includes the supplied outer archive, each extracted
intermediate archive, and the requested member.
Nested selectors such as
`outer.usdz[inner.usdz[scene.usda]]` follow exact member names, with each
intermediate package checked under the same budget. The reader does not
validate the embedded content against its named format or compose a stage.
`OpenUsdDeclaredClosure.ResolveAssetAsync` resolves from acquired bytes
only. For a member selector it checks the acquired outer package first.
Only confirmed absence of that package allows a separately published
member to supply the bytes. A bad package or missing entry is not absence.
Before publishing both forms, call `OpenUsdPackageMembers.VerifyPublicationAsync`
with the exact package and member Versions. It checks each document's own
digest and compares the member bytes with the extracted entry. It does
not fetch delegated bytes or automatically inspect every stored package.
Asset and member lookup reject invalid identifiers or identifiers over the
UTF-8 byte limit before charging any payload bytes.
`AcquireFromSourceAsync` reads the dependency and digest metadata from
the supplied exact Versions and checks that every document comes from
the same retained source context. A delegated document requires an explicit
reader. The reference must match the captured Version URL, and any captured
size and digest must match the returned bytes.
`DescriptorOpenUsdAssociations.ResolveFromContainerAsync` hands the checked
closure to the stage composer only when the Descriptor root agrees with the
captured root bytes and any retained base URL.
For a Publication-backed container, it rechecks retained access after
composition and again before returning the prim associations. A returned
stage is disposed even when a policy recheck rejects the result.
Set `DescriptorOpenUsdContainer.Selections` to Resource or exact Version XIDs.
A Resource selection pins its captured default before composition begins.
Both root-only and container composition apply the per-object and cumulative
byte limits to the acquired Descriptor root before invoking the composer.
An external root read also spends one request from the shared budget.
A root embedded in the supplied bundle does not require a request; its
decoded byte length is budgeted before allocating the decoded payload.
Prim association uses the same Descriptor entry selected before acquisition.
The result byte limit includes the selected entry, asset URL, anchor path,
and the field pointer and prim path of each association, including unresolved
explicit mappings.
Descriptor metadata and supplied bundle validation count toward the shared
work limit before retrieval or composition.
Explicit field pointers use the same depth and work limits when traversing
the event payload, including array entries.
`ParseDescriptorOpcUaSourceQuery` decodes recognized CloudEvents query values
once, with strict UTF-8 and no form-query conversion. Other parameters are
left uninterpreted. `EncodeDescriptorOpcUaSourceQuery` emits only the supplied
fields, using uppercase percent escapes rather than form-query encoding.
`RegistryDomainRules.DeriveDescriptorWotEventType` derives a type from an
explicitly chosen HTTPS Thing Model identifier, model affordance, and
revision. Publishers still choose the mapping, assign revisions, and detect
collisions; if derivation fails, they must configure the complete type.

## Public entry points and ownership

```csharp
var engine = new RegistryEngine(
    new RegistryEngineOptions
    {
        RegistryId = "registry",
        PublicRoot = new Uri("https://registry.example/catalog"),
        Model = RegistryModel.Compile(modelSource),
        AllowAnonymousReads = false
    },
    persistence,
    authorizationPolicy);

app.MapXRegistry(engine, new RegistryHttpOptions { MountPath = "/catalog" });
```

The host must supply `IRegistryAuthorizationPolicy`; there is no default allow
policy, header-based impersonation, development bypass, or automatic outbound
fetcher. Configure authentication middleware before the endpoint. The default
caller is `HttpContext.User`; an optional `CallerMapper` is trusted host code.
Anonymous reads require both `AllowAnonymousReads` and policy approval. Writes
always require an authenticated principal and policy approval, regardless of
the anonymous-read setting.

`IRegistryEngine.ExecuteAsync(RegistryOperation, RegistryOperationContext,
CancellationToken)` is the transport-independent boundary. `RegistryOperation`
has `Action` and `Path`, optional owned `Metadata` or raw `MetadataHeaders`,
an optional caller-owned `Document` and its `ContentType`, ordered repeatable
`Parameters` and an optional `ExpectedModelRevision`. `RegistryAction` covers
Read, Head, Options, Replace, Patch, Post and Delete. A non-null Document
stream denotes a present body even when it contains zero bytes. The engine
consumes but never disposes it.

`RegistryOperationContext(ClaimsPrincipal)` optionally accepts
`PrepareResponseAsync(RegistryResult, CancellationToken)`. This hook must
prepare, not transmit, the response. The HTTP adapter uses it to validate and
buffer the actual status/headers/body before persistence preparation. Failure
does not publish. `DescribeAsync(action, path, context, ct)` supplies the HTTP
adapter's model-aware header shape and revision pin before it reads the body.

`RegistryResult` owns immutable `RegistryJson` and optional bounded
`RegistryDocument` bytes; neither borrows a request, snapshot, or disposable
JSON document. `RegistryDocument.OpenRead()` returns a caller-owned read-only
stream. The result reports Kind, Path, IsDocument, ContentType, Location,
ContentLocation, AllowedActions, ResourceDefinition and CorrelationId. The
engine and adapter do not own the injected persistence, clock, or policy
services.

## Composition handoff: exact endpoint and security contracts

The host composition entry points are:

```csharp
// XRegistry.Server
public RegistryEngine(RegistryEngineOptions options,
    IRegistryPersistence persistence, IRegistryAuthorizationPolicy authorization);

public ValueTask<RegistryResult> ExecuteAsync(RegistryOperation operation,
    RegistryOperationContext context, CancellationToken cancellationToken = default);

// XRegistry.AspNetCore.RegistryEndpointRouteBuilderExtensions
public static IEndpointConventionBuilder MapXRegistry(
    this IEndpointRouteBuilder endpoints, RegistryEngine engine,
    RegistryHttpOptions? options = null);

public static IEndpointConventionBuilder MapXRegistry(
    this IEndpointRouteBuilder endpoints, IRegistryHostBackend backend,
    RegistryHttpOptions? options = null);
```

`RegistryEngine` implements `IRegistryHostBackend`, which extends
`IRegistryEngine` with the trusted root, finite host limits, canonical path
resolution, pre-body route description and request authorization needed by the
HTTP adapter. `MapXRegistry` retains the concrete-engine overload and also
accepts this backend contract. A custom backend owns its authorization,
model-aware descriptions, operation semantics and publication guarantees; it
must authorize before consuming request bodies, execute each operation once,
and invoke `PrepareResponseAsync` before publishing a mutation. Implementing
the interface does not adapt another store automatically or confer the
engine's persistence atomicity. The HTTP adapter owns bounded transport
parsing and representation encoding only.

For an unimplemented optional HTTP path, authorize the request and throw
`RegistryException` with `api_not_found` from `DescribeAsync`. The adapter
returns 404 before decoding the body. For an implemented path, list the
supported methods in `AllowedActions`: a method outside that set returns
405 `action_not_supported`. Disabled data on an implemented path instead
uses `not_available`.

A custom backend that accepts Document-form writes implements
`IDocumentMetadataRegistryHostBackend`. The HTTP adapter passes the supplied
`xRegistry-` fields in `RegistryOperation.MetadataHeaders`. The collection can
be empty and can include `Content-Type` when that header selects a conditional
model branch. `RegistryOperation.ContentType` carries the HTTP content type
separately. An absent Content-Type removes the submitted value, and completion
can then apply an effective default. The backend must authorize the target,
decode the fields using the model and effective state of the same mutation
snapshot, and apply them before response preparation or publication. Retained
values provide context but are not client-submitted metadata. An independent
preliminary read cannot establish this boundary. The adapter relies on the
interface contract and cannot verify that a custom backend honors it.

Without this interface, the adapter rejects Document-form PUT and POST before
executing the backend and omits Document-form write methods from `Allow` and
`Access-Control-Allow-Methods`. PATCH on a Document route requires a view suffix
regardless of the backend. Reads and metadata-body routes remain available
according to the backend's route description.

`MapXRegistry` maps an explicit RequestDelegate; it does not start Kestrel or
own host, authentication, persistence, or shutdown. The FileServer host
supplies those lifetimes. Federation selection, origin retention and
bridge-specific read/write composition remain in the parent's bridge layer;
this module has no Federation project dependency.

```csharp
public interface IRegistryHostBackend : IRegistryEngine
{
    Uri PublicRoot { get; }
    RegistryLimits Limits { get; }
    ValueTask AuthorizeRequestAsync(RegistryAction action, RegistryPath path,
        RegistryOperationContext context, CancellationToken cancellationToken = default);
    ValueTask<RegistryPath> ResolvePathAsync(RegistryAction action, string escapedPath,
        RegistryOperationContext context, CancellationToken cancellationToken = default);
    ValueTask<RegistryRouteDescription> DescribeAsync(RegistryAction action, RegistryPath path,
        RegistryOperationContext context, IReadOnlyList<KeyValuePair<string, string?>> parameters,
        CancellationToken cancellationToken = default);
}

public interface IDocumentMetadataRegistryHostBackend : IRegistryHostBackend
{
}

app.MapXRegistry(applicationOwnedBackend);
```

Applications that select a caller-bound upstream/session for each HTTP request
can set `RegistryHttpOptions.RequestScopeFactory`. It is asynchronous and creates
one `IRegistryRequestScope` before path resolution; the host passes that same
scope and its `Caller` through route description, request authorization,
response preflight and execution. The scope is disposed after response
preparation, including requests rejected before execution. Configure
`RequestScopeFactory` instead of `CallerMapper` when the scope owns caller
selection; configuring both is rejected. A prepared operation must retain any
resources it still uses until commit/abort, and scope disposal should itself
bound any late cleanup it observes.

```csharp
public interface IRegistryRequestScope : IAsyncDisposable
{
    ClaimsPrincipal Caller { get; }
}
```

`RegistryEngineOptions` requires RegistryId, PublicRoot and Model.
For a federated Registry, declare `registryuri` as a read-only `uriabsolute`
root attribute and provision its fragment-free value in `InitialMetadata`.
Keep that configuration stable before the first commit. Persisted root
metadata takes precedence on restart. Ordinary writes cannot assign, remove
or change the identity, and model replacement cannot assign it through a
default or erase its declaration. Compare the exact string, not normalized
URLs. The operator must retain an assignment register outside the Registry
and permanently retire each identity after deletion. A new store cannot
detect assignments made by a different deployment.

`AllowAnonymousReads` and `AllowCapabilityUpdates` default to false. Optional hooks are ResourceValidator,
DocumentReferencePolicy and ObligationValidator; clock, limits, model compilation
and discovery configuration are also explicit. Model updates pass the request
cancellation and validation deadline into compilation. An in-progress
synchronous include resolver must enforce its own I/O deadline.
`RegistryHttpOptions` contains
MountPath (default empty), CallerMapper (default null, meaning HttpContext.User),
RequestScopeFactory, AuthenticationChallenge, MaxErrorBytes (32768), and
RequestTimeout (30 seconds).
MountPath is local routing; PublicRoot alone controls advertised URLs.

```csharp
public interface IRegistryAuthorizationPolicy
{
    ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access,
        RegistryPath path, CancellationToken cancellationToken = default);
}
```

`RegistryAccess` values are Read, Create, Update, Delete, UpdateModel,
UpdateCapabilities, ReadEvents and AcknowledgeEvents. A false policy result
becomes `forbidden`; missing required authentication becomes `unauthorized`.
Authentication middleware must run before the endpoint. CallerMapper must return
a trusted principal, never a principal inferred from arbitrary client headers.

The initial create/update request gate uses Update on its requested route;
deletion uses Delete; `/modelsource` uses UpdateModel; `/capabilities` uses
UpdateCapabilities. The engine then checks Create/Update/Delete for each
affected entity, including implicit parents, parent membership-counter updates,
Meta, ancestry repair, pruning and cascades. A policy must permit both the
request gate and those effects. In particular, creating a Group can require
Update on `/`. This interface supplies caller/access/path, not current entity
contents or a distinction between direct and automatic parent Update effects;
hosts needing that distinction must also apply request-level authorization.

## Implemented behavior

| Routes | Supported operations |
| --- | --- |
| `/` | GET, HEAD, OPTIONS, PUT, PATCH, POST of Group maps |
| `/.xregistry` | GET, HEAD, OPTIONS; explicit Registry-based discovery |
| `/model`, `/capabilitiesoffered`, `/export` | GET, HEAD, OPTIONS, subject to enabled availability |
| `/capabilities` | GET, HEAD, OPTIONS; PUT/PATCH when the host opts into authorized capability updates |
| `/modelsource` | GET, HEAD, OPTIONS, PUT; also mutable through root modelsource |
| Model-defined Group/Resource/Version collections | GET, HEAD, OPTIONS, PATCH, POST, DELETE |
| Group and Resource entities | GET, HEAD, OPTIONS, PUT, PATCH, POST, DELETE |
| Meta entities | GET, HEAD, OPTIONS, PUT, PATCH; no DELETE |
| Version entities | GET, HEAD, OPTIONS, PUT, PATCH, DELETE |

Select one view by appending `$details`, `$doc` or `$bare` to an entity or
collection path. At the Registry root use `/$details`, `/$doc` or `/$bare`.
`$details` selects metadata instead of a Resource or Version Document. Where
the default response is already metadata, `$details` is redundant and the
server omits it from `self`. `$doc` uses response-local JSON Pointers for
included targets and omits duplicate default Version attributes. `$bare`
keeps client-managed attributes and extensions, including inside inlined
collections. Only the outer entity's pruned scalar attributes appear in HTTP
headers. Query parameters named `doc` and `bare` do not select a view.

A write with a view suffix accepts metadata even when the response omits
fields. PATCH on a document-bearing Resource or Version requires a suffix.
OPTIONS and 405 responses report the applicable Allow list. On a raw Document
response `xRegistry-self` identifies the unsuffixed route, `xRegistry-detailsurl`
identifies its metadata and `xRegistry-documenturl` identifies the Document.
For a locally stored Document the last URL equals `xRegistry-self`. The
attachment `Content-Disposition` uses the decoded Resource ID as `filename`.

An entity PUT or PATCH that creates the entity returns 201 with its location.
A POST to a Resource's Document URL that creates a Version also returns 201
with the Version's URL. An external Document write returns an empty body with
both `xRegistry-<RESOURCE>url` and `xRegistry-documenturl`. Only a read redirects
to the authorized external URI. HTTP writes reject relative Document locations
with `invalid_attribute` before storing them. Reads also refuse to redirect
relative locations stored through other bindings. The request's `Host` header
does not supply a trusted base. `Content-Location` identifies the new
Version for a single-Version operation, not for a collection or a Resource
metadata PUT or PATCH, even when the request supplies just one Version.
When a metadata write embeds a Thing Description or Thing Model without a
`contenttype`, the Document defaults to `application/td+json` or
`application/tm+json`, respectively, not the metadata envelope's media type.
These are the only registered WoT media types for their respective kinds.
Writes and metadata patches reject other types, including `application/json`,
with `invalid_attribute`. A raw replacement without `Content-Type` removes
the previous value. GET and HEAD use the kind's default without writing it
to Version metadata and send `X-Content-Type-Options: nosniff`.

With Core filtering and inlining enabled, a registry-wide Thing Model lookup
can query `/thingmodelgroups?filter=thingmodels.wotid%3Durn%3Aexample%3Alamp&inline=*`.
Each matching Resource stays under its Group, including when several Groups
publish the same `wotid`. To narrow the lookup, query the Group's `thingmodels`
collection with `filter=wotid%3Durn%3Aexample%3Alamp`. Use `thingdescriptiongroups`
and `thingdescriptions` for Thing Descriptions.

All mapped responses include the trusted
`xregistry-root` Link. `xRegistry-txid` identifies the HTTP interaction.
Writes use the same ID as their atomic event batch. By default, reads and
rejected requests omit the optional ID. This avoids writing on a read or
issuing an ID that the Registry cannot check against its lifetime history.
Hosts can use `RegistryEngine.ReserveResponseInteractionIdAsync` to reserve
an ID in writable persistence without changing entity epochs or creating
outbox records. Set `RegistryHttpOptions.ReserveResponseTransactionIds` to
use that allocator for HTTP responses without a committed mutation ID.
This fulfills the HTTP recommendation to include IDs on reads and errors
when the host has writable storage and can maintain the restore watermark.
If reservation fails, the adapter logs the failure and leaves the original
response unchanged apart from omitting the ID.
An unknown commit outcome never exposes a transaction ID. The prepared ID
may not have been reserved, and a new ID could contradict committed events.
Confirmed commits retain their mutation ID even if cleanup fails.
Reservation and watermark advancement reject malformed counter records without
replacing them or issuing an ID.
After restoring an older backup, keep response-ID issuers stopped until
`AdvanceResponseInteractionWatermarkAsync` has recorded an independently
confirmed high-water mark. If the restore gap cannot be established, leave
durable response-ID issuance off for that restored Registry instance.
An ordinary success can omit the header if it would exceed the response
header budget. An ordinary error includes the same ID in its JSON body when
the body budget permits.

Core defines two discovery documents and a webpage advertisement:

| Mechanism | Placement with a Registry mounted at `/catalog` |
| --- | --- |
| Registry-based | `/catalog/.xregistry` |
| Optional host-based | `/.well-known/xregistry`, at the origin root |
| Webpage-based | A `link` element in the page's `head` |

`MapXRegistry` maps Registry-based discovery only. To advertise Registries
at the origin root, call `app.MapXRegistryHostDiscovery(publicRegistryUrls)`
once on the root application, not on the Registry's route group. The route
advertises only the supplied public URLs and captures the list at startup.
The snapshot extension serves only `/.well-known/xregistry-open` relative
to its Registry mount. It does not add routes below entities or services.
Keep application routes outside that mount. If adding a Registry extension,
use a separate root name that cannot collide with an administrative path,
Registry attribute, extension attribute or Group collection in any supported
model. ASP.NET Core can select a more specific application route before
the Registry handler, so the host must enforce this for its own mappings.

Both discovery responses use an array of absolute URL strings:

```json
{"registries":["https://registry.example/catalog"]}
```

In a Razor page, put the following link in `<head>`. It advertises the
configured Registry without contacting it. Razor encodes the title and URL;
do not wrap the link in `Html.Raw`.

```cshtml
@(new XRegistry.AspNetCore.RegistryDiscoveryLink(
    new Uri("https://registry.example/catalog"), "Our xRegistry server"))
```

Nested updates, implicit parents, retention/cascade deletion and all affected
epochs are published in one expected-generation batch. Sibling ID uniqueness is
case-insensitive while lookup remains case-sensitive. Equivalent escaped IDs
address the same canonical persisted entity. Epoch guards use exact
`BigInteger` arithmetic: creation ignores a submitted guard, zero is a real
guard, null/absence disables the guard, and every accepted touch advances the
entity. Descendant updates do not turn the root epoch into a global generation.
Explicit timestamps, equal/null modified-at touches and UTC normalization are
preserved.

All four standard Version modes are implemented: manual, createdat, modifiedat,
and semver. This includes generated monotonically advancing IDs, sticky/default
selection, default-only updates without touching Versions, retention, ancestry
repair, circular-reference rejection, and single-root enforcement. Nested
Version representations override the competing Resource default projection.
Core validates declared/wildcard metadata; the engine enforces Group constraints,
instance constraint narrowing, cross-Version matching, and existing-data
compliance on model changes.

When `maxversions` is 1 the server applies the configured Version order to
all candidates before pruning. The current default has no exemption. The
survivor becomes the default, even if the write just created the pruned
Version. In that case both `created` and `deleted` events describe the
short-lived Version. The `created` event uses its epoch before pruning.
If the write would return that Version, HTTP returns `200 OK` with an empty
body and neither `Location` nor `Content-Location`. There is no surviving
Version to link to. A successful DELETE still returns `204 No Content`.

`documenturl` is a Core Version locator, not a derived Resource name.
A metadata-only Version cannot declare it as an extension, even through
a conditional sibling. A wildcard does not admit it either. This does not
reserve the derived names `<RESOURCE>`, `<RESOURCE>url` or `<RESOURCE>base64`
on metadata-only types.

Two constraint keys that parse to the same collection and sequence of
attribute names cannot coexist, even if one uses bracket notation. A Group
instance can narrow a model constraint using an equivalent spelling. The
server preserves the supplied spelling. `equals` treats wildcards and
escapes in a Group value literally.

System `name`, `format`, `documentation` and `icon` values cannot be empty.
For RFC 3339 timestamps, `:60` is valid only at an announced UTC leap
second after applying the supplied offset. The built-in list follows the
[IERS insertion dates](https://hpiers.obspm.fr/iers/bul/bulc/Leap_Second.dat)
through Bulletin C 72. Future insertions require an update to that list.
Ordinary empty descriptions and model-admitted extension strings remain
allowed. Scalar metadata counts the attribute name plus its decoded UTF-8 value
against the inclusive 4096-byte limit; JSON escaping and HTTP percent encoding
do not change that value limit. Inline Documents, `any` values and unnamed
collection items retain their separate bounds. If an inline Document cannot
fit within the response budget, the request returns `too_large`; a separate
metadata read without that inline path remains available. The response budget
counts the serialized JSON, not whitespace in the stored Document. A
`collections` response also excludes omitted top-level metadata from that budget.
POST to a Registry or Group budgets only the processed collection entries it
returns, not the owner's metadata.

HTTP and federated producer views use the Base64 attribute for the exact
four bytes `null`, even for `text/plain` without `binary`. The value is
`bnVsbA==`, distinct from the empty string used for a zero-byte Document.
Raw reads return the original bytes.

Deprecation `removal` cannot precede `effective`. A future removal promise
blocks direct deletion, parent cascades and deletion of a Resource's last
Version until the promised instant, with atomic rollback. The promise remains
mutable. Timestamp comparisons retain full fractional precision, including
values more precise than the host clock.

When a format or compatibility validation flag or reason changes, the
Version's epoch and modification time advance once for the interaction.
The Registry recomputes `modifiedat` ordering and emits a Version update
and, for the default Version, a Resource update. Repeating validation with
the same result does not itself advance the Version.

Same-actual-type cross references use one hop only. Imported Resource definition
identity survives persistence/restart; structurally similar independent types
are not interchangeable. Inaccessible or cross-referenced targets produce the
prescribed dangling shape. Alias URLs and IDs remain local to the source.
Neither the dangling Resource nor its Meta exposes the stored source epoch.
Document view does not follow the target. Without `inline=meta`, the
Resource supplies the absolute `metaurl` instead of embedding Meta.
Converting an alias back to a normal Resource creates fresh Version metadata.
Even a Resource PATCH containing only `{"meta":{"xref":null}}` creates a
local default Version with model defaults, not a copy of the target.
A model replacement must preserve the shared Resource type of every
stored cross-reference, even if the referring Group has no constraints.

`setdefaultversionid` overrides both default-selection fields in `meta`
before the Registry chooses an initial Version. A conflicting Meta ID
therefore cannot create a second Version. An empty Versions PATCH still
applies the flag and rejects a missing target with `unknown_id`.
The same check applies to a Versions DELETE that matches no entries or
would remove the last Version. When creating a Resource with several
Versions and no Meta selection, specify `setdefaultversionid` explicitly
to choose a retained Version, even if it is not the newest. The value
`request` is only valid on a Resource POST, which accepts one Version.
A POST to the Versions collection rejects `request` with `bad_flag`
before processing its member map.

Referring Group `enum` and `equals` constraints now apply to every retained
Version of an xref target, including target updates and later creation behind a
dangling reference. Validation uses the final atomic candidate after Version
ordering and retention; it does not apply the referring Group's defaults or
read Document bytes. Group-instance and model changes recheck affected aliases.
Forward checks require read authorization for the target Resource, Meta and
all its Versions before evaluating values; reverse failures identify the target
being changed rather than disclosing an unreadable alias's identity.

When publishing Versions, use `NAME/VERSION` for `format`, for example
`OpenAPI/3.1`, and keep the same format family across the Resource. Use
the domain's defined spelling for unversioned formats such as `JsonStructure`.
Core does not rewrite format names or reject custom names solely for lacking
a slash. Domain constraints can be stricter.

An `api` Resource in an `apigroup` also requires a valid, case-insensitively
matching format on every Version. These checks apply to imported aliases and
their targets, including target updates and changes to the referring Group's
format. An `api` Resource in another Group follows its model-declared rules.

Group constraint checks reuse Core's bounded `ValidateGroupConstraints` operation.
Relevant Group and Resource metadata collections are inspected through the
request-local index, once per collection; unrelated Version subtrees and the
global persistence record enumerator are not used. Reverse lookup is a bounded
scan of relevant constrained collections, not a claimed constant-time
persistent reverse index. Existing operation/working-set limits still apply.

Supported flags are `binary`, `collections`, `epoch`, `filter`, `ignore`,
`inline`, `setdefaultversionid`, `sort`, and `specversion`. `limit` is also
offered for this server's pagination feature. Capability updates add `limit`
to `flags` when `pagination` is true and remove it when `pagination` is false.
Inline supports model-relative collection paths and terminal wildcards. Export
applies document-view pointers and omits duplicated default-Version attributes.
Doc Version output omits
`formatvalidated`, `compatibilityvalidated` and their dependent reason fields;
ordinary API metadata retains false validation flags and their reasons.
Collections-only Registry/Group output contains only collection maps (and any
permitted collection helpers), not the top entity's `shortself`. Nested entities
still follow the enabled shortself capability, while Doc omits their short URLs.
Opaque Document/extension fields with these names are not stripped.
Ignore supports capabilities,
defaultversionid, defaultversionsticky, epoch, id, modelsource and readonly,
subject to the enabled flags/ignores choices.

Unknown or capability-disabled query flags are ignored. Direct engine OPTIONS
validates enabled flags before returning the Allow list; write-only
`setdefaultversionid` therefore rejects with `bad_flag` on OPTIONS as it does
on GET and HEAD. When an update leaves a Resource non-sticky, a syntactically
valid `defaultversionid` in the request does not need to name an existing
Version. The server selects the default from surviving Versions instead.
When `isdefault` selects conditional metadata, explicit SemVer batches use
the batch's Version IDs rather than the order of the submitted map. For
`modifiedat` retention, metadata uses the default after pruning; compatibility
checks can still inspect the pre-pruning ancestors.
`/export` still applies
its implicit `/$doc?inline=*,capabilities,modelsource` projection when explicit
use of those flags is disabled. Only an enabled explicit `inline` overrides the
export default. An enabled bare or empty `inline` means `*`, so it includes the
hierarchy but not configuration unless configuration paths are also named.

Owner POST responses use the same normalized collection input as mutation
processing. Root `capabilities` and `modelsource` selected by `ignore` neither
change configuration nor reappear as response collections, even when their
ignored values have invalid types. A POST containing only ignored fields
returns `{}` without changing entity metadata or configuration; it still
requires write authentication and authorization. Unignored owner attributes,
invalid child entities, and denied descendant mutations reject the entire
request before publication.

Raw Document bytes survive JSON-looking binary data, invalid UTF-8 and
present-empty bodies. Inline output follows the model typemap. An unmatched
content type is also tried as JSON, while an explicit binary mapping or the
`binary` flag selects Base64. Output also uses exact Base64 when JSON parsing
fails, when an empty Document is read or when text cannot be decoded. For a
string mapping, XML
Documents use their byte-order mark, MIME charset, XML declaration or UTF-8, in
that order. Without a byte-order mark or MIME charset, XML byte signatures
identify UTF-16 and UCS-4 byte orders. A conflicting declaration prevents string
inlining. XML 1.0 and RFC 7303 require a byte-order mark for generic UTF-16.
Recognizing an unmarked signature does not establish producer conformance.
An EBCDIC XML signature needs a supported MIME charset. Other
Documents use the MIME charset or UTF-8. Inline string writes use the MIME
charset. Without one, they use the XML declaration's encoding, or UTF-8 when
neither is present. They reject unavailable encodings and unrepresentable
characters. Generic UTF-16 and
UTF-32 MIME charsets without a byte-order mark are read as big-endian.
For non-XML text, explicitly endian-labelled text retains a leading U+FEFF as
content. Body selection does not infer the metadata or Document plane from
Content-Type. Scalar/map HTTP headers use the Core header encoding; unknown or
unrepresentable metadata headers fail explicitly before publication.
`xRegistry-detailsurl` and `xRegistry-txid` are response controls, not
extension values. When a scalar extension would use either header, the
document response fails with `header_error` before a write commits. Use
`$details` to read or write the extension in JSON instead.
For Resource PUT and POST and exact Version PUT, callers need not synthesize
`xRegistry-detailsurl`, `xRegistry-documenturl` or `xRegistry-isdefault`.
When replayed, those values cannot redirect a write or select a default.
The request decoder ignores the scalar Details link rather than storing
it through a wildcard. An explicitly declared `detailsurl` extension still
uses the collision rule above. Use `xRegistry-<RESOURCE>url` with an empty
body and an authorized reference policy to set an external locator.
For typed top-level scalar headers, the logical attribute name and decoded
value share the 4,096-byte limit, including numeric tokens.
For binary headers, the Base64 value and serialized attribute name, including
any encoded map key but excluding `xRegistry-`, must fit in 4,096 bytes.

`available` capability entries are objects containing `mutable`, not strings.
Offered capabilities describe implemented choices and injected format validators;
enabled capabilities are persisted when edited. There is no advertised federation producer resolution:
neither the draft's `federation.resolution` capability nor a nonstandard
`resolutionowner` field is invented.

## Mutable capability profiles

Public capability editing is a trusted host opt-in:

```csharp
var options = new RegistryEngineOptions
{
    RegistryId = "registry",
    PublicRoot = new Uri("https://registry.example/catalog"),
    Model = model,
    AllowCapabilityUpdates = true
};
```

The constructor/persistence/MapXRegistry contracts remain compatible.
Authentication and `IRegistryAuthorizationPolicy` are still required for every
write. Neither capability JSON nor the `mutable` legacy list can enable the
host opt-in, anonymous writes, change principals, or weaken authorization.
With the default false option, capability metadata remains read-only and root
readonly capability input retains its prior ignored-input behavior.

When opted in, PUT/PATCH `/capabilities` and root `capabilities` updates are
implemented. PATCH replaces each supplied top-level capability in full, not
nested pieces. PUT defaults omitted `flags`, `formats` and `ignores` to
empty lists and `compatibilities` to an empty map. Omitting `available`
leaves only mutable entities and read-only capabilities and model. Include
`available.capabilities.mutable: true` in the replacement map to keep
capability editing enabled. Root `capabilities: null` restores the initial
host profile while updates are enabled. A lone `"*"` in a string list
expands offered choices. Mixing it with other values, case-insensitive
duplicates, unsupported choices, wrong JSON types and unknown capabilities fail
explicitly.

`available` remains a map of objects containing `mutable`. Capabilities,
entities and model must remain available. Model, export and capabilitiesoffered
are immutable. A profile can disable host-authorized capability editing,
including across restarts, but cannot enable it without host opt-in. Entities
and modelsource can be restricted to read-only, and optional metadata surfaces
can be disabled. Enabled availability governs direct and inline retrieval;
disabled surfaces return `not_available`. Mutation attempts on enabled but
read-only metadata reject. Root capability/modelsource-only edits can remain
permitted when ordinary Registry entity metadata is read-only.

The legacy top-level `mutable` array is retained as the fixed empty choice,
not a second authority over the `available.*.mutable` controls. Shortself and
pagination offer false/true choices (shortself only false if PublicRoot contains
a literal dollar sign). Version modes retain manual and must cover the final
model. Format and compatibility values must be offered, and compatibility
format keys must select enabled formats. Compatibility wildcard keys are
expanded against the concrete enabled formats. When several keys match one
format, that format receives the union of their selected rules. Core does not
define this combination, and W42 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) proposes
defining it. Matching is case-insensitive. `*` matches zero or more
characters, and `?` is literal. A `formats` value other than a lone `"*"` must
name an offered format. A `*` inside such a value is a literal character, both
when capabilities are updated and when a Resource `format` is checked against
the enabled formats. W38 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) asks Core to
define `*` in `formats` values.

Capabilities are processed before modelsource and entity data in a combined
root write. Request flag/ignore interpretation and permission to process
capabilities/modelsource use the pre-request profile; new format/compatibility
and entity-mutability restrictions govern the resulting data operation. Final
Version-mode validation uses the complete combined model candidate, not an
intermediate model. There is no configuration publication before all metadata,
response, authorization and persistence checks complete.

Successful capability writes touch the Registry epoch/time and record one
correlated Registry/capabilities interaction through the Core accumulator.
The complete enabled profile is stored in opaque `$capabilities` metadata in
the same batch as entity/model/outbox/correlation changes. Restart validates it
against the current host's offered choices; an incompatible stored profile is
an explicit infrastructure error, not a silent reset.

Disabled query flags retain the binding's ordinary unsupported-flag behavior:
they are ignored. When pagination is disabled, `limit` is ignored and a bounded
whole collection is returned, or `too_large` if it cannot fit. Disabling the
epoch query flag does not disable body epoch preconditions. Enabled ignore
choices govern the `ignore` parameter; unsupported choices still reject.

Resource validation receives additive EnabledFormats/EnabledCompatibilities
context properties. The built-in adapter honors them, and the engine prevents
disabled checks from being reported as successful. Definitively invalid
enabled formats/compatibility still reject; disabled checks are unchecked with
reasons, or strict rejections. Previously stored validation observations are not
rewritten merely because a check is later disabled; subsequent writes use the
current profile.

## Short entity URLs and readonly ignore

Enabling `shortself` atomically prepares engine-owned aliases. The reserved
Registry-relative namespace is `/~/`: the Registry token is `0`, while Groups
and Resources receive opaque 96-bit identifiers (16 Base64url characters).
Meta and Version URLs derive from their Resource alias using `/meta` and
`/versions/<escaped-id>`. This also preserves local identity for one-hop xrefs.
No model-defined collection name can collide with the `~` namespace.

The additive navigation seam is:

```csharp
ValueTask<RegistryPath> ResolvePathAsync(RegistryAction action,
    string escapedPath, RegistryOperationContext context,
    CancellationToken cancellationToken = default);
```

The HTTP adapter calls it before model-aware request decoding. It translates
only the reserved short path, validates the resulting canonical model route,
and enforces the normal caller policy. View indicators and query flags have the
same meaning as on the canonical route. Short URLs always use trusted PublicRoot,
contain no dollar sign, and never replace canonical self/xid/Location metadata.
Short URLs can be longer than the Registry root or an already short entity path;
the specification's preference for shorter URLs is not an unconditional size
guarantee.

Shortself appears only on enabled API entity representations and scalar
Document headers, not document-view entity/Meta/Version metadata. Domain URL
attributes and Document contents are not recursively rewritten, including
domain fields also named `shortself`. The short identifiers survive disable/
re-enable and restart; already issued aliases remain routable while hidden.
Deleting a Group/Resource removes its alias. Recreating it receives a new token;
Version-ID reuse under a surviving Resource follows the Core-permitted reuse
semantics.

Opaque entity envelopes retain `shortid`, and `$short/<token>` records hold
canonical XIDs. Alias preparation/storage is atomic with the capability/data
write. Backfilling identifiers does not touch Group/Version epochs or invent
entity-update events just for enabling a representation. The adapter must
preserve these opaque records and native Document-preservation semantics.

Frozen pages are never rewritten after a shortself/profile change. Cursors
created in a capability-mutable or persisted-profile context check the current
profile revision and reject as `bad_cursor` if it changed, including changes
from another engine over the same persistence. These continuations perform a
bounded configuration snapshot read; ordinary immutable-default cursors retain
their backend-free behavior. Hosts sharing publicly mutable configuration must
use compatible capability-update configuration.

`ignore=readonly` removes submitted readonly Resources from valid collection/
nested operations; the corresponding collection mutation response omits them.
It does not grant permission to clear readonly, modify their Versions, or evade
authorization. JSON collection shape and keys still validate. Once a readonly
Resource is omitted, its payload and guards are not processed; guards on every
remaining writable entity still apply unless independently ignored by a
supported flag. Readonly state remains server-controlled.

A single readonly Resource, Meta, Version or Versions-collection write cannot
remove its only target and therefore returns `bad_flag`. A delete cascade that
cannot retain an ignored readonly child also returns `bad_flag`. An absent-body
Resource-collection delete skips readonly members and deletes permitted members.
Indirect constraint/lifecycle effects cannot modify readonly Resource data.
Repeated/comma-separated ignore values and empty/valueless/`*` forms retain the
Core semantics, expanding only currently enabled ignore choices.

Configuration parsing remains bounded by RegistryLimits JSON bytes/depth/nodes
(4 MiB/64/100,000 by default), and capability validation and alias backfill use
the 10,000-operation default work ceiling. Short paths are capped at 8,192
characters. There is at most one alias record per Registry, Group and Resource;
Meta/Version aliases do not require per-view records. Existing persistence,
header, response, concurrency, cancellation and query limits apply. Quota or
preparation failure rolls back configuration and aliases instead of exposing
partial state.

## Request-local collection scaling

Collection membership is indexed once per request and pinned snapshot generation.
The index retains exact keys, case-insensitive decoded sibling IDs and snapshot
records; new members and deletions update that request-local state immediately.
Ordered entity lists are materialized lazily and invalidated on membership
changes. Counting or checking an ID does not decode every sibling's metadata,
and discovered records are reused for subsequent point materialization.
No cross-request cache or persistence-interface change is involved.

This removes repeated whole-collection enumeration from `New`, generated-ID
collision checks and repeated `Children` calls. Deleted Version lookup uses the
existing exact-key entity index instead of scanning all staged entities.
Retention, deleting the last Version, recreating a Resource in a later request
and case-insensitive sibling conflicts continue to use the current candidate
membership, not a stale snapshot list.

A Group metadata write schedules untouched Resources for full validation when
the completed Group metadata changes Group constraints, a modeled `equals`
dependency or an API Group's format. A changed envelope or protocol in a
Message Group has the same effect.
Explicit constraint changes conservatively recheck the Group's Resource
collections; unchanged constraints with changed equals values select their
affected types.
Model updates still revalidate the model's affected data. Last-Version deletion
completes the newly affected Group and checks dependent constraints before
publication. Indirect defaults remain subject to Version authorization and
Resource readonly checks.

Manual ancestry validation checks each ancestor path once rather than repeating
every ancestor prefix for every Version. Cycles, missing ancestors, deleted
ancestor repair and single-root rules remain enforced. A singleton Version set
has no cross-Version comparison to perform; multi-Version comparisons retain
their checks and charge actual comparison work.

**No limits were raised.** The default entity-operation ceiling remains 10,000
and working-set ceiling 64 MiB. Collection discovery and materialization,
index lookups, lifecycle traversal, constraint checks and cross-Version
comparisons remain charged. Retained record metadata, index keys/bookkeeping
and staged entity data count toward working-set limits. Genuine expensive
operations still fail atomically as the qualified `operation_limit`; indexes do not provide
unlimited capacity.

Public engine regressions seed 1,000 metadata Resources in 40 batches of 25,
then perform two-Resource atomic root-nested writes and point Resource/Meta
updates under these unchanged defaults. They verify exact counts, local epochs,
single-generation commits, rollback and case-insensitive uniqueness. An actual
native net10 win-x64 Kestrel smoke covers the same 1,000-Resource batch/nested
write boundary, rollback and sibling identity failures. These are bounded
functional/scaling checks, not inferred throughput or latency measurements.
The prior 100/250-Resource developer measurements are not a permanent capacity
claim; independent native performance measurements are owned by the performance
workstream.

## Bounded filter, sort and pagination

Filtering and sorting operate on authorized logical metadata before response
projection. They do not select which entities a write mutates. A failed
write-response preparation still rejects the complete mutation as before.
The default capability profile enables `filter` and `sort` and sets
`pagination` to `false`. A host can enable pagination only when capability
editing is enabled. `capabilitiesoffered` describes supported choices; request
processing follows the enabled profile.

Within one `filter` value, comma-separated expressions are ANDed. Repeated
`filter` parameters are ORed. AND intersects matching subtrees, rather than
accepting different sibling witnesses; OR unions them without duplicate IDs.
Matching a parent includes its descendants, while matching only a deeper entity
includes its ancestor path and that entity's descendants. Filtering does not
imply inlining. A failed direct entity predicate returns `not_found`; a nested
filter can leave an existing root with empty child collections.

Paths use the frozen Core dot notation, relative to the request target.
Registry collection IDs are elided from the path; use the modeled ID attribute
to select one. Metadata supports property paths, quoted map keys, nonnegative
array indexes, `.*` inside objects/maps and `[*]` inside arrays. Property names
remain case-sensitive. Conditional definitions use the active modeled value
type, not just the JSON token kind.

Literal values are not SQL literals or JSON strings: quotes in a value are
literal characters. Missing/null checks, empty-string equality, boolean
case-sensitive literals, the two inequality spellings and relative comparisons
follow Core. Numeric comparison uses exact significand/exponent arithmetic,
without floating-point conversion or expansion of huge powers. Timestamps are
normalized through Core before comparison. In HTTP, separate AND expressions
with literal commas and encode a comma inside an expression as `%2C`.
String equality uses Unicode 17 Default Case Folding without normalization.
Wildcard syntax is identified before folding. Equal folded strings tie when
sorting; unequal strings remain distinct even if collation equates them.
Equality/inequality string wildcards support
escaped literal `\*`. Relative comparisons with wildcards or null are rejected.
Binary equality and inequality require canonical Base64 and compare bytes
without case folding. Binary attributes do not support wildcards, relative
comparisons, or sorting.

Sort accepts one scalar model-known path and optional `=asc`/`=desc`. It cannot
cross another Registry collection or select multiple values through a wildcard.
Missing values sort lowest. The same-direction ID comparison breaks ties.
The default order for paginated, unpaged and nested collections is ascending
by decoded ID, not by escaped storage key. ID comparisons use the same
collation as explicit ID sorting, with an ordinal case-insensitive tie-break
if the collation treats distinct IDs as equivalent. Complex or unknown sort
projections fail as `bad_sort`, and sorting a non-collection result fails as
`sort_noncollection`. OPTIONS, DELETE and writes whose Version is pruned
immediately validate inline, filter and sort expressions without reading
the result set. A collection DELETE checks the member ID and epoch guards
but ignores unrelated fields, including nested collections.

Filtered collection counts reflect the same authorized subset as their maps.
Empty API collection links carry `filter=excludeall`; nonempty filtered links
encode equivalent ID/subtree selections. Generated filters use `NULL` to
match the string ID `null` case-insensitively. Lowercase `null` in a filter
still tests for an absent value. A link that cannot fit the configured
query budget fails explicitly rather than silently dropping the filter. In
document view, inlined collections use their valid JSON Pointers instead.
Default-Version URLs remain absolute when filtering excludes that Version
from the document.

### Shared executable query module

The grammar, exact comparisons, subtree evaluation, logical fact construction
and filtered collection-link construction now live once in Core,
`XRegistry.Queries`. Core has no Server, ASP.NET Core, persistence, SQL or
Federation dependency. `RegistryEngine` uses its `Request.QuerySource` adapter;
the former Server grammar, evaluator and renderer-based fact cache are removed.
The public entry point is executable over detached logical data, not just a
limits/page DTO or an adapter pretending to be a local persistence store:

```csharp
using XRegistry.Queries;

using var budget = new RegistryQueryBudget(
    new RegistryQueryEvaluationLimits(), timeProvider, cancellationToken);
var selection = await RegistryQuery.EvaluateAsync(model, source,
    new RegistryQueryRequest(collectionPath, trustedPublicRoot)
    {
        Filters = ["rank>9007199254740992,meta.readonly=true"],
        Sort = "rank=desc",
        DefaultSortById = true
    }, budget);
```

`Filters` contains decoded, ordered HTTP-style parameter values: one string
can contain comma-AND expressions, and separate strings are OR branches.
`Sort` is one effective scalar sort value. The host still owns flag parsing,
capability gating, unknown-flag behavior and representation selection. The
shared module does not introduce SQL/JSONPath syntax or a second filter grammar.

```csharp
public interface IRegistryQuerySource
{
    ValueTask<RegistryQueryEntity?> ReadEntityAsync(RegistryPath path,
        bool includeDocument, CancellationToken cancellationToken = default);

    IAsyncEnumerable<RegistryPath> GetChildrenAsync(RegistryPath collection,
        CancellationToken cancellationToken = default);
}
```

The source presents a **complete, authorized, already-shadowed logical view**
relative to the target and queried facts. The host establishes that the target
exists and is accessible before evaluation; `excludeall` can short-circuit
without reading the source. Unneeded ancestors and configuration need not be
materialized. Collection enumeration is complete, not an upstream first page.
It returns canonicalizable direct entity paths with case-insensitively unique
decoded IDs. Partial/unavailable input is an error, never an empty collection.

`RegistryQueryEntity(RegistryJson metadata)` carries one raw plane:
Registry/Group/Version paths return their own normalized attributes;
**Resource and Meta paths both return Resource Meta attributes**, not a
default-Version projection. Required `defaultversionid` identifies the Version
to read through that same source. Version input must carry its matching
`versionid`; Resource and separately requested Meta defaults must agree.
`/model`, `/modelsource` and `/capabilities` return the actual authorized plane
when queried. A null result means authorization-hidden, not missing data.
Metadata values must already satisfy their model definitions; shared queries
enforce JSON budgets and required fact consistency, not write validation or
external metadata obligations.

The optional entity properties are `ReadOnlyMemory<byte>? Document`,
`string? ShortSelf`, `string? DefaultVersionId` and
`bool IsDanglingCrossReference`. `includeDocument`
requests exact Version bytes, including present-empty bytes, unless the
modeled Document URL is present. Missing bytes without that URL fail
explicitly. A URL is never fetched by the query module. Document memory is
borrowed and must remain stable through evaluation; metadata is immutable
owned `RegistryJson`. ShortSelf is trusted, enabled host navigation, not a
domain field to rewrite. Dangling aliases must explicitly identify themselves
and retain their xref; querying their Meta still requires Meta authorization.

For Version entries, DefaultVersionId can supply raw selected-unit context
without adding permission to read the Resource projection or its Meta.
The local adapter supplies this context: an authorized direct Version query
must not become forbidden merely because the Resource/Meta route is hidden.
Core derives `isdefault` and never exposes the context ID as a Version
attribute. It must agree with any already-read Resource and later Document
projection. Without it, Version facts require the Resource-plane lookup.
It does not authorize a separate Resource or Meta query.

The shared fact builder constructs default-Version Resource attributes,
separate Meta, `isdefault`, API self/xid, modeled collection counts/URLs,
default-Version URLs and conditional JSON/string/base64 Document facts. Facts
are independent of response `$doc`, `$bare`, `binary`, `inline`, short-path routing and
paging. Arbitrary domain URL strings and Document contents are not traversed
as Registry navigation. A scalar comparison against a runtime complex value
fails as `bad_filter`, including heterogeneous Document projections; it does
not silently discard that entity.

`RegistryQuerySelection.RootPaths` is an immutable ordered collection of
logical identities: direct collection members, or the retained entity target.
Callers map these identities back to their existing Resource units, preserving
origin and ownership. `Includes(path)` selects nested members and retains an
entity target even when a nested filter leaves no children.
`CollectionUrl(collection, visibleCount)` builds a bounded trusted-root API
link for the same subset; its count must describe the projected authorized
members. A contradictory count cannot silently generate an unfiltered URL.
These helpers do not imply inline, authorize access, or select mutation inputs.
They require the budget to remain alive through projection. Selection retains
no source, raw facts, Documents or backend leases.

The second concrete adapter is
`ProducerRegistryView.QuerySource : IRegistryQuerySource`, in
`XRegistry.Federation/ProducerRegistryView.Query.cs`. Its public entry is
`ProducerRegistryView.ReadQueryAsync(RegistryQueryRequest request,
ProducerViewOptions options, RegistryQueryBudget budget)`. It establishes
complete shadowed membership before yielding and retains the **previously
selected whole Resource origin** for Meta, Versions, Documents and source-local
aliases. Presentation consumes the same RootPaths, Includes and CollectionUrl;
there is no copied grammar, fact evaluator or fake local persistence adapter.

Complete HTTP projection and opaque bridge cursors remain bridge-owned.
Bridge paging freezes encoded pages, retains source-local authorization
dependencies and caller/root/path/model/query/representation bindings, and
rechecks retained-read authorization and credential context without reopening
sources on replay. Local engine cursor ownership and authorization semantics
remain unchanged.

The current evidence records 139 passing managed tests, 139 passing
Windows-native tests and six principal native HTTP cases, including
`FilterAfterWholeResourceShadowNeverRecoversLowerPriorityVersions`,
`MetaAndDefaultVersionFactsUseSharedCorePlanesAndExactNumericOrdering` and
`PagesFreezeSelectedBytesAndDoNotReopenSources`. These runs include escaped-XID/shared-query integration,
DefaultVersionId context, owner-before-members checks and alias Meta
authorization and the stricter alias-target Meta identity guard. The
principal-host evidence is
`artifacts/bridge-build/host-smoke/95c081ce060246cf8727817bf1bb3350/evidence.json`.
Linux bridge execution is not included in this source-matched evidence.

Core defaults, separate from retained-page quotas:

| `RegistryQueryEvaluationLimits` member | Default |
| --- | ---: |
| MaxFilterExpressions / MaxPathSegments | 128 / 32 |
| MaxQueryCharacters / MaxWork | 8,192 / 250,000 |
| MaxEntities / MaxFactBytes | 4,096 projections / 8 MiB |
| MaxSourceReads / MaxCollectionMembers | 8,192 / 16,384 |
| MaxSourceBytes / MaxDocumentBytes | 16 MiB cumulative / 8 MiB per Document |
| MaxDuration | 5 seconds |
| Json | RegistryJsonLimits defaults: 4 MiB, depth 64, 100,000 nodes |

Counters are cumulative when a budget is reused across evaluations.
`Spend(long)` and `RunAsync` let hosts share the work/deadline with policy and
response preparation. Core source calls receive deadline-linked cancellation
and are awaited to completion before disposing their enumerators; adapters
must cooperate, and arbitrary managed code that ignores cancellation cannot
be forcibly terminated. No source worker/background task or retained cache is
started. Source adapters must also bound their own I/O, buffering and leases
before yielding data.

The local adapter propagates that same deadline to Document lease acquisition
and asynchronous reads, both for query facts and frozen-page projection.
A timed-out read disposes its lease before returning `server_busy`; caller
cancellation remains cancellation rather than an invented empty result.

The local adapter maps existing `RegistryQueryLimits` evaluation fields to
Core and maps source-read/member ceilings to `RegistryLimits.MaxEntityOperations`
(10,000), source bytes to `MaxWorkingSetBytes` (64 MiB), and Document/query/JSON
limits to their existing RegistryLimits values. These are additional finite
ceilings; page/cursor quotas below remain unchanged. Core returns explicit
`query_source_incomplete` or `invalid_query_source` diagnostics for absent or
contradictory required inputs, not success-shaped fallbacks.

### Paging interface and HTTP representation

Existing constructors, `IRegistryPersistence`, `Find`, `GetChildren` and
`MapXRegistry` are unchanged. Additive interfaces are:

```csharp
// RegistryEngineOptions
public RegistryQueryLimits QueryLimits { get; init; } = new();

// RegistryResult
public RegistryPageInfo? Page { get; }

// RegistryPageInfo
public ulong TotalCount { get; }
public DateTimeOffset? ExpiresAt { get; }
public IReadOnlyList<RegistryPageLink> Links { get; }

public sealed record RegistryPageLink(string Relation, Uri Target)
{
    public ulong? Offset { get; init; }
    public ulong? Limit { get; init; }
}
```

An additive `DescribeAsync(action, path, context, parameters, ct)` overload lets
the HTTP adapter recognize retained pages without decoding them under a later
model revision. Immutable-default continuations remain backend-free; mutable or
persisted capability contexts perform the bounded revision check described above.
The original overload remains.

`limit` is accepted only on initial GET/HEAD requests to a Group, Resource or
Version collection. It must be a positive UInt64 written using only ASCII
digits; zero, overflow, and repeated values are rejected. The server may return fewer
records than requested because its configured record/byte limits are additional
upper bounds.

The initial result set is filtered, sorted and authorization-trimmed before its
projected JSON is prepared. Multi-page results are frozen, so later writes do
not alter their retained metadata, Documents, epochs, counts or representation.
Cursor state contains bounded encoded pages and authorization paths, not backend
snapshots/Document leases or an unbounded whole-Registry cache.

Multi-page responses contain trusted-PublicRoot opaque `self`, `next`, `prev`,
`first` and `last` Link URLs where applicable, each with the same exact `count`.
The `self` link identifies the current frozen page and carries its zero-based
`offset` and the sequence `limit`. The limit is the client's original value, or
the configured record limit when the server initiated pagination. Byte and
record budgets can still produce smaller pages. `next` always advances and is
absent on the final page; `prev` is absent on the first. Repeating first/prev
navigation is legal per the pagination specification; the next chain never
cycles. Retained pages include a fixed HTTP `Expires` date.

Single-page and empty HTTP results retain no cursor state. Their only pagination
link is `<>;rel=self`, an empty URI-reference resolved against the request URI,
including its query. It carries the total count and sequence limit, and carries
offset zero only when the page contains records. These responses have no
`Expires` date. Following the link repeats the query, so later writes or
authorization changes can change the result. All collection pages also
include `xRegistry-count` and `Cache-Control: private, no-store`. The
convenience header does not replace the standard Link count attributes.

Retained continuation URLs have only `cursor=<random-token>`. Tokens are 256-bit random
references and contain no plaintext query, caller credentials or record IDs.
Clients must follow the returned URL exactly without reapplying filter, sort,
limit or representation flags. Extra/repeated/modified continuation parameters,
malformed tokens, other roots/collections and foreign engine instances fail
explicitly. Absolute continuation URLs use PublicRoot and canonical escaped IDs,
never the request Host. An empty `self` reference resolves in the client's
request context.

Caller binding hashes the trusted principal's identities, authentication
configuration, claims and claim properties. No arbitrary request headers are
identity inputs. Anonymous principals share the anonymous security context;
hosts needing distinct anonymous-user cursors must provide stable distinguishing
claims through trusted authentication/mapping.

Every continuation rechecks current read authorization for the retained
dependency set, including queried/projected descendants and xref targets.
Revocation invalidates the whole cursor with `forbidden`; it does not silently
drop records and change the frozen count. Dependencies are conservative and
may include authorized entities examined while filtering even if not ultimately
returned. A changed principal cannot consume another security context's cursor.

### Numerical defaults and failure behavior

| `RegistryQueryLimits` member | Default |
| --- | ---: |
| MaxFilterExpressions | 128 |
| MaxPathSegments | 32 |
| MaxWork | 250,000 traversal/comparison units |
| MaxEntities | 4,096 cached entity/attribute fact projections |
| MaxFactBytes | 8 MiB encoded fact data |
| MaxDuration | 5 seconds |
| MaxPageRecords | 128 |
| MaxPageBytes | 1 MiB |
| MaxCursorRecords | 2,048 records per frozen set |
| MaxCursorBytes | 8 MiB charged retention per set |
| MaxCursors | 32 retained sets per engine |
| MaxCursorTokens | 4,096 page tokens across the engine |
| MaxTotalCursorRecords | 16,384 |
| MaxTotalCursorBytes | 32 MiB charged retention |
| MaxAuthorizationPaths | 8,192 per set |
| CursorLifetime | 2 minutes, never sliding |

Encoded page bytes, token/dependency strings and fixed bookkeeping charges count
toward cursor quotas. Existing RegistryLimits JSON, response, working-set,
query-length (8,192 characters by default) and concurrency budgets also apply;
the tighter limit wins. Each page is validated before cursor admission. Work or
representation exhaustion returns `too_large`; store capacity returns
`server_busy` without evicting an unexpired set. Failed/canceled response
preparation consumes no cursor capacity.

Expiry checks both the fixed UTC expiry and monotonic elapsed lifetime, so wall
clock rollback does not extend retention. Cleanup is opportunistic on cursor
access/admission; there is no background eviction task and no storage lease to
keep alive. Expired tracked cursors return `cursor_expired` (HTTP 410); tokens
that are no longer retained, unknown or forged return `bad_cursor` (HTTP 400).
Cursors are process/engine-local and do not survive engine restart. Multi-host
deployments must route continuations to the owning engine instance.

Query authorization and response-preparation callbacks receive deadline-linked
cancellation. They must cooperate with cancellation; the engine cannot terminate
arbitrary host code that ignores it. MaxPathSegments has a hard ceiling of 128,
MaxDuration one minute, and CursorLifetime fifteen minutes; configuration must
remain finite and positive.

This is Core dot notation, not general JSONPath: recursive descent, slices,
negative indexes, embedded predicates, wildcard Registry collection names and
unnamed entity-root attribute wildcard selectors are rejected. Quoted property
keys support literal Unicode and escaped quotes/backslashes, not additional
JSONPath escape syntaxes. Administrative maps/discovery are not entity query
collections. Unknown unsupported flags remain ignored on ordinary requests;
opaque continuation URLs are deliberately stricter because their query and
representation are fixed.

## Persistence handoff

`XRegistry.Server` does not reference any durable store. The completed
`XRegistry.Storage.File.LocalRegistryPersistence` adapter implements this
contract over `LocalFileStore`, keeping the dependency direction
Storage.File-to-Server:

```csharp
public interface IRegistryPersistence
{
    bool IsReadOnly { get; }
    ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default);
    ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
        IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default);
}
```

`IRegistrySnapshot : IDisposable` exposes `Generation`, `Find(key)`,
`GetChildren(collectionKey)`, `EnumerateRecords()` and
`OpenDocument(key, cancellationToken)`. Metadata is immutable `RegistryJson`.
`RegistryRecord(key, metadata, hasDocument)` preserves the distinction between
no Document and a present empty Document. `GetChildren` returns only immediate
ordinal-key children of `collectionKey + "/"`. Point reads must not copy the
whole Registry; administrative enumeration is separately budgeted by the engine.

```csharp
public interface IRegistrySnapshot : IDisposable
{
    long Generation { get; }
    RegistryRecord? Find(string key);
    IEnumerable<RegistryRecord> GetChildren(string collectionKey);
    IEnumerable<RegistryRecord> EnumerateRecords();
    Stream OpenDocument(string key, CancellationToken cancellationToken = default);
}

public interface IRegistryCommit : IDisposable
{
    ValueTask<long> CommitAsync(CancellationToken cancellationToken = default);
}
```

`RegistryMutation.Put(key, metadata)` preserves existing content.
`PutWithoutDocument` removes content; `PutDocument(key, metadata, stream)`
replaces it with the exact remaining stream bytes, including zero bytes.
`Delete(key)` deletes metadata and content. Each batch contains unique keys.
Streams are caller-owned; preparation must finish reading them before returning.
The candidate owns its staged content. `LocalRegistryPersistence` implements
Preserve through `StorageMutation.PutPreservingDocument`, retaining the native
immutable Document reference without opening or restaging its bytes.

`IRegistryCommit : IDisposable` exposes
`ValueTask<long> CommitAsync(CancellationToken cancellationToken = default)`.
Preparation does not publish. Commit rechecks the generation and atomically
publishes every record or none. Dispose abandons an uncommitted candidate.
`RegistryConcurrencyException` means definitely not committed;
`RegistryCommitOutcomeUnknownException` means publication is uncertain and the
caller must not automatically retry. Cancellation must not report rollback
after publication. `RegistryCommittedCleanupException` means publication was
confirmed but cleanup failed. The caller must not automatically retry the
mutation. If persistence cleanup fails after a generation conflict, the
provider retains that failure in the conflict's `Exception.Data` under
`Registry.PersistenceCleanupFailure`. The conflict remains uncommitted, but
the caller must not automatically retry it.
`RegistryConcurrencyException.HasCleanupFailure` also identifies cleanup
failures attached by the engine. If a mutation or event acknowledgement has
already failed, later candidate, request and snapshot disposal failures remain
in `Exception.Data` under
`Registry.CommitDisposeFailure`, `Registry.RequestDisposeFailure` and
`Registry.SnapshotDisposeFailure`. Stream leases outlive snapshot disposal.

Keys are opaque, never filesystem paths. Engine entity keys are canonicalized
from decoded IDs, not raw URL spelling. Internal keys beginning with `$` are
reserved for model/configuration and atomic event records. Persistence must not
interpret the JSON schema or conflate its generation with entity epochs.

`InMemoryRegistryPersistence(maxRecords, maxBytes, maxDocumentBytes)` is a finite,
structurally shared transient implementation. It provides atomic publication,
not crash durability. Old snapshots pin their old immutable state until callers
release them.

Engine records have an opaque `attributes` envelope. A Resource record stores
Meta attributes plus a `nextversion` counter; individual Version records own
their Documents. `$modelsource` stores the original source and a frozen compiled
source with reconstructed actual-identity imports. Restart compiles that frozen
source without external resolution, rather than refetching mutable includes.
The server treats an authored startup model as its initial `modelsource`,
even before a client PUT. With no authored definitions, `GET /modelsource`
returns the JSON object `{}` rather than an empty response.
`$events/<correlationid>` records join the same batch as entity mutations.
`$correlations/<lowercase-compact-guid>` records reserve generated interaction
IDs for the Registry lifetime. These small records contain the correlation ID,
are committed with the entity/outbox changes, and are not deleted when delivery
is acknowledged or Groups are removed. Preserve them in backups and adapters.
They consume storage quota; exhaustion fails explicitly rather than forgetting
uniqueness. Stores without lifetime correlation reservation records require
their historic correlation IDs to be retained or backfilled before claiming
lifetime uniqueness for existing history.
The adapter must preserve these opaque records rather than translating them
into exposed HTTP representations.

The adapter is constructed as:

```csharp
public LocalRegistryPersistence(
    LocalFileStore store, bool ownsStore = false, int maxSnapshots = 64);
```

It implements `IRegistryPersistence` and `IDisposable`. By default the caller
retains store ownership; `ownsStore: true` transfers that disposal responsibility
to the adapter. Disposing the adapter releases its cache, while previously
returned snapshots and Document streams retain their leases. The writable
adapter reports `IsReadOnly == false`.

`ReadGeneration` performs an O(1) indexed generation check. On a new generation,
the adapter uses `ReadMetadataSnapshot` to build immutable ordinal point/child
indexes once, without opening every Document. Existing snapshots retain their
old generation and blob leases. `OpenDocument` still verifies the exact bytes,
length and hash; metadata-only snapshot acquisition is not a substitute for
Document integrity verification. Both the adapter's snapshot limit and the
file-store's finite limits apply.

For the current LocalFileStore API, the important translations are:

| Engine mutation | File-store mutation |
| --- | --- |
| Delete | `StorageMutation.Delete(key)` |
| PutWithoutDocument / Remove | `StorageMutation.Put(key, metadataUtf8)` |
| PutDocument / Replace | `StorageMutation.Put(key, metadataUtf8, suppliedStream)` |
| Put / Preserve, with or without an existing Document | `StorageMutation.PutPreservingDocument(key, metadataUtf8)` |

The metadata-only file-store Put removes content; it must not be used for a
Preserve mutation. Native reference preservation does not consume one open stream per preserved
Document. The adapter serializes opaque RegistryJson without reflection or
numeric narrowing and never disposes engine-supplied replacement streams.
The engine retains its original snapshot through preparation and commit; a
snapshot pin must not monopolize a backend operation lock for its whole lifetime.

The adapter maps StorageFailure.GenerationMismatch to RegistryConcurrencyException,
Busy to RegistryException with diagnostic code `server_busy`, LimitExceeded to
`too_large`, and CommitOutcomeUnknown/UnusableStore to
RegistryCommitOutcomeUnknownException. Other storage/integrity failures remain
infrastructure errors, not empty snapshots or successful no-ops. CommitAsync wraps
the bounded synchronous file-store commit, retaining cancellation and unknown
acknowledgement semantics. No mutation is automatically replayed.

`tests\XRegistry.Storage.File.Tests\RegistryPersistenceTests.cs` covers native
preservation, immutable generation indexes, retained leases, stale candidates,
snapshot quotas, and exact-byte restart. In particular,
`FileBackedEngineRestartsWithFrozenCustomModelExactBytesAndCommittedOutbox`
checks a custom model after reopen, Document bytes, atomic outbox/correlation
records, and nested-failure rollback without advancing the stored generation.
The separate process-crash/recovery harness and principal hosts provide their
own evidence; transient restart is not presented as crash-recovery evidence.

## Validation and event integration

Endpoint usage validation is selected by the effective Group model's explicit
`modelcompatiblewith` declaration:
`https://xregistry.io/xreg/domains/endpoint/specs/model.json`.
An exact declaration of this pinned domain opts the Group into
`XRegistry.Models.RegistryDomainRules.ValidateEndpointUsage`; a collection or
singular name of `endpoints`/`endpoint` alone does not. The declaration is not
treated as proof of valid metadata: the rule checks the normalized, merged
Group after Core validation, before publication. This applies to nested writes,
patches, and existing Groups when a model update introduces the declaration.
An invalid model update rolls back rather than grandfathering incompatible
Group data.

The packaged Endpoint and CloudEvents models returned by
`BuiltInRegistryModels.Compile(kind)` already include this declaration.
Explicitly compatible Groups under different collection names are also checked,
and frozen-model restart preserves the opt-in. This integration adds a Server
project reference to Models without changing public Server signatures. It
reuses only the Endpoint usage rule; it does not invent additional protocol
validation, execute network protocols or `protoc`, or fetch the declaration URI.

`RegistryEngineOptions.ResourceValidator` accepts `IRegistryResourceValidator`.
Its `ValidateAsync(RegistryResourceValidationContext, ct)` receives the actual
Resource/Group definitions, owned Group and Meta metadata, and every candidate
Version before retention pruning. A `RegistryVersionCandidate` has VersionId,
Metadata, owned exact Document and optional ExternalDocument URI. Metadata-only
and empty Documents both supply zero bytes. Return one
`RegistryVersionValidation` per Version ID, independently classifying format
and compatibility as Valid, Invalid, Unsupported, Indeterminate or NotRequested.
Omitting a requested outcome is an infrastructure contract failure.

The validator advertises `Formats` and `Compatibilities`. Actual validation
failure rejects the entire mutation; unsupported/indeterminate checks set false
and a reason unless strictvalidation requires rejection. Disabled checks remove
their status/reason fields. The engine divides `MaxSchemaSteps` across all
Resource validator calls in an interaction. Validators must honor their share and
cancellation; the engine additionally enforces byte, time and outstanding-call
boundaries. A timed-out non-cooperative validator cannot publish and continues
occupying its external-work slot until it terminates.

The opt-in `BuiltInRegistryResourceValidator(DocumentValidationOptions? options =
null)` implements this interface using the Validation package:

```csharp
var options = new RegistryEngineOptions
{
    RegistryId = "schemas",
    PublicRoot = new Uri("https://registry.example"),
    Model = BuiltInRegistryModels.Compile(RegistryModelKind.Schema),
    ResourceValidator = new BuiltInRegistryResourceValidator()
};
```

It uses `BuiltInDocumentValidator.ValidateAsync` for the qualified JSON Schema,
XSD 1.0, Avro, Protobuf, `gRPC/proto3` and JSON Structure variants, and
`BuiltInDocumentCompatibilityValidator.CheckAsync` with the actual nearest-first
`ancestorid` chain captured before retention. Direct modes compare the immediate
ancestor; transitive modes require the complete candidate ancestor history.
History exhaustion never silently truncates a transitive check into a direct
one. Cross-format or externally unavailable history remains explicitly
unsupported/indeterminate, without fetching it.
For `gRPC/proto3`, `backward` asks whether an earlier client can call the
new server. `forward` asks whether a new client can call the earlier server.
`full` requires both directions. Each `_transitive` mode applies the same
rule to every ancestor. The operation identity is the fully qualified service
and case-sensitive RPC name. In each direction the server must accept the
client's requests, and the client must understand the possible responses
and declared faults, including the request and response streaming modes.

The built-in policy proves only identity of validated, self-contained source
bytes. It does not infer API compatibility from compatible message schemas.
Even a whitespace change leaves compatibility unchecked. Identical roots
with external imports do not prove identical contracts. With no ancestor
there is no prior contract to compare. Runtime status codes and application
faults not described by the source are outside this check.

The adapter validates `gRPC/proto3` source under the bounded Proto3 policy
and requires a service in the root document. Invalid source rejects
publication in either strictness mode. A supplied gRPC `contenttype` must
declare UTF-8 `text/plain` for source or `application/octet-stream` for
binary descriptors. `AvroProtocol/1.12.0` advertises format
validation only, not compatibility. `AvroIDL/1.12.0` also supports format
validation when the adapter is constructed with `enableAvroIdl: true`.
When a Version supplies `contenttype`, these profiles require UTF-8
`application/json` and `text/plain`, respectively.
`GraphQL/September2025` and `GraphQLIntrospection/September2025` advertise
bounded format validation only and do not resolve external documents.
The Version's `contenttype` selects the GraphQL representation and charset.
Set `EnableOpenRpc = true` on the adapter to enable bounded `OpenRPC/1.4`
format validation, not compatibility. The Version must declare JSON if it
supplies `contenttype`. Active references use only the configured resolver
and are not acquired when the format is disabled. `ResolveApiDocumentReference`
can supply the media type and effective URI of each import.
Set `EnableThrift = true` to enable bounded Thrift IDL format validation, not
compatibility. The Version's `contenttype` supplies the text charset. A configured `ResolveThriftInclude` handles native include
search and takes precedence over URI-based resolution.
Set `EnableWsdl = true` to enable bounded WSDL 1.1 and 2.0 format validation,
not compatibility. The Version's `contenttype` selects the XML media type and
charset. Imports use the configured resolver only for enabled formats;
`ResolveApiDocumentReference` can supply each import's media type and
effective URI.
Set `EnableHttpApi = true` to enable bounded OpenAPI 3.0, OpenAPI 3.1, and
Swagger 2.0 format validation, not compatibility. The Version's `contenttype`
selects JSON or YAML. For mixed-media dependencies, configure
`ResolveApiDocumentReference`.
`Smithy/2.0` advertises bounded format validation only. The Version's
`contenttype` selects JSON AST or UTF-8 IDL. Missing referenced shapes leave
validation unchecked; shape IDs never trigger acquisition.
IDL imports require a caller-supplied resolver. Binary gRPC descriptor validation
requires the per-Version descriptor resolver configuration. RPC operation
selection is not advertised by this adapter.

Avro uses the supplied reader/writer resolution for all six directional and
transitive modes. Other formats compare validated root bytes only when their
references do not depend on a document location or external content. Even
semantically equivalent reformatting is unsupported by that limited policy.
An identical root with an imported or location-dependent reference is
indeterminate when an ancestor is compared: the adapter does not retain
Version-specific dependency content. Advertised compatibility mode names identify the
available evaluators, not a universal schema-evolution algorithm. The returned
status is authoritative: Invalid/Incompatible reject publication, while
Unsupported/Indeterminate mean unchecked with a reason (or rejection in strict
mode). A false validation flag never represents a known validation failure.

The adapter reserves its work share across requested syntax and compatibility
checks and maps it to the Validation package's real `MaxWork` and node budgets.
Unused shares are not reassigned. Per-document/total bytes, depth and history
limits are further restricted by the engine limits. Large batches can therefore
produce explicit unchecked budget outcomes even when the same document validates
alone; raise the configured finite budgets rather than interpreting those
outcomes as validity. Schema reference resolution has no default network reader.
An optional `DocumentValidationOptions.ResolveReference` must enforce the host's
egress policy and cancellation. The default schema base URI is the Version's
Document URL, without `$details`, so absolute self-references stay local.

This is an additive Server-to-Validation project reference. Leaving
`ResourceValidator` unset preserves explicit unsupported outcomes; the adapter
is not enabled silently. The parent Validation implementation is not modified.

`IRegistryMetadataObligationValidator.ValidateAsync(
RegistryMetadataObligationContext, ct)` discharges Core's relative URI-target
obligations using the trusted caller and model. Without this service such
obligations reject, rather than disappearing. InitialMetadata cannot contain
undischarged external obligations; submit such metadata as an authorized engine
operation.
Absolute URI/URL metadata values are not constrained by the Core `target` aspect
and do not create target-validation or acquisition work. This exemption does not
waive ordinary URI syntax, authentication, or separately configured outbound policy.

External Document references require
`IRegistryDocumentReferencePolicy.AuthorizeAsync(ClaimsPrincipal, Uri, ct)`.
The policy is called before storing a URL and before returning a Document
redirect. Approval never automatically fetches data. Metadata reads preserve
the reference and a Document read returns 303. External model includes require
the explicitly configured Core resolver and compilation budgets.

`ReadEventBatchesAsync(context, limit, ct)` returns owned pending CloudEvent
batches. `AcknowledgeEventBatchAsync(correlationId, context, ct)` removes one
batch atomically without altering entity epochs.
`DeliverEventBatchesAsync(IRegistryEventSink, context, limit, ct)` delivers then
acknowledges. These APIs require authenticated ReadEvents/AcknowledgeEvents
policy decisions; they are not public HTTP endpoints. Consumers must deduplicate
event IDs because delivery can succeed before an acknowledgement fails.
Per-interaction events share time/correlation, merge changed fields, and enforce
deleted/created/updated precedence. Deprecation and model events are produced
without inventing a standardized watch transport.

One engine publishes for one configured `PublicRoot`. Both CloudEvent
`source` and payload `registry` use that authority, including its mount path.
The outbox does not infer a subscription authority from an HTTP Host header.
Hosts serving different public authorities must establish the appropriate
event source for each subscription before publication.

The engine opens an existing Registry. It does not provision or delete
Registries, and reopening a store is not a creation event. A host that
owns those operations can use `RegistryInteractionEvents` to record the
root creation together with any model, modelsource and initial entity changes.
On teardown, record the deleted Versions, Resources, Groups and Registry
from the pre-deletion inventory. `Seal()` coalesces the observations; it does
not discover descendants or persist the batch for the host.

`RegistryChangeEvent.CreateBinaryHttpRequest` prepares an unsent CloudEvents
HTTP POST. Its JSON body matches the structured event's `data`; the context
is carried in percent-encoded `ce-` headers. `ce-xregtxid` identifies the
same interaction as `xRegistry-txid` in the HTTP response.
The caller controls delivery and receiver authorization.
`RegistryEventBatch.CreateBinaryHttpRequest` prepares the same representation
from a committed outbox batch, including after an engine reopen. It refuses
conflicting transaction fields, malformed sources or timestamps, and
subjects, epochs, or changed lists that do not fit the event's entity and
action. Changed names identify top-level attributes, with `meta.<attribute>`
also allowed on Resource updates. The binary request preserves an explicit
JSON data media type compatible with UTF-8 in `Content-Type`. It rejects
events that contain both an object `data` and `data_base64`. It preserves
`dataschema` and scalar CloudEvent extensions in `ce-` headers without
retrieving URI-valued attributes. Preparing a request does not acknowledge
the batch. Valid context and payload timestamps may differ; neither is
rewritten.
If both transaction fields are absent, binary preparation does not add them.
If either is present, the payload and CloudEvent transaction IDs must both
match the committed batch ID.
Use `RegistryBinaryHttpEventSink` with a caller-owned HTTP client configured
with redirects disabled. The sink validates the entire batch and rejects
duplicate CloudEvent source/ID pairs or repeated lifecycle events for the
same entity before sending. A separate deprecation event is allowed. When
events from the same Registry supply payload timestamps, those timestamps
must denote the same instant; an omitted payload timestamp is allowed.
Delivery stops on the first non-success response.
`DeliverEventBatchesAsync` acknowledges the batch only after every event has
been accepted; receivers must deduplicate repeated event IDs.
Converting an existing Resource to or from a cross-reference reports the
Version changes at the source XIDs clients see, not merely the local
storage changes. Created and updated Version events carry the final
visible Version epochs. Target changes also produce events at direct
aliases, including when a target disappears or becomes visible again.
Events do not follow a second cross-reference hop.
A newly created dangling alias reports the Resource creation and Group
update but no fictitious Version. The first visible Versions generate
creation events at the source XIDs. See [W91](spec-feedback.md#remaining-core-and-http-conflicts).

`RegistryEventBatch.DeprecationTransitions` records whether each Group or
Resource deprecation object was set or changed, or removed, at commit time.
The map is keyed by CloudEvent ID and stored with the outbox batch, not in the
CloudEvent body. The OPC UA sink uses the captured transition to
inform the host's route resolver, which selects the native EventType even if a
later commit reverses the deprecation before delivery. The sink rejects a
deprecation event without a matching transition. Older batches without transition
metadata remain readable by the general outbox API, but the OPC UA sink cannot
deliver their deprecation events.

Server now selects lifecycle observations and delegates generic envelope,
precedence, changed-name coalescing and serialization to Core's
`RegistryInteractionEvents`. Normal default-pointer changes use
`RecordDefaultVersionChange`; unavailable projection knowledge remains unknown
rather than claiming a complete changed-name subset. `Seal()` prepares owning
structured CloudEvents before response/persistence preparation. Core event IDs
encode the `correlation:ordinal` bytes as standard Base64. Treat them as opaque.
A change to `modelsource` produces a `modelsource.updated` event. Compilation
produces `model.updated` only if the effective model changes. Replacing the
source with equivalent JSON does not itself produce either event.
Reapplying the same capabilities does not emit `capabilities.updated` or
list `capabilities` in the Registry update's `changed` names.
The OPC UA sink decodes those IDs to `EventId` bytes, so a client serializing
the native event obtains the same CloudEvent ID. A malformed or non-Base64 ID
is rejected before route resolution, and the batch remains pending. Existing
persisted IDs are not rewritten.
Before route resolution, the OPC UA sink requires a CloudEvents 1.0 envelope
and rejects binary-form data, conflicting transaction identities, and
inconsistent supplied payload timestamps. It does not
require payload timestamps to match the CloudEvent context time. Context times
on structured events may differ within the batch; each is converted to UTC
for OPC UA. When a context time is omitted or null, the sink uses the
payload time and rejects the event if neither supplies a usable time.
A structured event can omit both transaction fields; if either is present,
both must match the committed batch ID. Null CloudEvent context attributes
are treated as omitted.

Stored Documents participate in changed-name reporting despite living outside
metadata records. A default-pointer change includes the Resource's singular
Document attribute when either Version has stored content, including a
zero-byte Document; metadata-only and external-only Versions do not invent
that attribute. Replacing stored content with an external reference reports
both the removed Document attribute and the added URL attribute on the Version
and its default Resource projection. Event preparation uses presence metadata,
without loading Document bytes or generating spurious Version updates for a
pointer-only change.

The event review covers all 59 extracted `core/events.md` entries: 56 have
explicit implementation/test mappings and three are informative notation or
scope text. Core event context/limits have 33 cases per TFM; the complete
274-case Server suites, including lifecycle/deprecation/cascade and Document
event regressions, passed in native Windows x64 executables for net8.0 and
net10.0 with zero IL warnings. String collection assertions use TUnit's
explicit comparer overload rather than reflection-based structural comparison.
No event clause is release-qualified while the required platform matrix remains
incomplete.

Generated correlation IDs are compact lowercase GUIDs, so their response header
value equals Core's safely encoded `CorrelationHeaderValue`. Acknowledgement
accepts either GUID case and removes only the outbox record, never its lifetime
reservation. Lifecycle decisions, authorization, reservations, atomic publication
and delivery remain Server responsibilities. `OpcUaRegistryEventSink` adapts
committed batches but does not start a server or schedule delivery. The host
supplies AddressSpace routes, surviving notifiers and disclosure decisions.

## Standardized error contract

`ProblemCatalog` contains the 60 Core and six HTTP-binding error definitions
from the frozen catalog. Their numeric status, specification URI and English
title templates are checked directly against the pinned Markdown, independently
of the test fixture expectations. Standardized problems use the binding's
`application/json; charset=utf-8` representation with explicit type, title,
status, code and subject fields. Optional detail/source/instance fields remain
bounded. Nonempty `args` contains the actual title substitutions; `subject`
is not duplicated in args, and an empty args object is omitted.

For `<request_path>` errors the subject includes the incoming path base,
Registry mount and view suffix but not the query string. A `<request_url>`
uses the configured public root and Registry-relative request path, not
the incoming Host header. Entity XIDs remain Registry-relative. A generic
`bad_request` uses the disclosed `error_detail` in its title; an empty,
whitespace-only or sensitive explanation gets a nonempty fallback.

Authorization titles identify the subject. Size, timeout and processing
limits describe the failed operation without repeating a potentially long
path. Unknown policy errors use a generic title and omit private details.
If the diagnostic cannot be safely represented within its budget, the
adapter returns a fixed `error_contract` problem rather than quoting the
rejected input.

Registry metadata validation errors are contextualized at the owning entity
before returning from the engine. Meta guards identify the Meta XID; Version
validation identifies the Version, while compatibility/default/ancestry errors
identify the Resource. Epoch arguments preserve arbitrary-precision integers.
Unknown attributes, required attributes, model-default errors, Group
constraints, capability choices, Document representation conflicts and xrefs
carry their applicable catalog arguments. The Core query/value implementation
and public query interface are unchanged.

Explicit null removal of an existing required attribute without a default
reports `invalid_attribute`; missing creation/replacement values retain
`required_attribute_missing`, and required defaults still reset normally.
Nested object/map/array and Document-header mutations retain the same
distinction and atomic rollback. Model replacement preserves existing
Group/Resource singular names and classifies incompatible existing Version
metadata as `model_compliance_error`.
Prefer backward-compatible additions when replacing a model. Set
`RegistryEngineOptions.ApproveModelUpdate` to enforce the contracts of
deployed clients. Compare the current and proposed effective definitions,
including collections with no instances. For example, a host can require
every existing collection key to remain available. Returning `false` rejects
the whole request with `model_compliance_error`, including an update embedded
in a Registry write. Approval does not waive validation of stored data.
Without a policy, unused collections can be removed and replaced.

An overlay can declare `immutable: true` for `specversion` or an attribute
that Core already fixes, such as an entity ID or `xid`. Marking a field
`readonly` does not make it immutable. The compiler rejects immutable
extensions, writable fields such as `name` and `createdat`, and changing
server values such as `epoch`. A rejected update changes neither `/model`
nor `/modelsource`.

Use `RegistryEngineOptions.IsExtensionDisabled` for extension features the
host recognizes but cannot serve. Return `true` only for disabled features
at the given entity path and JSON Pointer. The engine rejects a completed
value, including a default, with `invalid_attribute` before commit. Removing
an optional value is allowed. Named and wildcard extensions with unknown
semantics remain ordinary metadata. An `any` value is opaque: keys inside
it are not separate extension attributes. Core feature checks and rules
for ignoring read-only input still apply independently.
For example, Message and Endpoint Groups admit vendor metadata through
their wildcard, including in the CloudEvents preset. That wildcard does
not extend to Message Versions. To enforce provider-specific authorization
rules within an Endpoint's protocol options, use
[`ApproveEndpointAuthorization`](endpoint-templates.md) before publication.

For embedded API descriptions, set `RegistryEngineOptions.ApproveApiDocument`
to inspect exact Version bytes before commit. Use a bounded parser for the
declared format and check examples and extensions as well as security schemes.
Describe how to authenticate without publishing passwords, tokens or private
keys. Return `false` to reject the whole transaction, even when format
validation is disabled. The callback can see retained Versions. It does not
fetch external Documents or review imported dependencies and aliases on
the publisher's behalf. With no callback the Registry does not screen for secrets.

Before the first WoT publication, replacing the composite model removes its
fixed `wotversionprofile` value if the new model does not declare it. Once a
WoT Version has been published, the profile cannot change, even after deleting
all visible Versions and reopening the store.

For an inline WoT document, the stored bytes are the original UTF-8 JSON
object token, including whitespace and escape spellings inside its braces.
Whitespace outside the token belongs to the metadata envelope. Assignment,
size checks and Incremental replay use the same bytes as storage, including
in nested batch writes. Use a raw body or Base64 when the document includes
leading or trailing whitespace that must also be preserved.

A Thing Description can change its `version.instance` major number without
changing its `wotid`. A declared `meta.compatibility` still applies. Supply
an `IRegistryResourceValidator` for the enabled JSON-LD compatibility mode.
The engine passes the pre-retention Versions to the validator and rejects a
definite violation before commit, even with `strictvalidation: false`.
An unsupported check does not establish compatibility.

HTTP errors whose specification subject is `request_path` retain the incoming
escaped path, including `PathBase` and the configured mount, but exclude the
query. Core XID subjects and `view_required` remain Registry-relative.
The distinction is attached to the error definition rather than blanket
prefixing every diagnostic.

The following distinctions are intentional corrections:

| Situation | Contract |
| --- | --- |
| Missing entity | `not_found`, 404 |
| Unknown modeled Group/Resource type | `unknown_group_type` / `unknown_resource_type`, 400 |
| Unsupported administrative API path | HTTP `api_not_found`, 404 |
| Unsupported method on a supported route | `action_not_supported`, 405 with the applicable Allow list |
| PATCH to an unsuffixed Document URL | HTTP `view_required`, 405 |
| Unsupported view indicator | Core `bad_view`, 400 |
| Multiple view indicators | Core `bad_request`, 400 |
| Disabled available-metadata category | `not_available`, 400 with that capability category as subject |
| Readonly entity/Meta/backend | `readonly`, 400; backend writes reject before storage access |
| Response cannot fit the bounded result | Core `too_large`, **406**, not 413 |
| Oversized request body, including chunked Document input | qualified `request_too_large`, 413 |
| Oversized request headers / target | qualified `request_headers_too_large` / `request_target_too_large`, 431 / 414 |
| Entity/schema/working-set/persistence policy quota | qualified `operation_limit`, 422; no response-size catalog claim |
| Read infrastructure failure or corrupt stored data | `data_retrieval_error`, 500, without storage details |
| Requested inline Document unavailable during write-response rendering | `data_retrieval_error`, 500; the staged write is not published |
| Unknown commit outcome | qualified `commit_outcome_unknown`, 503 and `xRegistry-commit-outcome: unknown` |
| Confirmed commit followed by cleanup failure | Original prepared success response; the host logs the cleanup failure |
| Uncommitted generation conflict followed by cleanup failure | qualified `conflict_cleanup_failed`, 500 and `xRegistry-commit-outcome: not-committed` |

Policy/authentication/cursor/request-limit/source-contract errors are explicitly
qualified as `urn:xregistry-dotnet:problem:<code>` rather than inventing
nonexistent Core catalog anchors. Standard and extension error responses use
the xRegistry HTTP binding's `application/json; charset=utf-8` media type.
For base64 Document input, the server validates the encoding and checks the
decoded byte count against the Document limit before allocating the decoded
buffer.
Missing Document-reference or metadata-obligation host policies are
not mislabeled as unsupported HTTP methods. Unknown host extension diagnostics
do not expose arbitrary exception messages or URLs.

The operation-limit classification changes only the reported policy error:
entity work, schema work, working-set and persistence quotas themselves are
unchanged. Query/result preparation limits retain the frozen shared evaluator's
existing `too_large` diagnostic and map to the catalog's 406 response.

Error paths preserve the trusted PublicRoot Link header. Method failures report
the route's supported methods, including HEAD/OPTIONS where applicable.
Successful committed interactions retain their event correlation header.
Rejected requests may carry an HTTP interaction ID, but do not publish an
outbox entry for that ID.
Typed/header decoding, header-name representation and prepared response
failures happen before persistence commit. After commit, transmission failure
aborts the response rather than falsely reporting rollback.

Header errors retain the actual header name. Values undergo the existing
single percent-decoding pass, accepting valid lowercase escapes and rejecting
invalid UTF-8/quoting as HTTP `header_error`. Identifier headers are not silently
discarded as readonly data: their binding identity checks still apply.
Document-form writes reject malformed or repeated `Content-Type` fields,
wildcards, and duplicate media type parameters before parsing the Document.
Version metadata writes apply the same media-type syntax to `contenttype`.
Malformed values are rejected as `invalid_attribute`; valid spelling is
preserved. Direct server Document writes check the supplied media type before
reading the stream or assigning a WoT Version.
Duplicate JSON members are `parsing_data`, with the request's subject, and
metadata-body requests reject extra Registry headers explicitly.

Error disclosure is finite: the separate error-body default is 32 KiB (minimum
1 KiB), dynamic argument/detail values are limited to 1,024 characters and
subjects to 2,048 characters. URL/credential-bearing diagnostics and oversized
argument values are withheld/redacted instead of copied into the response.
Subjects cannot introduce an exception-supplied foreign URL. If a host error
omits mandatory catalog arguments, or the configured error budget cannot
represent it, the adapter logs the infrastructure contract failure and emits a
small valid qualified `error_contract` problem with status 500. It does not
silently substitute a malformed standardized problem or an empty success.

The frozen prose has a few local inconsistencies: HTTP capability update text
links unknown keys to generic `capability_error`, while Core's more specific
update rules require `capability_unknown`; the implementation uses the specific
Core rule. Both unknown and non-inlineable inline selectors return Core
`bad_inline`. The `server_busy` catalog has numeric status 503 with an
inconsistent reason phrase; HTTP uses numeric 503 and the normal server reason
phrase.

This is bounded error-contract closure, not an all-condition conformance claim.
All 66 catalog definitions are represented, but not all 66 have independent
live condition vectors. Exotic conditional/dynamic XID attribute failures may
still use contextual `invalid_attribute` rather than `malformed_xid`.
Repeated-filter diagnostics preserve the effective ordered filter values
joined as an OR set; the frozen shared evaluator does not expose a failing
branch index. Errors rejected by Kestrel before the mapped delegate (invalid
HTTP framing or request-line syntax) remain host-level responses. Host-specific
extension families, alternate transports and the full clause-ledger review
remain outside this closure.

## Current boundaries and profile

`RegistryLimits` bounds JSON bytes/depth/nodes/numeric work, each Document,
prepared responses and headers, query length, entity work, aggregate loaded
metadata/content, concurrent operations, and external validation/compilation
time and concurrency. Metadata writes and reads of persisted metadata use the
configured JSON depth limit. `RegistryHttpOptions.RequestTimeout` additionally bounds
the complete HTTP request/body/response lifetime. `RequestTimeProvider`
supplies the deadline clock and defaults to `TimeProvider.System`.
A read-only backend rejects
writes before snapshot/payload access. The engine authorizes the initial action
before reading a Document and authorizes affected entities and lifecycle effects
before persistence preparation. A WoT Document can determine its target Version
ID, so the engine may read its bounded bytes before authorizing that Version.
The engine authorizes the Version before using its retained metadata.

After a successful commit, a lost response is not evidence of rollback.
An ordinary generation conflict is 503 without publication. If persistence or
engine cleanup also fails, the adapter logs the conflict and each attached
cleanup exception, then returns a qualified 500 problem with
`xRegistry-commit-outcome: not-committed`. The caller must not automatically
retry. Cleanup entries use the `RegistryCleanupFailure` log event and identify
the failing cleanup key. Logging stops after 128 exception nodes or cleanup
entries and emits `RegistryCleanupLogLimit` if more remain. The response does
not include the exception details. When a validation error, rejected
request-scope authorization, timeout, client cancellation or connection reset
has an attached cleanup failure, `RegistryFailureWithCleanup` logs the primary
exception and `RegistryCleanupFailure` logs each attached failure. The original
HTTP error or disconnect behavior is unchanged. Neither event is emitted for
those conditions when no cleanup failure is attached.

Unknown commit outcomes are explicit 503 problems with
`xRegistry-commit-outcome: unknown`.
When cleanup fails after a confirmed mutation, the adapter logs the failure
and sends the prepared status, headers, transaction ID and body. Cleanup
does not undo a commit. If a backend reports a confirmed commit without
preparing a mutation response, the adapter reports `commit_cleanup_failed`
with `xRegistry-commit-outcome: committed` instead of inventing a result.
If response transmission fails after execution, the
adapter aborts the response rather than reporting an uncommitted mutation.
Problem details are written explicitly, independently of the metadata codec,
using the standardized contract and qualification boundaries above.

The following remain outside this implemented profile and are not advertised:
host-wide well-known discovery and federation resolution. A Resource with a
Document URL returns the required **303 See Other**, an empty body and Location
when its Document is requested (frozen HTTP lines 1940-1946), subject to the
explicit host URL policy. No normative `proxyurl` attribute or mandatory proxy
fetch was identified, so no new proxy semantics or automatic network fetch
is implemented. Ordinary domain/IRI metadata is not fetch authorization.
The durable adapter and
file-backed engine restart integration are implemented in Storage.File.
Production authorization, principal-host/bridge composition, crash-recovery
qualification, and complete clause-ledger review are separate integration and
evidence responsibilities tracked in the [roadmap](roadmap.md). No cross-registry transaction, remote prepare,
or automatic mutation replay is required or claimed.

## Reproducible verification

Run each new test project explicitly; no root solution/configuration edits are
required:

```powershell
dotnet run --project tests\XRegistry.Server.Tests\XRegistry.Server.Tests.csproj -f net8.0
dotnet run --project tests\XRegistry.Server.Tests\XRegistry.Server.Tests.csproj -f net10.0
dotnet run --project tests\XRegistry.AspNetCore.Tests\XRegistry.AspNetCore.Tests.csproj -f net8.0
dotnet run --project tests\XRegistry.AspNetCore.Tests\XRegistry.AspNetCore.Tests.csproj -f net10.0

$env:PATH = 'C:\Program Files (x86)\Microsoft Visual Studio\Installer;' + $env:PATH
dotnet publish tests\XRegistry.AspNetCore.Tests\NativeSmoke\NativeSmoke.csproj -c Release -f net10.0 -r win-x64
& .\tests\XRegistry.AspNetCore.Tests\NativeSmoke\bin\Release\net10.0\win-x64\publish\NativeSmoke.exe
```

The native smoke is a separate explicit loopback-only test host using the pinned
Schema model, not a production security bypass or principal sample application.
