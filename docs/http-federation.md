# Live HTTP federation source

`HttpFederationReadSource` adapts an explicitly selected HTTP Registry to
`IFederationReadSource`; it does not introduce a new HTTP wire API or treat a
catalog as permission to connect. The source owns an origin-isolated
`XRegistryHttpClient`, a finite session deadline and cumulative request,
object, byte, result and traversal budgets. One session permits one active
read rather than silently queueing unbounded work.

Retain `LastCapture` after each read. It identifies the request, selected
root, Core version, result XID and any requested Publication digest. Use
`ObservationStart` and `ObservationCount` to find that read's responses
in `Observations`, separate from bootstrap. `VersionXids` lists the
Versions in the completed result, including projected API defaults,
paginated collections and nested exports. It excludes unselected entries,
navigation links and fields inside opaque domain data. A `200` followed by an
interrupted body is incomplete. Check `IsComplete` before using the result
and `Failure` for a translated error. Cancellation does not fabricate a
Federation error. Keep these records private: request URLs and selectors
can contain protected data.

The overload accepting `FederationReadBudget` shares its counters with a larger
composition or catalog-selection operation, including bootstrap. Supply no
source options or use the exact `budget.Limits` instance in those options;
conflicting limits fail before allocating a client or contacting the source.
The Bridge's HTTP source factory uses this overload rather than resetting
request and byte counts for each upstream.

```csharp
using XRegistry.Federation;

using var source = await HttpFederationReadSource.OpenAsync(
    new Uri("https://registry.example/services/xreg/"),
    cancellationToken: cancellation);
var result = await source.ReadAsync(new(
    FederationOperation.Entity,
    "/documents/main/assets/item",
    representation: FederationRepresentation.ApiView), cancellation);
```

Bootstrap requests the advertised path without adding or collapsing trailing
slashes. Without a root assertion, the verified response URL after permitted
redirects supplies the base for later requests. Root assertions must agree
exactly after reference resolution, including escape spelling and explicit
ports. Bootstrap verifies the returned `specversion` before interpreting the model.
This baseline supports `1.0-rc4`. It keeps the effective model and available
model source distinct, validates their consistency, and interprets only
enabled capabilities. An empty `modelsource` object means no source was
supplied. The reader retains that object as returned and uses the separately
retrieved effective model to interpret the Registry. It never fetches external
model includes through an ambient resolver. A missing optional capabilities API, including a generic
`404` from a static endpoint, provides no positive flag evidence.
`HasCapabilitiesEvidence` is false, and an explicit capabilities read fails
rather than inventing a complete map. Unfiltered collection reads can still
apply labels locally without that API. A serving `xregistry-root` Link
cannot change the selected origin or include user information, even an
empty user-information field. The same restriction applies to configured
origins and continuation links, before credentials are requested.
`CanFollowRegistryLink` also applies to root assertions, including those
on later pages. The resolved root must match the effective root response
URL exactly. A different trailing slash or percent encoding does not prove
that the same view is served. Policy denial returns `policy_denied`;
an unverified relocation returns `unsupported_operation` without a retry.
Core requires `specversion` to be a nonempty string. Missing, empty and
non-string values return `invalid_package`; unrecognized nonempty strings
return `unsupported_version` before any model request.
When enabled `flags` are supplied, they must be `null` or an array of
strings. Unknown flag names are retained without enabling operations the
reader does not support.
When `available` is present, it must be an object with distinct API names
under case-insensitive comparison. Each entry must be an object, and its
`mutable` value must be Boolean if supplied. Invalid declarations stop
bootstrap before optional API requests.

When Model Source contains includes, callers may supply an explicitly authorized
`HttpFederationReadOptions.ModelResolver`. Its returned documents consume the
same source-session request/object/byte/work limits, and it must impose its own
synchronous I/O deadline. Model include and Resource import chains honor the
session depth limit as well as the model compiler's own limits. Without that
resolver, a valid unresolved model is `UnsupportedOperation`, not malformed
Registry data. Comparing the compiled and advertised effective models also
consumes the session's work budget. Source and effective-model
consistency checks still apply after resolution.
If the advertised `/modelsource` API reports that it is unavailable and
the Registry advertises the `inline` flag, bootstrap requests
`?inline=modelsource` once. If inlining is not advertised, explicitly
unsupported, or returns a consistent root without Model Source, the reader
can recover Model Source from an advertised `/export` root. The
result must retain the Registry identity and any observed root epoch and
supply the requested field. The reader does not follow export navigation or
claim a complete Registry capture. Authorization denials or inconsistent
responses stop recovery.
The exact Core `not_available` problem on a `400` counts as an unavailable
Model Source when its subject is absent or names `modelsource`. A foreign
problem URI or a different subject does not trigger recovery.

`ReadExportAsync` explicitly reads the advertised `/export` endpoint. It
checks the returned Registry against bootstrap and validates and rebases
inlined document-view navigation into the result envelope. It leaves
uninlined URLs untouched, fetches no linked entities or Documents, and
does not claim completeness or an immutable snapshot.
In both exports and ordinary document views, a local pointer to an omitted
collection, Meta entity, or default Version is inconsistent.
An alias's document-view Meta must not contain its target's state, such as
labels, epoch, or default Version attributes.

## Reads and ownership

For live Document reads, the reader checks the owning Resource's Meta before
and after acquisition. A one-hop alias retains the requested Version ID even
if the target has a different default. An alias-facing `If-Match` validator
cannot move to the target. Without supplier evidence, otherwise successful
bytes or locators report `unsupported_operation`. A verified Publication
uses its retained ownership evidence instead.

All typed paths retain the selected Registry mount prefix and exact IDs.
Core XIDs are relative URI paths. The source accepts ordinary or percent-escaped
Core ID segments, decodes them exactly once for ordinal identity comparison, and
retains the original source `xid`/navigation spelling. Legal `:` and `@` IDs are
not rejected merely because HTTP serialized `%3A` or `%40`. Encoded separators,
invalid UTF-8 and values requiring a second decode remain invalid.

Document-bearing Resource/Version metadata uses `$details`; metadata-only
Resource types use the unsuffixed API, and Document reads for those types fail
before dispatch. Meta, Group, Registry and collection URLs do not acquire a
`$details` suffix.

Default-Document capture reads Resource Meta, records `defaultversionid`,
reads that explicit Version, then checks that the default-selection metadata
has not changed. A local `xref` is checked against the same compiled Resource
type and follows at most one hop. A `303` external-Document response must have
an empty body and a Location matching the selected Version's domain URL.
It becomes an **unfetched external descriptor**, never an implicit outbound
request or a successful empty Document.
Unchanged Meta does not establish unchanged Version bytes. Ordinary live
reads do not download each representation twice. To recheck raw bytes,
call `ReadDocumentIfMatchAsync` with the selected Version XID and its
strong raw-response ETag under the same authorization and negotiation.
Even a successful recheck does not establish a Registry-wide snapshot.

Set `HttpFederationReadOptions.RecheckLiveCapture` to repeat a successful
multi-request live read once before returning it. Both passes use the
same authorization policy, deadline and budgets. The reader compares each
response URI, ETag, media type and decoded body in order. Even a formatting
change or a new opaque page URL can prevent confirmation. The extra pass
is off by default because it repeats network reads and charges work for
each body byte. It does not retry failed operations or replace Publication
verification.
When both the redirect and the Version details report an epoch, those epochs
must agree even if the external URL has not changed.
If the Version details reports `isdefault`, it must be a Boolean consistent
with the redirect header and with any selection made through Resource Meta.
A raw `200` response carrying both bytes and a Core external Document URL
header is inconsistent; the reader neither returns the bytes nor follows
the URL.
When an exact Version's raw `200` response includes `Content-Location`,
that field must identify the same raw Version within the selected Registry.
The reader checks it without following it.
If a raw `200` or `303` response supplies `xRegistry-self`, the reader checks
that it is an absolute URL identifying the same Version in the selected
Registry. Both the raw and `$details` forms identify that Version; neither is
followed.
If `Content-Disposition` is present, its `filename` must be the exact Core
Resource ID, not its Version ID. It is not used as a filesystem path.

Returned metadata, Document bytes and external descriptors are independently
owned. A zero-byte Document remains present. Source disposal does not invalidate
already returned results. This capture adapter materializes Documents within
its finite single-object budget; use the lower-level HTTP client when streaming
larger content without materializing a federation result.

The default representation is Core document view. The adapter appends `$doc`
to the path without requiring an advertised flag. API view is explicit. The adapter
checks document-view navigation and rebases only model-known navigation
pointers when wrapping entities in the abstract result envelope. Arbitrary
Document bytes, domain URL attributes and user strings are not rewritten.
An ignored flag yielding API URLs cannot masquerade as document-view pointers.

## Exact API-Version acquisition

`ApiRegistryDocumentAcquirer.AcquireAsync` takes one caller-authorized
`IFederationReadSource`, an exact API Version XID and a shared read budget.
It verifies the captured model's API Group and document-bearing Resource,
reads Version metadata, then acquires that exact Version's bytes. It does
not inspect a mutable default, resolve aliases, retrieve dependencies or
invoke an API.

```csharp
var budget = new FederationReadBudget();
using var source = await HttpFederationReadSource.OpenAsync(
    registryRoot, transportOptions, new() { Limits = budget.Limits },
    budget, cancellation);
var acquired = await ApiRegistryDocumentAcquirer.AcquireAsync(
    source, "/apigroups/team/apis/telemetry/versions/1", budget,
    cancellationToken: cancellation);
```

The result retains the exact Version XID, complete authored format identifier,
computed SHA-256 digest, source context and independently owned Document.
The Document's media type, declared base and original retrieval location remain
separate; no base is inferred from an XID or namespace. An HTTP source captures
its retrieval URL as `Document.Origin`. A consumer passes that URL, or the
applicable native-language base, explicitly to its operation resolver.
Acquisition does not normalize format spelling or establish language validity.

Missing or denied Versions, unauthorized external descriptors, wrong identities and changed
source/model/resolution-owner captures fail without another Version or source.
Metadata and acquired bytes consume cumulative request, object, byte and work
budgets; hashing and output also have finite bounds. Repeated calls cannot
reset a supplied budget. Cancellation propagates.

`AcquireDefaultAsync` accepts an API Resource XID. It reads Resource Meta,
captures Core's `defaultversionid`, acquires that exact Version, then reads
Meta again. It follows a sticky or prerelease default without applying SemVer
selection. An invalid default Version ID is rejected before any Version read.
An observed default change produces `InconsistentSnapshot`; a
missing selected Version fails without choosing a replacement. Aliases must
identify the same compiled Resource type in the selected local source.
One local `xref` is followed; chains, wrong-type and nonlocal targets fail
before Version acquisition. The result identifies the target's exact Version
and retains its Document origin rather than inventing an alias retrieval URL.

Both Meta reads and exact-Version acquisition use the same captured source
and cumulative budget. Exhaustion before the final Meta check is a failure,
not an unchecked success. These observations do not eliminate ABA changes
or establish a transaction across live HTTP reads.
For an alias, the target default and original alias mapping are both rechecked.
Retargeting or removing the alias during acquisition fails without reading
the new target or returning previously acquired bytes.

The live HTTP workflow publishes two API Versions, acquires the older exact
Version after the default changes, verifies the current and sticky Core
defaults, and selects the retained OpenAPI operation after
closing both source and host. Without an authorized dependency resolver,
its relative Path Item `$ref` produces `Indeterminate`. With one, the resolver
receives the absolute dependency URL resolved against the captured retrieval
origin; the selected operation reports that dependency's URI. The entry
Document and supplied dependency bytes remain separate.
This does not freeze unversioned dependencies or qualify full API language validation.

When relocating an entry, publish its dependencies at the destination and
resolve each relative reference against the entry's new retrieval URL.
For example, from `/apigroups/g/apis/entry/versions/1`, the relative path
`../../operations/versions/1` selects an exact dependency Version in the
same Group. `../../operations` follows that Resource's current default.
Reacquire the entry and check the selected operation and its supplying URL
after moving it. An unchanged entry digest alone cannot establish either.

### Authorized external API Documents

Both acquisition methods accept an optional `resolveExternal` callback.
Acquisition checks the external descriptor against the selected Version's
`apiurl`, resolves a relative URL only against its captured absolute base,
and rejects local bytes that contradict a declared external URL. Embedded
credentials and fragment-bearing retrieval URLs are rejected. A valid
descriptor remains `Unavailable` without a resolver and causes no outbound
retrieval.

The callback owns transport authorization, redirects and bounded I/O.
Disable automatic redirects. Authorize each destination before sending
the request, including any local or private address. Start a new request
with credentials selected for that destination; do not copy authorization
headers or cookies from the previous origin. Bound the whole redirect chain
by request count, byte limits and a shared deadline. The callback
returns independently owned `FederationDocument` bytes with an absolute
effective retrieval `Origin`, including any approved redirect, or null when
the Document cannot be acquired. Cancellation stops waiting for an
asynchronous resolver; its late result is discarded. Missing bytes, denied
policy, contradictory media types, and missing effective origins fail
explicitly. Media type
comparison ignores parameter order and the case of names and `charset`
values. Other parameter values must match exactly after unquoting.
Malformed declarations and repeated parameter names are rejected even if
the metadata and retrieved media type strings are identical. The effective
origin supplies the document base unless the reader supplies an absolute
base. An embedded document likewise uses its retained retrieval origin when
no explicit base was captured. The Registry source context remains separate
from the external retrieval location.

For nested OpenAPI, Swagger, OpenRPC, and WSDL references, a
`ResolveWithContentTypesAsync` callback can return the final URL in
`ApiOperationDependencyDocument.EffectiveUri`.
Relative references in that dependency then use the final URL rather than
the requested URL. The callback must authorize each redirect.
OpenRPC dependencies must be JSON. WSDL imports, includes, and WSDL 2.0
schema dependencies use XML media types and supported character encodings.
When WSDL 2.0 description and schema lookups resolve to the same final URL,
the resolver reuses matching XML and rejects conflicting XML, including
when one lookup selects a fragment. Each distinct requested location still
goes through the callback. WSDL 1.1 imports and WSDL 2.0 description imports and includes
also distinguish requested locations from final URLs: an earlier redirect
does not authorize a later direct reference to its destination.
On cancellation or deadline expiry, WSDL resolution stops waiting for an
unfinished callback and does not request more dependencies. The callback
must still honor cancellation to stop its own I/O.
OpenAPI, Swagger, and OpenRPC also use the final URL to detect repeated
references to the same fragment in an active resolution chain. If two
authorized requests yield different bytes or disagree on JSON versus YAML
for the same final URL, resolution reports `dependency.inconsistent`.
Dependency byte limits are checked before comparing representations.

When an authorized resolver is present, acquisition validates any declared
`size` and `sha256` as a pair and checks the declared size against object and
result limits before invoking the resolver. It compares both the retrieved
byte count and SHA-256 with that pair before returning the Document. A mismatch
is `IntegrityError`. A descriptor without the pair remains retrievable, but
does not provide this integrity check.

Descriptor parsing and one callback invocation consume the shared object,
request, byte and work budgets; acquired bytes and hashing use those same
counters. After external retrieval, mutable captures reread the selected
Version metadata. If the metadata changes or is no longer available, acquisition
reports `InconsistentSnapshot`. Default and alias rechecks still run after
external retrieval.
Callback cancellation propagates, and a changed captured model/context/owner
fails before bytes are returned. The callback must bound its own allocations
and synchronous I/O because acquisition can check returned bytes only after
the callback completes.

The external HTTP workflow registers an authorized entry URL without fetching
it, observes the unfetched descriptor, then explicitly retrieves the entry
through an approved redirect. After source and host disposal, OpenAPI relative
dependency resolution uses the effective retrieval URL rather than the
original URL or Core XID. This does not capture dependencies, certify the
external content as immutable or supply an ambient HTTP resolver.

## Collections and errors

Collection capture follows every necessary opaque `next` link, even if
`pagination` was advertised false. Initial query flags are not appended to
subsequent links. The shared client validates each continuation's exact
origin/root before credentials or dispatch; percent-encoded cursors and
path segments retain their wire spelling.

Literal label selection is applied locally after complete unfiltered
enumeration. It needs no filter support and does not infer wildcard or
normalization semantics. Later-page failures, duplicate IDs, changing totals,
wrong XIDs and competing next links cannot produce a first-page success.
Zero complete matches produce `NotFound`; multiple matches produce `Ambiguous`.

Document-view Resource selection uses the declared default Version's inlined
metadata. If that metadata is not included, selection acquires only Resource
metadata (never domain bytes) and checks it against any already captured default
ID. It preserves the requested document-view result rather than leaking the API
projection used for selection. Consumed duplicate/case-colliding identities and
wrong typed paths cannot be hidden by local shadowing.

`ResourceFederationResolver` retains each consumed source's context and enabled
resolution owner for the whole composition operation, not just for individual
callbacks. A change between a Resource probe and its Version read fails before
another read is dispatched. Complete collection and unique-label results also
recheck every consumed source, so an earlier capture cannot silently switch
while a later source is read. These checks detect observed contract violations;
they do not turn a live HTTP source into an immutable snapshot.

`FederationException` retains the original `HttpStatusCode` even if an error
body cannot be read or parsed. When a Core error object is available, the
exception also retains it as `HttpProblemDetails`. That object is untrusted
source data, not safe diagnostic output for another caller.
Only recognized Core problem types are copied to `Diagnostic`. A custom
type URI can itself contain private data and stays in the original problem.
When available, `HttpTransactionId` preserves the opaque response correlation
ID from `xRegistry-txid` or the problem's `txid`. If both are present they must
match exactly. Malformed or conflicting IDs set `HasInvalidHttpTransactionId`
without changing the original rejection, and no ambiguous ID is returned.
Body integrity and federation read-budget failures also retain the status
of the response being read, including when a Document's `Content-Length`
exceeds the budget before the body is opened. An unsupported or disabled content coding
reports `unsupported_operation` without returning Document bytes.
Malformed or repeated `Content-Type` on Registry metadata reports
`invalid_package`, even if the body contains valid JSON. This includes media
ranges and repeated parameter names, which are compared without regard to case.
An ambiguous `Content-Type` also prevents an error response from supplying
problem details or a body transaction ID. Authentication and precondition
failure status codes retain their meaning.
An HTTP `200` with malformed metadata JSON reports `invalid_package`
and retains the `200` status.
`api_not_found` is an unavailable operation, not a missing entity; an ambiguous
generic 404 is not interpreted as an empty collection. Authentication,
authorization and redirect-policy failures never cause a source fallback.
The reader matches Core problem type URIs exactly. An unrelated problem URI
with the same final text does not establish a missing entity, unavailable
API, or unsupported Core version. It reads problem objects from
`application/json` and `+json` media types, not JSON sequences.
The Core `cannot_doc_xref` problem reports `unsupported_operation`. The
reader preserves the source's problem details rather than retrying the alias
Version or its collection in another view.
Direct and inlined Resource and Meta document views that expose `xref`
must retain their source XIDs and name a local Resource of the same model
type. The reader does not follow that reference or accept inlined target
Versions.
A document-view `self` pointer must identify the entity at its actual
position in the response. A pointer to another entity produces
`inconsistent_snapshot`.
In API view, a supplied Resource or Version `self` must be an absolute
HTTP URL. It uses `$details` for document-bearing types and omits the
suffix for metadata-only types. The reader does not follow `self`.
Label selection also checks document-view navigation on nonmatching
members before returning a unique result.
For Resource label selection, a supplied default Version ID must be a
valid Core ID. Inlined Version `isdefault` markers must agree with the
captured default, and a projected default cannot claim `isdefault: false`.
When an inlined alias needs API-view metadata for label selection, the
reader rechecks the alias's `xref` before accepting the projection. A
changed target produces `inconsistent_snapshot`; the reader does not
follow the new target.
The reader decodes fragment escapes before rebasing included navigation
pointers. Links for included collection maps, `meta`, and the default
Version must identify those exact targets. Uninlined navigation URLs are
preserved as supplied.
Inlined collections must be maps keyed by valid Core IDs that are unique
without regard to case. A supplied collection count must be an unsigned
integer and match the inlined map. A supplied inlined `xid`, Group or
Resource ID, or `versionid` must match the entity's position in the Registry
hierarchy. The reader also checks supplied IDs on API-view entities and
collection members before using their metadata.
For API-view Resources and Versions, the required `self` URL must identify
the selected entity and use `$details` only for document-bearing types.
The URL can use a different public origin and mount and is not fetched.
A `401` or `403` still produces `policy_denied` when its JSON problem body
cannot be read or parsed. The exception retains the status and the underlying
failure. The reader does not decode non-JSON error bodies or interpret links
on authorization denials.
An unsolicited `206` reports `inconsistent_snapshot` without interpreting
its partial representation as error details. A `412` reports
`inconsistent_snapshot` even when its problem body cannot be parsed as JSON.
A successful response with `Content-Range` also reports
`inconsistent_snapshot` rather than accepting a byte range as a complete
representation. Collection pages can use other `2xx` statuses if they
return a complete collection object and valid pagination metadata.
The reader records validators but does not cache response bodies or send
cache revalidation requests. A `304` therefore reports `inconsistent_snapshot`,
even if an earlier read of the same URL recorded an ETag.

## Capture evidence and limits

`Context.IsImmutable` is false and `Context.Revision` is null. `Observations`
records each selected representation's URI, status, retrieval time, ETag,
Last-Modified, Expires, Vary, content coding, and cache policy, separately from
Core IDs. Expiry is recorded per response; malformed or repeated `Expires`
fields are treated as already expired. It neither controls pagination
traversal nor turns a live observation into an immutable snapshot.
The reader does not turn a root epoch or ETag into a recursive Registry pin.
`RequireImmutableSnapshot` fails before contacting an ordinary HTTP source.

These are **best-effort live observations**, not a transaction across URLs.
Each observation records its own response header `TransactionId`, if valid,
or marks a malformed header with `HasInvalidTransactionId`. It does not
read the response body or use the ID as a revision or a cache validator.
Default-selection checks catch an observed race but cannot eliminate ABA
changes or prove a global snapshot.

`ReadDocumentIfMatchAsync` sends a caller-supplied strong ETag to one exact
Version's raw Document URL. The caller must use a tag from that same
representation, with the same authorization and content negotiation.
A successful response must confirm the same strong ETag before its bytes
are accepted. A failed precondition, missing or different tag, or redirect
returns `inconsistent_snapshot`; there is no fallback or retry.

For an independently selected Publication projection,
`ReadVerifiedPublicationDocumentAsync` checks the Registry ID and compares any
retained Model and Model Source to the HTTP bootstrap representations before
requesting the Document. It then verifies the exact Version's bytes against
the retained length and SHA-256 digest. If the captured Version declares a
media type, the HTTP response must report an equivalent `Content-Type`.
If both the capture and response supply a Version epoch, they must match
as exact unsigned integers, including values larger than 64 bits.
Media type, parameter names, and charset values are case-insensitive;
other parameter values are compared exactly after decoding quoted strings.
It preserves the manifest's original Document base and the observed HTTP
retrieval URI. It does not open a channel, fetch an external Document
reference, or certify the rest of the projected Registry.
If the capture declares an external Document URL for that Version, the
verified local-byte read stops before requesting the Document.
For an exact Version addressed through a retained alias, the reader checks
one alias hop and reads the requested Version on the captured target. The
target's current default does not affect that exact read.
`ReadVerifiedPublicationDefaultDocumentAsync` selects the exact Version
from the retained Resource Meta, checks projected Meta before and after the
Document read, and rejects a different default. For a retained one-hop alias,
it checks both the alias and target Meta before and after the read. It never
uses a projected URL to choose the Version or follows a second alias.
If Meta disappears after the read, or the Document response reports
`isdefault: false`, the reader returns `inconsistent_snapshot`. An
authorization denial during the recheck remains `policy_denied`.

`ReadVerifiedPublicationVersionAsync` checks the same Registry and model
context, then compares the exact Version's retained attributes with its
HTTP metadata. It validates response-local navigation, rejects unsolicited
inline Documents, and does not fetch the raw Document.
`ReadVerifiedPublicationMetaAsync` compares retained Resource Meta attributes
without following `defaultversionurl` or reading the default Version. A
projection cannot introduce, remove, or change a default Version ID or alias.
`ReadVerifiedPublicationEntityAsync` also supports standalone Registry,
Group, and Resource metadata. It checks retained attributes without requiring
descendant collections or accepting unsolicited inline entities. Root
capabilities may differ by binding; model evidence is checked separately
against the HTTP bootstrap representations.
`ReadVerifiedPublicationVersionsAsync` reads every page of one Resource's
Version collection and checks its exact membership and retained member
attributes. It requires a retained Version map and does not fetch Documents.
`ReadVerifiedPublicationCollectionAsync` also supports Group and Resource
collections. It compares retained member attributes without requiring
descendant maps or their navigation and counters in a non-inlined response.
Unexpected inline entities or Documents are rejected.

`ReadVerifiedPublicationExportAsync` compares the advertised `/export` with
the retained graph. It checks model-defined collection membership, retained
attributes, document-view pointers, and the length, SHA-256 digest, and access
policy of each supplied inline Document. Inline JSON must preserve its pinned
token bytes; reserialized JSON with different bytes cannot prove exact content.
An associated Version without a retained external URL must include its
Document in the export. Every manifest Document association must identify
a document-bearing Version in the retained graph.
Verified metadata and export reads reject added, removed, or changed
external Document URLs. The reader does not follow those references or
establish that other URLs serve the same graph.

Shared caching, conditional cache revalidation, range assembly, and
cross-origin redirect acquisition are unsupported. Model Source bootstrap
can use the advertised fallbacks described above; ordinary reads do not
switch to an export. Unrequested `304` and `206` responses
fail explicitly rather than being combined with earlier bytes.
If the transport interrupts a response body or cannot obtain the selected
collection continuation, the reader reports `inconsistent_snapshot`
without returning a partial result or restarting the capture.
A default Document read rechecks Resource Meta after fetching the explicit
Version. If Meta changes, even with the same default Version ID, the reader
does not return the Document.
Resource Meta must supply a literal Core `defaultversionid`, not a URL
segment. The reader escapes the ID when constructing the Version URL.
When API-view Resource metadata supplies `Content-Location`, the reader
checks that it names the exact projected Version within the selected
Registry. The reader does not follow that header.
When a Document response supplies Core XID, Resource ID, or Version ID
headers, the reader decodes and checks them against the exact selection
before accepting bytes or verifying an external Document redirect.
If `xRegistry-isdefault` is supplied, it must be `true` or `false`. A
response for a Version selected through Resource Meta cannot report `false`.
A raw response may omit `Content-Type`. When supplied, it must be a
single concrete media type with no repeated parameter names.
A supplied Core Document URL header on a `303` must also match `Location`
exactly after header decoding. A mismatch fails before fetching Version
metadata or contacting the external destination.
Missing, repeated, malformed, or credential-bearing `Location` values
also fail before the Version metadata read, retaining the `303` status.

Set `HttpFederationReadOptions.FollowSameRegistryRedirects` to
follow read redirects within the selected origin and mount.
The reader checks each target before requesting credentials, bounds traversal,
and still verifies the selected XID. This also applies to collection pages:
the reader resolves each `next` link against the page that returned it,
after redirects. `HttpFederationReadOptions.CanFollowRegistryLink` can reject
an otherwise permitted redirect or `next` target before credential lookup
or dispatch. It does not expand the configured origin or mount.
Raw Document reads retain the final response URI as their
origin. A Document `303` is verified as a Core external reference and
never followed, even if its destination is within the selected mount.
Set `HttpFederationReadOptions.CanReferenceExternalDocument` to filter these
descriptors. The policy receives the original URL reference and the actual
response URI after the reference matches Version metadata. A denial returns
`policy_denied`; admission does not authorize later retrieval.
An HTTP page request timeout reports `unavailable` before or during body
capture, including on a continuation. An interrupted byte stream is not a
complete page. Caller cancellation still propagates as cancellation.
Conflicting member IDs across pages also produce `inconsistent_snapshot`,
including IDs that differ only by case. A case collision within one page
makes that page invalid (`invalid_package`).
Malformed HTTP `Link` metadata also produces `invalid_package` and retains
the response status. The reader does not follow a malformed continuation.
A `next` link that resolves to an already requested page is rejected with
`limit_exceeded` before the reader sends another request.
Relative `next` links resolve against the request URI of the page that
advertised them. The reader preserves the supplied query and does not
reattach parameters from the initial request or add a view suffix to the link.
If a pagination link advertises a total `count`, including on a `self` link,
the total must stay the same wherever it is declared and match the number of
members collected by the final page.
After collecting the pages, the reader writes the merged response one member
at a time under a single result byte limit. It does not return a partial
collection if that limit is exceeded.
When a `self` or `next` link declares an `offset`, it must match the
zero-based start of the current or next page, respectively. A gap or overlap
invalidates the capture, and the reader does not follow a `next` link with
a conflicting offset.
The reader checks that `first`, `prev`, and `last` offsets agree with their
positions in the sequence. An advertised `last` offset must remain stable
and match the final page's start, even if that page omits it. A page
advertised at a record offset must contain at least one record. An empty
intermediate page can advertise an offset for a nonempty continuation. A declared
`limit` must remain stable and bound the number of records on each page,
even if it is first declared later.
Pagination links in a page that use the same opaque reference share its
advertised offset. The reader checks the offset against every pagination
relation for that reference before following `next`.
If label selection needs metadata for a member already observed in the
collection, a missing member or transient request failure also produces
`inconsistent_snapshot`. An authorization denial remains `policy_denied`.
The same distinction applies when rechecking an observed alias or retrieving
the Version metadata needed to verify an observed external Document redirect.
If an alias target reports `not_found`, the reader rechecks the alias before
returning that result. A changed alias produces `inconsistent_snapshot`
without following the new target.

Real Kestrel tests cover the public source seam, both TFMs, default/explicit
Documents, metadata-only types, aliases, independent result lifetimes, opaque
multi-page selection, typed errors, view handling and cumulative request limits.
That is not full federation or native-platform qualification.
