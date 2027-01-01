# Catalog publication rules

The Server validates Registry-of-Registries description metadata **before
publication**, after Core metadata completion. A Resource model opts in by
setting `modelcompatiblewith` to the exact, case-sensitive identity
`https://xregistry.io/xreg/domains/registry/specs/model.json`
(`RegistryDomainRules.CatalogModelUri`). Collection or attribute spelling alone
does not opt in, and a Group-level annotation does not select Resource rules.

The pinned Registry model source does not contain this annotation.
`BuiltInRegistryModels.LoadSource`, `OpenSource`, `Compile`, and `CompileAll`
do not silently add it. Trusted server hosts can choose
`BuiltInRegistryModels.CompileForServer(RegistryModelKind.Registry)` or
`BuiltInRegistryModels.CompileAllForServer()`. These explicit presets annotate
a detached copy of the packaged Registry source. The composite preset retains
the packaged includes and imports; it does not flatten `EffectiveModel` or
duplicate imported Resource definitions. Other `CompileForServer` model kinds
retain their ordinary `Compile` behavior.

The FileServer sample selects these server presets for `--Model registry` and
`--Model all` (including its default `all` choice). `--ModelFile` is unchanged:
a custom model is not opted in by its names or shape. Persisted models still
take precedence, so an existing unannotated store needs an explicit, authorized
model update rather than silently acquiring new constraints on restart.

A host or custom model author can also explicitly annotate model source
without editing the packaged specification:

```csharp
using System.Text.Json.Nodes;
using XRegistry;
using XRegistry.Models;

using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Registry);
var modelSource = JsonNode.Parse(source.RootElement.GetRawText())!.AsObject();
modelSource["groups"]!["categories"]!["resources"]!["registries"]!["modelcompatiblewith"]
    = RegistryDomainRules.CatalogModelUri;
var model = RegistryModel.Compile(RegistryJson.Parse(modelSource.ToJsonString()));
// Supply model to RegistryEngineOptions.Model.
```

## Publication and consumption

Catalog advertisements use `binding`, not `name`, as their required
case-sensitive discriminator. The packaged Registry model is copied byte for
byte from the selected `pr571-351e3fb1` artifact; `eng\sync_models.py --check`
verifies that source selection. Both that model and the selected draft prose
use `binding`. Historical source snapshots remain unchanged.

```json
{"federationprofiles":[{"binding":"http","endpoint":"https://registry.example/root"}]}
```

Consumers reject the historical `name` field rather than treating it as an
alias. `CatalogAdvertisement.Name` is the C# accessor for the `binding` value;
it does not change the wire field. Existing descriptions using `name` require
an explicit metadata update before they can be consumed under these rules.

`RegistryDomainRules.ValidateCatalogMetadata` checks a completed description
Version, including the producer syntax for HTTP, Git, File, OCI, OPC UA
and MQTT advertisements. It accepts empty descriptions, website-only entries,
and well-formed extension-only entries. It does not require a binding that any
particular consumer supports.

For a public catalog, set `RegistryEngineOptions.ApprovePublicMetadata` to
a local review policy. The engine supplies the typed Version path and
completed metadata, including retained fields on PATCH and model defaults.
Return `false` to reject the transaction with `forbidden` (HTTP 403) before
storage or event publication. Completion can run more than once, including
for existing Versions during model changes. Keep the decision deterministic,
honor cancellation, and do not log rejected values or fetch references.

Compare `authority` with a trusted inventory of administrative parties.
For absolute relationship targets, check the exact entry URL against
independently verified entries in another catalog, not just a host or URL
prefix. Approve the public fields and values of each provider's URLs,
parameters, labels and extensions. Reject unreviewed values rather than
trying to detect all possible credentials by their spelling. The built-in
syntax checks cannot establish these facts. Without a policy the publisher
must review them outside the engine. Review existing data before enabling
public access; the callback is a write control, not a read filter.

The checks include nonempty profile names and relationship types, absolute
credential-free advertised URIs, nonnegative integer priority values, absolute
`registrytypes`, exact `xregurl`/explicit-HTTP agreement, and same-catalog
relationship Resource XIDs. Known bindings require their specified endpoint,
revision/reference, directory-path, and layout syntax. Git's portable
directory-component rules apply to its storage-root locator, not to Core IDs.
OCI repository spelling is checked before URI normalization can hide invalid
components. URI validation does not rewrite retained endpoint text. The
HTTP connection policy separately rejects a numeric host if connecting
would change its authored identity.

Priority follows Core `uinteger` value semantics: integer-valued decimal and
exponent notation and negative zero are accepted. `RegistryNumber` validation
and exact `BigInteger` ordering avoid floating-point rounding or a digits-only
token restriction. Original numeric tokens are retained; fractional, negative
nonzero, string and boolean values remain invalid.

`ValidateCatalogDescription` checks every advertisement's common fields,
including the endpoint syntax of each built-in binding, before filtering or
calling access policy. For example, a tag in an OCI repository endpoint
invalidates the description even when the caller selects HTTP. A missing
OCI `reference` is a parameter error and affects only selection of that
OCI advertisement.
`ValidateCatalogAdvertisement` checks one advertisement's common and known
binding syntax. These methods inspect caller-owned `JsonElement` values, use
Core diagnostics, and observe cancellation. They supplement, rather than
replace, Core model validation and the caller's JSON/work limits.

`CatalogDescription.Parse` and `CatalogAdvertisement.ValidateBinding` reuse
these pure Models rules. Federation retains selection order, implicit HTTP
priority, caller policy, supported-binding filtering, and acquisition policy.
`CatalogBindingSyntax` shares Git ref and portable root-path grammar with
Federation; the native consumer's total-length and access limits remain separate.
The Federation-to-Models project dependency is acyclic and adds no external
NuGet dependency.

Unknown profile names and relationship types retain their exact spelling.
Unknown parameters can remain catalog data, including in built-in profiles;
they do not waive known required parameters. Selecting a built-in profile with
unknown parameters still reports `unsupported_operation`, without stripping
parameters or trying a fallback. An `mqtt` profile requires a TLS broker
locator (`mqtts://host[:port]`) and a concrete `topicbase`. Selection retains
the topic base as supplied, without percent decoding. This validates advertisement
syntax only; it does not provide an MQTT transport.
Internal short-read validation checks the delivered MQTT envelope, authorizes
the reply topic before dispatch, and keeps origin data separate from Core
metadata. A document-bytes reply requires a model verified for that reply.
The internal MQTT 5 PUBLISH decoder checks frame and property lengths against
configured bounds. It does not negotiate inbound topic aliases.
Stream framing handles partial reads and distinguishes clean EOF from a
truncated packet. The declared packet size is checked before reading its body.
The reply encoder preserves the request's correlation bytes and checks the
complete outbound packet against its byte limit before allocating it.
QoS 1 acknowledgment framing checks the exact MQTT packet identifier.
Broker acceptance is not an xRegistry result.
Packet-level short-read dispatch keeps acknowledgments separate from
application replies, and derives the JSON response limit from the full
outbound packet budget. It does not read Registry data for a denied
Response Topic or when even a minimal JSON error cannot fit.
For an admitted envelope with an authorized Response Topic, a request that
exceeds the JSON byte, nesting, or value-count limit gets a `200` reply with
`limit_exceeded` when the error fits. No Registry operation runs.
The internal MQTT 5 handshake runs over a caller-authenticated stream. It
advertises an inbound packet bound and validates CONNACK before accepting
the broker's outbound packet limit, receive maximum, and keepalive.
The action and target are part of the request topic, for example
`<topicbase>/read/teams/g` or `<topicbase>/document/read/teams/g/files/f`.
A service uses `<topicbase>/<service>/<action>`. An empty request carries
neither Content Type nor Payload Format Indicator. A nonempty request carries
UTF-8 JSON arguments, not a second copy of the operation and target.
Subscription framing requires a matching SUBACK
that grants QoS 1.
The internal short-read session ties these steps together over a
caller-authenticated stream. It defers a single early QoS 1 delivery until
subscription acceptance, then waits for each reply's matching PUBACK.
The internal TLS connector authenticates one explicitly configured broker
with normal certificate and host checks. The caller owns the connection and
deadlines and schedules explicit keepalive exchanges between reads. An invalid
PINGRESP makes the session unusable. The internal requester uses fresh
network-order UUID correlation data and accepts an application result only
from a matching, conforming `200` reply. A non-`200` envelope status and a
broker acknowledgment are not application results. `MqttRegistryReader`
exposes model, capabilities, collection and entity short reads against an
explicitly configured broker and topic pair. It opens a fresh bounded TLS
session for each read. Protect its Response Topic with broker ACLs and use
separate response topics for concurrent exchanges. Broker authentication
does not identify the connector. Establish the allowed request subscriber
and response publisher independently, for example through broker ACLs
that reserve the exact topics for those principals. Neither `registryuri`
nor `via` grants access or establishes the identity of a peer. `AuthorizeRead` can
reject the configured broker, exact request topic or response topic before
opening the connection. Omitted broker ports select TLS port 8883.

Use `MqttRegistryReader.ReadNavigationAsync` with an explicit set of
authorized readers. The broker and decoded topic must match one configured
read route. Ambiguous routes, other operations and unrecognized destinations
do not open a connection. The chosen reader uses its own broker, topic base,
credentials and response topic. The URI supplies no permissions. The
request carries `{}`; the reader does not follow returned links.

Use `ReadDocumentAsync`
for a Resource or exact Version when a deployment guarantee or independently
verified immutable snapshot binds the effective model to the reply. A model
read from the same broker is not enough. `ReadNativeCollectionAsync` sends a
native collection read and validates the reply. Short and native collection
replies reject case-only duplicate member IDs. Any `order` or `memberorigins`
entries must still match the member IDs exactly. Supply `verifiedModel` to
`ReadNativeCollectionAsync` or `ReadNativePagesAsync` when the same model
applies to the returned view. The reader checks model-defined IDs, nested
collection membership, inline document representations and `documenturl`
without interpreting unrelated extension objects. Supply the original request
when continuing a page sequence; this API does not keep a broker session
open between calls. `ReadNativePagesAsync` follows the `next` cursors with
the original target and flags under a cumulative budget. It yields a failed
reply unchanged and stops, including `bad_request` for an expired cursor.
Repeated member IDs, case siblings across pages, repeated next cursors or
conflicting counts, offsets or reported collection origins raise
`inconsistent_snapshot`. Never infer a
unique match from a partial traversal. When a reply supplies a page offset, all records on that
page must fit in the unsigned 64-bit offset range. `ReadNativeAsync` sends a
native noncollection read or `options` request. For a Document read,
pass a model independently known to apply to the selected view and reply,
or supply `VerifyNativeDocumentModel` to verify that relationship on the
successful reply. This also applies to `ReadNavigationAsync`. Without either,
a successful Document result fails with `unsupported_operation`, even for
metadata-only types. A native error is returned before model verification.
An exact Version read
reply, short or native, must not contradict the requested Version in its metadata,
whether the metadata appears directly or in a Document wrapper. The
origin of a metadata reply must identify the same kind of entity, but its
path can belong to a different source Registry. The
reader validates an external Document URL as written. Set
`AuthorizeDocumentLocator` to permit returning a credential-free locator
for a particular target. Otherwise the read fails with `policy_denied`.
The reader never fetches that URL. Serving a Document returns `unsupported_operation` if its
media type or native redirect cannot be represented in MQTT.
Set `MqttRegistryReader.CatalogOriginExpectation` when independently
verified serving-side evidence establishes a catalog selection (or its
absence). The reader checks reported result and member origins against that
evidence. It does not use opaque labels as identity and still permits
omitted native origins.
Use `ReadRegistryRootAsync(expectedRegistryUri)` to check the selected
Registry at `<topicbase>/read/`. Check the returned status and application
error before using the result. The reader compares the root's `registryuri`
exactly, not the origin label, `registryid` or broker address. A malformed
identity yields `invalid_package`; an absent or different identity yields
`integrity_error`. A match neither authenticates the peer nor pins later reads.

Set `ProducerResolved` to require result and collection member origins on
reads. `ExpectedRegistryUri` separately checks the exact identity for the
result or member origin, even when the peer omitted it. The host's `discloseRegistryUri`
policy can suppress the identity in source-backed origins for an authorized
Response Topic. Without a policy the host forwards the identity already
disclosed by the source. This does not redact Core metadata or change the
serving Registry's catalog evidence. Keep the client's own advertisement
selection separate from the supplier advertisement reported by the host.
For a mixed-source collection, return `FederationReadResult.FromCollection`
with a `FederationMemberOrigin` per exact exposed ID. The host applies the
opaque label and disclosure policy to each supplying context independently.
The collection retains the view's own origin. Single-source collections can
use `FromMetadata` to report the view context throughout. Source-backed
producer views do not offer pagination. Do not combine producer capabilities
with local Core read overrides. The Core service and pager expose a local
Registry, not a producer-resolved view.
An origin revision is either an opaque nonempty pin or `null` when the
source has no pin. The reader does not interpret it as a Version ID.
The same check applies to native mutation replies. A contradiction after
sending a mutation leaves its outcome unknown; the reader does not retry.
`DeleteVersionAsync` sends one native delete of an exact Version
and can include a Core epoch precondition. `ReplaceVersionMetadataAsync` and
`UpdateVersionMetadataAsync` send one native write with an exact Version XID
and a metadata body, where an optional epoch precondition belongs.
Use `MutateVersionMetadataAsync` to supply a native replace or update with
applicable flags. With `doc: true`, the reply's root `self` is `#`;
any creation links still identify a separately retrievable Version.
`MutateResourceMetadataAsync` accepts native metadata replace or update
requests for a Resource or its Meta. It likewise checks projected `self`
separately from Resource and Version creation links.
`ReplaceVersionDocumentAsync` sends one replace at the exact Version's
document address, with a separate Document object and optional metadata.
`ReplaceVersionDocumentWithFlagsAsync`, `ReplaceResourceDocumentWithFlagsAsync`,
and `UpsertResourceDocumentWithFlagsAsync` accept native `view: "document"`
requests with applicable flags. `doc: true` projects only the reply's
`metadata`; the separate `document` member still carries the bytes or URL.
`UpsertResourceMetadataAsync` and `UpsertResourceDocumentAsync` send one
`upsert` request at a Resource's selected address. They check that the
reply's Version belongs to that Resource and matches any supplied Version ID.
Use `UpsertResourceMetadataWithFlagsAsync` to supply a native metadata
`upsert` request with applicable flags. With `doc: true`, the returned
Version has `self: "#"`, and any creation link still identifies that Version.
`ReplaceResourceMetadataAsync`, `UpdateResourceMetadataAsync`,
`ReplaceResourceDocumentAsync`, and `DeleteResourceAsync` send one native
mutation to the Resource. The requester checks the Resource result and any
Version creation link separately.
`ReplaceResourceMetaAsync` and `UpdateResourceMetaAsync` address the
Resource's Meta entity, not the Resource's default Version.
`MutateContainerAsync` accepts a native Registry-root, Group, or typed
collection mutation request. The requester validates returned entity
identities and checks that processed collection members came from the
submitted batch.
With `doc: true`, each returned entity's `self` points to its position
within `result.value`; a Group creation link remains a retrievable address.
With `collections: true` on Registry or Group replacement or update,
the requester accepts collection maps instead of top-level entity metadata.
`DeleteVersionWithFlagsAsync` and `DeleteResourceWithFlagsAsync` accept a
native delete request with applicable flags, such as `epoch` or `ignore`.
A lost or invalid reply leaves the deletion outcome unknown.
`MutateRegistryServiceWithFlagsAsync` accepts a native model source replacement
or capabilities replacement or update with applicable request flags.
Engine-backed native Registry service reads accept `specversion`, using the
same version comparison and `unsupported_specversion` error as Core.
Engine-backed `options` requests accept the same flag and still report
operations without requiring an entity instance to exist.
An unpaged Group, Resource, or Version collection read can negotiate
`specversion` without enabling pagination or sorting.
Source-backed native Model reads report the selected Registry in `origin`.
If the serving Registry selected that source through a catalog, the origin
also identifies the catalog description Version and its selected advertisement.
For a source-backed Model or unpaged Document-view collection read with
`specversion`, the source must advertise only the supported revision
(`1.0-rc4`, ignoring numeric patch and case).
If that evidence is absent or ambiguous, the reader receives
`unsupported_specversion` instead of an unverified representation.
`ReplaceModelSourceAsync` sends one replacement to the Registry's
`modelsource` service and rejects creation links in the reply.
`ReplaceCapabilitiesAsync` and `UpdateCapabilitiesAsync` address the
Registry's `capabilities` service and return the binding-specific profile.
The reader validates the result and any creation links without following
them, and returns exact bytes when the Document reply supplies them.
The MQTT Document wrapper accepts `contenttype` only as a JSON string,
never `null`. A single string is not evidence of a valid media type. If
both the Base64 Document and its metadata specify a type, both must parse
and be equivalent, including parameter semantics. The reader uses the
metadata value if the wrapper omits it. Core can still reject an invalid
media type on storage after the request passes MQTT shape checks.
On writes, put `contenttype` in `document`, not `metadata`. The reader
preserves valid external URI references as authored; the server's Core
policy decides whether to accept them.
In an exact-Version mutation reply, `versionid` must match the Version
component of `xid` with the same case.
Collection mutation replies must preserve the exact submitted member IDs
for any returned subset; a Version member's `versionid` must also agree
with its `xid`.
A non-200 MRPC status establishes no Core outcome. A missing or invalid
reply after dispatch leaves the outcome unknown; the reader does not retry
the write.

For `200` replies the reader checks the requested service's representation.
For example, `capabilities` carries enabled values while `capabilitiesoffered`
carries definitions. An abbreviated `error` can contain just a named `code`.
The reader checks any supplied Core diagnostic fields and preserves extension
fields. A valid reply shape does not establish that the returned Model
compiles or that the client supports each advertised capability.

Prepared mutations return the engine's transaction ID in `xregtxid`. The
same ID appears in the outbox events and their `data.txid`. The RPC host
omits the recommended property on reads and abbreviated errors where no
engine transaction ID is available. It never substitutes MQTT Correlation
Data. The client rejects repeated, empty, conflicting or non-`200` transaction
properties. This host does not publish Registry events on MQTT. Its request
and response topics are for RPC only.

`MqttRegistryReadHost` serves short reads from one caller-authorized Registry
source. It checks the response-topic policy before accessing the source and
reports broker acknowledgment separately from whether a reply was published.
Configure broker ACLs for both topics: MQTT delivery metadata does not
authenticate the original publisher. The source must serve `read/`,
`model/read` and `capabilities/read` even with optional routes disabled.
Assign each view a disjoint request subtree. For example, `site/east`
and `site/west` can share a broker, but `site` and `site/east` overlap
because the host subscribes below its base. Topic levels and entity IDs
are case-sensitive. A host cannot detect another deployment's subscriptions.
Use `MqttRegistryReader.SelectNativeMemberAsync` for one authorized Registry
view. It reads the complete API collection without a filter or page limit,
checks member identities and origins, then compares exact label keys and
case-folded values without Unicode normalization. It returns the member ID
alongside the original collection. An RPC failure is not an empty collection.
If any Resource lacks its default Version projection, selection fails rather
than assuming it has no labels. For multiple sources, apply precedence and
shadowing before selecting, not once per source.
`SelectNativeMemberPagedAsync` instead follows the complete page chain
under one budget, then returns the matching page and member ID. A later
match makes the result ambiguous. A later error discards the pending
match and returns that failed exchange with no member ID.
Enable `enableNativeModelReads` to add model `options` on a source that
supports model reads. This is not a full native RPC profile; other native
operations are not executed by default. `enableNativeDocumentViewCollections`
also serves complete, unpaginated native collection reads. With `flags.doc`
the response uses document-local pointers. Otherwise the host uses its broker
and topic base for API-view navigation, including nested members, Meta,
default Versions and local Documents. External `documenturl` retains the
declared absolute URL. Extension data is not rewritten. Source-only routes
do not advertise the upstream Registry's pagination capability.
The internal native request decoder checks wire shape before target syntax
and preserves the authored target and exact page limit. Native address mapping
uses the effective model to distinguish metadata from document paths without
looking up entities. Both source-backed and Core-backed routes check the
Group and Resource types before reporting that an operation is disabled.
A read-only source with an effective model rejects
document writes and document `options` on metadata-only types with `bad_request`.
It also rejects misplaced document fields before checking operation support.
A valid but disabled operation returns `unsupported_operation`.
Continuation comparison checks the original target
spelling and structurally compares decoded flags, preserving filter order.
It does not execute native requests or implement cursor storage and authorization.
The native MQTT navigation codec keeps the broker authority, encoded topic,
and Core target separate. It preserves the target path for Core parsing and
rejects noncanonical topic encodings, fragments, and unsupported query forms.
Native collection reply validation checks member order and page shape,
including exact page counters and any `next` link implied by the reported
count and offset. If the current position is known, the next cursor's
advertised offset cannot skip records, and a last cursor's offset must
agree with the page's position. The validator does not fetch another page.
An empty native page cannot advertise its own offset, but can include a
`next` offset for a nonempty continuation. If the empty reply answers the
initial limit request, the continuation offset must be zero.
A terminal `last` offset can establish the page's starting position when
the reply has no `self` offset and the request used a cursor.
On a nonterminal page, `next` and `last` offsets must leave room for every
returned record, even when the reply omits its own offset. If both are
advertised, `last` cannot precede `next`.
Configure `MqttRegistryPagination` on the host to use Core's bounded cursor
store for paginated `doc: true` reads. The host requires native Registry
service reads on the same engine so the enabled capabilities report
`pagination` and `limit` together. Enabling the native Group and child
read routes also enables API-view pagination with native MQTT links.
With these routes configured, flagged API-view collection reads work
without a `page` even if Core pagination is disabled. They return the
complete result or a limit error.
Nested collection links identify the unqualified MQTT collection. MQTT
addresses do not carry filters; counts and inlined members still reflect
the filter applied to the current request.
The pager also accepts enabled `filter`,
`sort`, `binary`, `inline`, and `specversion` flags.
Each filter group combines its expressions with AND; the groups combine with
OR. Each filter expression and each inline path is a separate array entry,
not a comma-separated list.
When both the native document-view collection option and pagination are
configured, unpaginated `doc: true` reads use the same flags and trusted
caller resolver. They return the entire authorized result or a limit error,
never a partial page.
The host checks the response route before resolving trusted caller evidence.
MQTT-specific tokens protect the Core cursor and bind it to the request topic,
exact target spelling, decoded flags (including filter array order), and
caller scope. A reply that cannot fit does not retain a cursor.
The internal native entity and service reply codec separates metadata from
Document bytes or external URLs. Native `options` validation rejects
operations that cannot use the queried address.
The internal mutation reply preparer constructs MQTT metadata navigation for
created entities and Versions and bounds the complete reply packet before
commit. The internal exact-Version metadata bridge uses Core authorization,
model revision checks and the response preparation hook. The public MQTT
host remains read-only unless configured with `MqttVersionDeletion`,
which enables deletion of an exact metadata-only Version. Configure
a trusted caller mapping backed by broker ACLs for that operation.
The host rejects a requested `epoch` when Core disables the flag, without
deleting the Version. Authorized, unflagged `options` at the same metadata
address reports `delete` and `options` without looking up the Version.
Set `MqttVersionDeletion.EnableMetadataReads` to also serve unflagged reads
of these Versions in either native view. The reply returns Core metadata
with a native MQTT `self` URI; `options` on the metadata address also lists
`read` when enabled.
Set `MqttVersionDeletion.EnableMetadataWrites` with `EnableMetadataReads` to
also serve unflagged `replace` and `update` on exact metadata-only Versions.
Creation replies link to the new Version's readable MQTT metadata address.
If the reply cannot fit in a packet, the host rejects the operation before
committing it.
Set `MqttVersionDeletion.EnableDocumentReads` to serve reads of
document-bearing exact Versions. The document address returns exact Base64
bytes or the authorized external URL alongside separate metadata. The host
does not fetch that URL and does not send a partial document if the reply
exceeds its packet limit. The metadata address returns metadata alone.
With `EnableDocumentReads`, `MqttVersionDeletion.EnableDocumentWrites` also
enables `replace` at the exact Version's document address. The
body carries bytes or a URL in `document` and an optional epoch in
`metadata`. Core authorizes the write and any external reference. The host
prepares the complete reply before committing and never fetches the URL.
On the Document address, `doc: true` changes only the accompanying
metadata. The Document still appears separately, and the same Document
is not repeated in inlined metadata. When a document is inlined, the
four bytes `null` use the Base64 attribute even for `text/plain`, without
requiring `binary`. Native API metadata uses the local `document/read`
topic for `documenturl` or preserves the external Resource URL. If the
required topic exceeds MQTT limits, the read returns `unsupported_operation`.
A serving Registry that cannot supply bytes or a permitted locator for an
existing Version returns `data_retrieval_error`, distinct from `not_found`.
`EnableDocumentMetadataWrites` separately enables `replace`, `update`, and
`delete` on a document-bearing exact Version's metadata address. The
Document's bytes are retained when a metadata write does not supply new
content. Metadata `options` lists these operations; Document `options`
does not.
Set `MqttVersionDeletion.EnableResourceReads` to serve unflagged Resource,
Resource Meta, and Version collection reads for resource types with native
Version reads enabled. These reads use native MQTT navigation and return
the whole Version collection or a limit error when no page is requested.
`MqttVersionDeletion.EnableGroupReads` also serves unflagged Group, Group
collection, and Resource collection reads. It requires Resource reads and
both Version read types so every generated child link has a native route.
The host leaves authored URL attributes unchanged and does not start
pagination on these requests.
With Group reads enabled, `MqttVersionDeletion.EnableRegistryReads` also
serves Registry-root and `export` reads. Root metadata links to the native
Group collections. Export defaults to document view with all collections,
capabilities, and model source inlined. An explicit `inline` array replaces
that default; included entities use pointers within the returned document.
Native entity metadata reads accept enabled `doc`, `binary`, `inline`,
`filter`, and `specversion` flags where Core permits them. `collections`
can select the collection-only view of a Registry or Group.
`MqttVersionDeletion.EnableRegistryServiceReads` adds unflagged trusted
`model`, `modelsource`, `capabilities`, `capabilitiesoffered`, and
`discovery` reads and `options`. Each service
uses its own Core authorization path. Default discovery lists the served
MQTT Registry root; explicit discovery peers remain data and are not fetched.
The requester checks that discovery returns an array of absolute Registry
URLs without user information. It accepts an empty list and preserves
duplicates. For an export, it checks the document-local Registry identity,
timestamps, epoch and selected configuration objects. A collections-only
export returns maps instead of Registry attributes.
The native, short, and inlined enabled capability objects omit unsupported
MQTT flags and disable HTTP-only short links. Pagination is advertised only
when both the host route and Core pagination are enabled. These projections
do not change the persisted or HTTP capabilities.
`EnableGroupMutations` serves Group `replace`, `update`, `upsert`, and
`delete`; `EnableRegistryMutations` separately serves `replace`, `update`,
and `upsert` at `/`. Both require the corresponding native read routes.
Owner `upsert` replies contain only the processed collection members.
Registry-root writes do not enable capability or model-source writes.
`EnableModelSourceMutation` separately enables `replace` on the
`modelsource` service. Core checks authorization and validates the model.
The host prepares the reply before committing and reports mutability only
when both the MQTT route and Core allow replacement.
`EnableCapabilityMutations` separately enables `replace` and `update` on
the `capabilities` service. These writes change the shared Registry
configuration, not a private MQTT copy. Replace resets omitted capabilities
to Core defaults; update replaces only the supplied top-level capabilities.
The MQTT `doc` flag selects a binding view, not a stored Core flag. The host
checks the original list for case-insensitive duplicates before removing
`doc` in any letter case. For example, `["DoC","inline"]` enables `inline`
in Core and returns both flags over MQTT. `["doc","DOC"]` returns
`capability_value` without changing the configuration.
The host rejects settings it cannot serve and checks the projected reply
before committing.
`EnableCollectionMutations` serves `upsert`, `update`, and `delete` on
typed Group, Resource, and Version collections. Processing and updating
return only the submitted members. A delete body can select members and
provide an `epoch` for each; a mismatched epoch rejects the entire batch.
Omit the delete body to remove all members. An empty object selects none.
For Groups and Versions, supply `body[ID].epoch`. For Resources, supply
`body[ID].meta.epoch`. A top-level Resource epoch alone yields
`misplaced_epoch`; with both present, only the Meta epoch is checked.
Use `flags.epoch` only for a single-entity delete. Successful deletes
return `result.value: null` without `memberorigins`.
Native mutations accept enabled `ignore`, `setdefaultversionid`, and
`specversion` flags where Core permits them. Each `ignore` array entry
must name one value. A Resource `upsert` request can use
`setdefaultversionid: "request"` to make its newly created Version the
sticky default.
Mutation requests also accept applicable Core response flags, including
`inline` and `binary`. Core-backed collection reads and non-delete
collection mutations include `order` for the returned members, even
without an explicit `sort` flag.
With Resource reads enabled, `MqttVersionDeletion.EnableResourceUpsert`
also serves unflagged `upsert` in each supported Resource view. Core
selects or allocates the Version. A newly created Version has a
`contentlocation` that points to its readable MQTT metadata address;
updating an existing Version does not add a creation link.
`MqttVersionDeletion.EnableResourceMutations` separately enables `replace`,
`update`, and `delete` on the Resource metadata address, plus `replace` on
the Document address of a document-bearing Resource. Core decides when
creation links are needed. The host checks both links and the reply size
before committing the mutation.
`MqttVersionDeletion.EnableMetaMutations` separately enables `replace` and
`update` on the Resource Meta address. If Core creates an entity or a
Version, the reply includes the corresponding readable MQTT navigation.

The internal `https-deploy/1` request decoder checks route and control-data
syntax and enforces byte limits while reading raw chunks. The sender
confirms profile limits, validates deployment replies, and sends requests to
one configured HTTPS entry point without following redirects. If commit does
not return a usable result, recovery requires retaining an authorized abort
result before inspecting the exact target. Neither a lost reply nor an abort
that returns `removed: false` proves that no write occurred. If inspection
fails after a confirmed abort, resume inspection using the original receipt;
another abort cannot recover a lost `removed: true` result. The sender's
target review requires read and write permission for every selected field
and uses a verified baseline before recommending replacement. The sender
does not allocate a stage unless target review permits the write. It
verifies source length and digest even when resuming an upload. Before
dispatching commit, it reinspects the target, keeps the stage's write mode,
and requires a caller-owned callback to retain the attempt. The library does
not allow a completed upload to dispatch a second commit. The internal file
journal can record an attempt and its first confirmed abort result across
restart. Recovery can discover retained attempts for an exact target after
the caller re-establishes the same configured destination and grant generation.
A recorded stage cannot be committed again through that journal, even if a
caller supplies a different mode. The journal also blocks commits on a
different stage for the same target until the prior outcome is confirmed
or an authorized abort and target inspection are recorded. An automatic
first-create retry requires that the abort removed the stage and that
recovery never observed the Version present.
The sender does not carry an exceptional approval across token expiry.
It requires a new review and a current inspection before another attempt.
The journal records a validated commit
reply separately from convergence, which still requires authorized
inspection. If the journal cannot record the reply, the in-process caller
receives the confirmed result and the journal failure. The journal needs a
trusted local directory. It stores no credentials or tokens and does not
establish continuity after backup restore. An authorized inspection that
confirms convergence can persist the observed descriptor and selected fields
as a baseline for that destination, grant, exact Version, and mapping. A
commit reply alone does not establish a baseline. Lost or restored history
requires independent continuity evidence before the sender uses a baseline
to authorize automatic replacement.
Configure `HttpsDeploymentSender` with an explicit HTTPS deployment entry
point, a private journal directory, a stable non-secret grant incarnation
identity, and a comparer for the applicable model's field values. Build exact
Version mappings with `HttpsDeploymentMapping.FromCapturedVersion` or
`FromPublicationAsync`. Supply source redistribution authorization and set
continuity flags only when supported by independent evidence. Call `RunAsync`
to synchronize one batch. The sender rejects mappings
that collide at a destination Version before dispatch, reconciles older
uncertain commits, and reports written, converged, blocked, review,
unresolved, and retryable items separately.
A Publication-backed mapping retains its exact open record and selected
Version. It checks redistribution separately from deployment authorization,
then verifies and uploads only the selected Document. An unavailable or
corrupt source stops that item without a commit or channel reselection.
Publication-backed mappings also recheck access to the retained manifest,
Registry, required extensions, and selected Document at deployment
authorization and before delivering source bytes. Captured Federation reads
and producer caches also recheck the retained context before delivery.
These checks do not reopen the channel. The sender rechecks source
authorization after destination inspection, before sending the Document
descriptor to open a stage. It also checks before appending each chunk and
before recording and sending the commit. This does not recall bytes already
uploaded to staging.
For either mapping type, cancellation stops waiting for the redistribution
decision and prevents a late decision from authorizing a Document read.
Cancellation while the sender awaits its final source check or attempt
journal callback prevents it from dispatching the commit.
HTTPS and MQTT deployment descriptors require a concrete `contenttype` or
`null`. Media-type parameters must have values and distinct names, ignoring
case. Mapping preparation validates the descriptor before any upload.
The receiver does not use ambiguous stored media types as evidence
that a target Document matches.
If a caller-supplied captured Document opener returns a stream after
cancellation, the sender disposes the stream without uploading it.

The ASP.NET Core TLS fixture deploys a pinned Publication Version's metadata
and exact binary Document bytes over certificate-pinned HTTPS. The loopback
proxy drops the successful commit reply, marks it as a byte range, or adds
a second `Content-Type` field. A sender
reopened with the same journal and grant converges by inspection without
sending another commit.
Before reading the body, the HTTPS sender rejects byte-range replies,
missing or invalid UTF-8 JSON `Content-Type`, and replies without
`Cache-Control: no-store`. `Content-Encoding` must be absent or a single
`identity` value. If a commit was sent and its reply is unusable, the outcome remains
indeterminate. The sender uses recovery rather than sending another commit.
When recovery uses a caller callback to retain the abort receipt,
cancellation stops the wait without sending the inspection. Once the receipt
is retained, the caller can resume inspection without repeating the abort.

The internal MQTT deployment codec uses `xreg-deploy/1` independently of
`mrpc/1.0`. It checks the configured topic pair, MQTT request properties,
and canonical Base64 chunks. Request encoding bounds both the chunk bytes
and the expanded JSON. It matches reply properties, correlation, and
expiry before interpreting the result or error. A delivered reply must
have positive expiry no greater than the sent request interval. The local
deadline still bounds the exchange; the sender does not subtract elapsed
time from a broker-adjusted interval. A transport acknowledgment
is not an operation result. PUBLISH encoding bounds the whole packet,
including wire properties, and adds no MRPC user properties. The codec
alone does not provide a broker connection. The shared receiver can prepare
an MQTT reply within the packet limit before publishing a Version or consuming
its stage. MQTT execution requires an exact configured grant generation. It
does not reuse another grant or stage even when both belong to the same
principal.
An internal reservation records both topics with the grant in one storage
generation. The request topic maps to that exact generation only while the
grant remains active. Revocation does not release either topic for reuse on
the same configured broker identity. The internal dispatcher accepts frames
from a verified broker session, resolves caller context from that mapping,
and rechecks the grant and request expiry before writing a reply. This does
not choose a broker or verify broker ACLs. The internal deployment session
subscribes on a caller-supplied authenticated stream using retain handling
`2` and retain-as-published `1`, and accounts for time queued before dispatch.
An incoming delivery acknowledgment is separate from the broker's
acknowledgment of an outgoing reply.
The deployment connector verifies the broker certificate and host before
sending MQTT CONNECT credentials. Configure separate broker credentials for
the sender and receiver; rejected credentials do not trigger a subscription.
Use `MqttDeploymentReceiverHost.ProvisionGrantAsync` to reserve a topic pair,
then `OpenAsync` with the same broker endpoint and the returned grant. Run
`ProcessNextAsync` on the host. Configure the broker to enforce the exact
sender and receiver topic ACLs; the host cannot establish those guarantees.
Use `MqttDeploymentSender.OpenAsync` with the sender credentials and the
same broker and topic pair. It accepts the same Version mappings as the
HTTPS sender. Reopen with the same grant identity and private journal after
a failed connection so the next batch can recover an unresolved commit.
`eng/test-mqtt-deployment.ps1` runs an opt-in TLS qualification against an
isolated Mosquitto container. By default it runs the managed test project.
Pass `-NativeTestHost` with the absolute path to a published Federation test
executable to run the same broker cases in that executable. This option does
not qualify the executable's build or linker diagnostics.
The pagination fixture sends a native read
and its continuation through `MqttRegistryReader` and `MqttRegistryReadHost`
and checks record order, count, and the terminal page. The fixture also
follows `first`, `prev`, and `last` after a Registry write and verifies
that they still return the retained pages. Revoking read access rejects the
continuation and invalidates its cursor. At expiry, the cursor returns an
xRegistry `bad_request` error without a page result. Both APIs accept
optional `MqttConnectCredentials`. Keep the password bytes valid and
unchanged while the reader is in use. Use broker ACLs to protect request
and response topics; CONNECT credentials do not authorize Registry
operations. The broker fixture confirms that an invalid login returns
`PolicyDenied` before the reader sends a Registry request.
To also qualify the short-read consumer against an independently authored
responder, install `paho-mqtt==2.1.0` in a separate package directory and set
`XREGISTRY_TEST_MQTT_PAHO` to that directory before running the script. The
Python responder covers all five short-read forms, the three native root reads,
and a native exact-Version Document read over the same authenticated TLS
broker. It also checks native pagination with an unchanged opaque cursor,
ordered pages, and Collection member origins distinct from their exposed paths.
The independent producer returns different supplier pins, identities and
catalog selections for the two members. The reader checks those origins on
both the complete collection and successive pages without querying suppliers.
An exact-Version metadata update carries its epoch in the body. The responder
rejects a second update with the stale epoch, and a read confirms the first
update's metadata remains in place. Document replacement and readback verify
that an empty Base64 value is present zero-byte content. An exact-Version
delete carries its epoch in `flags`, not in a body. The fixture verifies that a
stale delete fails and a successful delete leaves the Version absent.
The fixture also reads a Version assigned by a Resource `upsert` request
using the returned native `contentlocation`.
In the reverse direction, an independent Python requester checks all five
short reads, the three native root reads, and a native Document read from the
same .NET host. It checks MQTT response properties and verifies that the same
Version path returns captured bytes for a short read and live bytes for a
native read. The requester also follows a .NET-issued pagination cursor,
verifies that a stale conditional update leaves the prior update in place,
and reads a zero-byte replacement until a guarded delete removes it. It then
processes a new Resource Document and reads the assigned Version through the
returned `contentlocation`. A stale epoch in one member of a collection delete
leaves the entire collection unchanged; a subsequent selective delete removes
only the requested member.
`MqttRegistryPagination` retains a cursor for single-page and
empty results by default so they can return a replayable `self` link. This
uses the same cursor quota and expiry as a multi-page result. Set
`RetainSinglePageCursor` to `false` to omit this link and avoid retaining
state for those results. If the prepared reply exceeds the packet limit,
the server rejects it without retaining its cursor.

The deployment fixture disconnects the sender after the destination
commits but before the reply is published, then verifies that reopening
with the same journal converges without writing the Version again.
It requires a running Podman engine and the
cached broker image. On Windows with Podman backed by Windows Subsystem for
Linux (WSL), use `-PodmanWslLoopback` if the published port is not reachable
from Windows.

For `opcua-deploy/1`, the sender resolves
`http://opcfoundation.org/UA/RegistryFederation/` in the authenticated
Server's `NamespaceArray`. It looks up the qualified `Deployment` component
under the configured Registry root and verifies that its type is
`FederationDeploymentType` or a subtype. The sender looks up the Methods
in the same namespace and confirms the profile and limits with `GetLimits`.
The profile name alone does not select a component. Deployment requires
`SignAndEncrypt` and an authorized Session user.
The OPC UA SDK checks required inputs before the deployment handler runs.
For example, omitting the `Append` chunk returns `Bad_ArgumentsMissing`
on the Method result with no output arguments, not a JSON error payload.

`MaxControlBytes` applies separately to the OPC UA Binary inputs and
outputs, without Call or Service framing. Count String and array lengths
and the encoded values of the array elements. `Append` counts the stage ID
and `UInt64` offset against this limit and the raw `ByteString` data against
`MaxChunkBytes`. A reply needs eight bytes for the operation `StatusCode`
and String length in addition to the UTF-8 bytes of `Result`.
Set `maxResultUtf8Bytes` to the capacity available after reserving space
for the other fields and framing. If the negotiated capacity varies, pass
`negotiatedResultUtf8Bytes` to `OpcUaDeploymentMethodHandler` to limit
each invocation to the remaining capacity on its channel.

If the success reply would exceed either limit, `Commit` leaves the Version
and stage unchanged. The receiver returns `limit_exceeded` with operation
status `Bad_EncodingLimitsExceeded` if that result fits. Otherwise the Call
fails without outputs. A `Good` Call status alone does not establish success:
the sender checks the operation `StatusCode` and JSON result separately.

`OpcUaDeploymentSender` runs the shared batch and recovery workflow on a
caller-owned verified connection. Configure the expected server Application
URI and a private journal. Reopen on a fresh verified Session with the same
endpoint, portable Registry root, and grant identity to recover a lost
commit result. After an indeterminate `Commit`, the sender obtains an
authorized `Abort` result for the original stage and calls `InspectTarget`
on the same target before considering another write.
The loopback fixture cancels a Call after publication while its reply is
held, then recovers by inspection on a fresh encrypted Session without a
second commit. The fixture exercises the public binding summary. It does
not verify the unpublished OPC 30460-5 deployment model or the separate
OPC 30460-1 RC2 NodeSet.
`OpcUaDeploymentMethodHandler.Bind` attaches a handler to a Method declared
by the server on a configured Deployment Object. It checks the owning
Object, qualified BrowseName, encrypted channel, and authenticated Session
before looking up the grant principal. Alternatively, register the
`OpcUaDeploymentAddressSpace.NamespaceUri` on the NodeManager, use
`CreateType` and `Attach` to declare the optional Object and all seven
Method signatures, then register the type and Registry subtree. The
NodeManager must dispatch Calls asynchronously. A `CustomNodeManager2`
subclass can opt in by implementing `ICallAsyncNodeManager`.
The internal requester confirms limits for one topic pair before sending
operations. It requires a durable attempt callback before sending a commit
and waits for an application reply. A commit error other than
`stale_precondition` may be from a duplicate delivery, so the sender waits
within the exchange budget for a usable success. If none arrives, the
requester reports an indeterminate commit and does not resend it.
The shared sender journal scopes MQTT attempts to the broker, exact topic
pair, grant, and target Version. Recovery reconnects to that same scope and
records the authorized abort before inspecting the exact target.
MQTT uploads cap each chunk at the smaller of the sender, stage, and
destination limits and the space available after MQTT and Base64 overhead.

The internal receiver precondition
codec binds tokens and state markers to the Registry, binding, authenticated
principal, grant generation, exact Version, and write mode. A receiver must
supply state evidence from the same atomic operation as its write and rotate
the codec on restore. The internal staging-file code flushes each accepted
chunk and verifies the declared size and SHA-256 using a bounded buffer.
It uses the persisted offset to discard uncommitted bytes after reopening.
The internal stage index uses generation-checked Registry persistence for
offsets, fixed expiry, and byte and stage reservations. An internal Core
commit can publish an exact Version and consume its completed stage in
one generation. HTTPS, MQTT and OPC UA validation replies retain recognized
Core error names in `coreError`, not submitted values, exception text or
diagnostic arguments. The receiver rejects a stage that is missing or expired, a stale
generation, and writes that would remove an existing entity. Newly
deployed Resources and Versions carry internal owner and incarnation
records. A normal delete and recreate does not inherit ownership, and a
different grant cannot adopt the existing entity. Internal grants reserve
explicit Resource IDs and reject case-insensitive scope overlaps. Revoking
a grant removes its stages in the same generation, so a concurrent commit
prepared from the old grant cannot publish. Target preconditions derive
from pinned Core model, Group, Resource, and Version records, not the
staging generation. Commits recheck token and stage expiry before
publication. Target inspection computes the size, SHA-256, and media type
of retained Documents without fetching external references. It reports
only requested, granted fields and distinguishes an absent field from an
unreadable one. Commits also reject fields controlled by Core, even if a
grant lists them. An internal HTTPS response encoder bounds UTF-8 JSON
and uses the deployment status mapping, decimal counters, UTC times, and
`Cache-Control: no-store`. The internal receiver coordinates all seven
operations over one Registry and a private staging directory. Durable
upload progress survives reopen; a restarted receiver requires a fresh
precondition before commit.

An empty Document has a zero-byte descriptor and the SHA-256 digest of
the empty sequence. A metadata-only Version uses `descriptor: null`.
Neither needs an append. Repeating `begin` checks the current
`hasdocument` setting even when a stage still exists. After a model
change, an old commit token fails with `stale_precondition` before the
receiver checks the descriptor. The stage remains available to inspect
or abort. A replacement preserves omitted metadata, while a new Version
uses destination defaults and the Resource's normal default selection.

To expose `https-deploy/1`, create an `HttpsDeploymentReceiver` with a
private staging directory and provision grants through `ProvisionGrantAsync`.
Map it separately from Core CRUD with `MapHttpsDeployment`, using an
explicit machine authentication scheme and a stable principal mapping.
Do not use a browser cookie scheme. When terminating TLS at a proxy, configure
trusted forwarding so the endpoint can verify the HTTPS request scheme.
`MaxControlBytes` must be at least 128 bytes so the receiver can always
encode a minimal error. A bound that fits the error but not the `/limits`
result returns HTTP 413 with `limit_exceeded`. Choose a bound large enough
for the complete limits, inspection and commit responses.
`RevokeGrantAsync` is an administrative API, not an HTTP deployment route.
Deployment grants exclude the `publications` Group type and its shared
`channels`, `snapshots` and `objects` definitions imported into other Groups.
An unrelated Resource with the same plural is not an import. The receiver
checks the active model again when processing a staged write, so rebinding
the target to a control type cannot reuse an earlier grant. The owner can
still abort the stage. When a `PublicationChannelStore` publishes a linked
snapshot, it also excludes exact
linked Versions whose bytes were not supplied with the snapshot, that exist in
its persistence, and whose Registry access matches the store's access. A link
to an absent Version does not reserve that XID or prevent creation.
If the store already retains an object at the exact reference, a new link
must agree with its retained descriptor, and the store verifies the
retained bytes before advancing the channel. If a commit retry finds that
a previously verified object is no longer available, the update fails.
This applies when the store and receiver share Registry persistence. For links
outside that path, an administrator can call `ProtectPublicationVersionAsync`
on the owning Registry. That administrative exclusion alone does not retain
the Document or restrict ordinary Core writes. If the publication store
uses an existing local Core Document rather than retaining a separate
copy, it verifies the bytes and protects the Version in the same commit
that advances the head. If that commit must retry, a verified local
Document that changed or disappeared aborts the update.
Core operations cannot replace the bytes or delete
the Version, including through parent deletion or automatic Version
pruning. A metadata-only update that leaves the Document intact can still
succeed. Deleting the channel does not release that protection.
For discovery, set `RegistryHttpOptions.DeploymentReceiver` to the mapped
receiver on the same engine and supply a `DeploymentPrincipalMapper` that
uses the same trusted identity as the deployment endpoint. On HTTPS,
enabled capabilities advertise `https-deploy/1` only to a caller with a
live grant when Core entities are mutable. These responses are not cacheable.
The profile does not disclose the deployment endpoint or authorize a write.
After backup restore, keep deployment traffic stopped, call
`InvalidateAfterRestoreAsync` for each restored binding, and review the
restored grants before resuming traffic. This retires pending stages and
discards their upload files and tokens without changing committed Versions.
Use `CollectExpiredStagesAsync` to remove expired stages and orphaned upload
files from an entry point's private staging directory. Expired stages no
longer reserve shared quota, even before cleanup. Cleanup leaves live
uploads and other bindings untouched.

`XRegistry.Bindings.OpcUa` validates a
selected OPC UA advertisement, maps its portable Registry root into a supplied
`NamespaceTable`, and selects one discovered endpoint only when caller policy
permits it. `CatalogDescription.Parse` checks the endpoint URL before
selection. It does not resolve the Registry root or contact the Server.
Use the native endpoint schemes from [OPC 10000-6, section 7](https://reference.opcfoundation.org/specs/OPC-10000-6/v1.05.07/7):
`opc.tcp`, `opc.https` or `opc.wss`. A generic HTTPS URL or Application URI
does not identify a native transport. A valid declaration does not establish
that the local stack supports its transport. A missing channel factory or
unsupported requested transport profile returns `unsupported_operation`
before discovery. The `registryroot` parameter identifies a portable NodeId,
not an Application URI or Server table index.

Use `Sign` or `SignAndEncrypt` for reads and subscriptions. If policy
explicitly permits `None`, the returned Application URI, metadata, document
bytes and events are observations only. They carry no channel guarantee of
authenticity, integrity or confidentiality. `OpcUaTrustedProviderLease`
requires a signed channel on the verified Session in addition to the
caller's certificate and provider policy.

Use `OpcUaSessionConnection.CanWriteAsync` with the mapped Variable, file
or Method owner. For labels pass the entity that owns the container.
The check reads enabled `Capabilities`, not `CapabilitiesInfo`, then checks
the requested native access indicators without a trial mutation. Both the
general and user-specific indicators must permit the operation. File
replacement also requires executable Open, SetPosition, Write and Close.
An absent target, a denied read or a channel without `SignAndEncrypt`
returns `false`. A positive result is not a reservation. The Server still
checks each request, and a denied write reports `PolicyDenied`.

`OpcUaRegistryReader` applies the protocol rules over an abstract Session: it
rejects a root that is not a Registry, pages Browse to completion and releases
continuation points on failure, and reads FileType objects with Open, Read until
an empty chunk, and Close on the original Session. It checks `SpecVersion` before
interpreting Registry contents and parses the `Capabilities` and `Model` files
as JSON. A pre-cancelled file read does not open a handle. If cancellation
occurs while Open or Read returns, the reader stops before another read or
accepting the returned bytes, even when the Session ignores its token. An
acquired handle is closed with an uncancelled token, and a Close failure remains
attached to the original cancellation under `OpcUa.FileCloseFailure`.
Cancellation during a successful Close also prevents the shared reader from
returning bytes. An existing read or Close failure retains precedence over a
later cancellation; cleanup still uses an uncancelled token.
When a completed read is followed by a failed Close, an already classified
federation error retains its original code, diagnostic and cause. An
unclassified Close exception reports `unavailable`.
Read lengths are capped by the configured chunk size, advertised buffer limit
and remaining capture budget. At the exact byte limit, the reader requests one
byte only to distinguish EOF from an oversized document; a nonempty response
rejects the capture with `limit_exceeded`, and that byte is not accepted. Empty documents
still pass through Open, Read and Close. The adapter rejects nonpositive Read
lengths before any native operation, and both reader and adapter reject a
response larger than its request. Read failures still attempt an uncancelled
Close and retain a cleanup failure on the original error.
Before Open, the reader obtains the mandatory namespace-zero Size Property as
UInt64. A reported size above the byte budget rejects before acquiring a
handle. Only an operation status of `Bad_NotSupported` means unknown size;
missing or ambiguous Properties, wrong types and other native failures remain
errors. Known Size must agree with the bytes and EOF. After EOF, the reader
checks Size again before Close: changed or lost known Size, or a final Size
that disagrees with the captured length, reports `inconsistent_snapshot`.
Unknown Size still requires EOF, and a known zero retains the complete
Open/Read/Close sequence. Size failures after Open attempt uncancelled Close
and preserve any cleanup error.
Direct `ReadResourceDocumentAsync` captures validated Properties from the
selected logical Resource or exact Version before reading, then compares them
after Read and Close. Logical/default reads also compare Resource Meta; exact
Version reads do not depend on later default changes. Changed observations
report `inconsistent_snapshot`. Native read, Close and recheck failures retain
their original outcomes, and cancellation prevents returned bytes. The
federation source retains its wider guard around the metadata used to construct
the returned document without repeating the direct reader's observations.
Raw `ReadFileAsync` remains a byte reader with Size checks, not a Version
snapshot; neither path establishes a Registry-wide transaction or an immutable
incarnation identity.

`ReadNamespaceFileAsync` takes an explicitly selected NamespaceMetadata
Object on the validated Session. It reads the existing namespace-zero
`NamespaceFile` as XML bytes, not Registry metadata. `refresh: true` asks
the adapter to call the optional `ExportNamespace()` Method before opening
the file. The Method requires an encrypted channel and returns no document.
`Refreshed` is true only after a successful Call. If the Method is absent,
the reader returns the existing file with `Refreshed` false. A failed or
denied Call stops the read. Registry discovery never requests this refresh.

Before acquiring a handle, shared reads and replacement writes obtain the
optional namespace-zero UInt32 `MaxByteStringLength` Property on the selected
FileType Object. A file declaration overrides the ServerCapabilities
declaration; only an absent Property permits server fallback, and absence on
both retains the configured chunk size. Present but ambiguous, remote,
wrong-kind or incorrectly typed Properties and native read errors reject the
transfer. A declared zero rejects before Open because no positive request fits
that limit; it is not interpreted as unlimited. The effective chunk size is the
smaller of the declaration and configured size, including for the final partial
Write. Creation-time handles still close before replacement preflight, so a
limit acquisition failure does not leak or reopen that handle. These checks do
not yet derive a buffer limit from transport-negotiated message sizes.
FileTransfer Method results must match their Part 20 signatures: Open returns
one UInt32 handle, Read returns one ByteString, and Write, SetPosition and Close
return no output arguments. Unexpected output counts or types report
`invalid_package`; native status errors retain precedence. If a successful Open
returns extra arguments but its first output identifies the handle, the adapter
attempts an uncancelled Close for a read handle on the same Session and
attaches any cleanup failure. It never closes a malformed writable Open.
A successful native Close consumes the read-handle exemption even if its
unexpected outputs are then rejected; malformed output does not authorize
reuse of a closed handle.
The Session adapter discovers each FileTransfer Method on the selected Object
and calls its returned NodeId, rather than a standard FileType declaration ID.
It requires one Method with the requested namespace-zero BrowseName, completes
all Browse pages before selecting it, and does not fall back when the Method
is missing or ambiguous. A Method on another Server is rejected before Call.
Writable operations recheck encryption after discovery; cancellation at that
point also prevents Call. Discovery is repeated for each operation rather than
caching instance Method NodeIds across changes to the AddressSpace.
Each FileTransfer operation retains its entry Session identity across namespace
bootstrap, Method discovery and Call. If the Session changes, the adapter
reports `unavailable` rather than issuing a subsequent Call or returning a
handle or bytes from the interrupted operation. It discards its cached
namespace table and does not send an outstanding Browse continuation to the
replacement Session, even for release; a blocked continuation release is
reported as additional diagnostic information. A later Open reads the new
namespace table. The namespace cache also retains its source Session identity:
Open and file Size/buffer-limit reads refresh it when the Session changes
between operations, before mapping discovered Method or Property targets.
A cancelled or changed-Session NamespaceArray read cannot install its result.
These checks do not cover every disconnected state or stale handle supplied
between operations.
Named Registry/domain Calls also pin their entry Session across namespace
bootstrap, Method discovery and Call. A changed Session rejects a successful
response rather than returning creation outputs or a file handle from that
Session. Native failure statuses retain precedence, and continuation cleanup
is not sent to the replacement Session. The caller must resolve its target in
the new Session before retrying; rejecting a response does not reverse a
mutation that the previous Session completed.
`OpcUaSessionConnection` discovers endpoints and opens a Session only
after caller policy selects one; it maps the advertised root through the
Session's `NamespaceArray` and verifies the root and Core version.
The selected root must be an Object with one local, nonabstract ObjectType
that is the configured Registry type or a subtype. An absent node reports
`not_found`; a present node with the wrong class or ancestry reports
`invalid_package`. A security mode refusal reports `policy_denied`, and
exhausted continuation capacity reports `limit_exceeded`.

The reader's `maxBrowsePages` budget defaults to 10,000 pages per enumeration,
including the initial page and empty pages. Completion on the final permitted
page succeeds. If that page still has a continuation, the reader reports
`limit_exceeded` before requesting another page and attempts to release the
outstanding continuation. A release failure remains attached to the limit
error. This budget is separate from the returned-reference limit.
The reader checks the Session on every Browse page, including the last.
It never sends an outstanding continuation to a replacement Session, even
to release it. An expired point fails the selection with
`inconsistent_snapshot`; the reader does not restart the Browse. A label
match on one page is not evidence of uniqueness. Label keys match exactly,
and values use Core case folding without normalization. Empty strings and
`*` are literal values.
`OpcUaSessionAdapter` applies its own `maxBrowsePages` budget, also defaulting
to 10,000, to internal type, encoding and Method discovery. These internal
enumerations do not pass through the reader's budget. They count empty pages,
permit exact-limit completion and retain release failures on the limit error.

For Group, Resource and exact Version entries and the `Versions` component,
the reader checks the actual TypeDefinition, not just its ancestry. The
Session adapter reads `NodeClass` and `IsAbstract` on the declaration. Only
an ObjectType with Boolean `false` for `IsAbstract` passes. An exact Version
must also have the same TypeDefinition as its logical Resource.

Root admission requires one ObjectType TypeDefinition and follows only that
definition's ObjectType supertypes. Competing definitions or supertypes,
cycles and non-ObjectType parents are rejected; an absent or unrelated
definition does not identify a Registry. A returned NodeId whose namespace
index is outside the Session's table is not treated as resolved. The ancestry
budget includes the starting type: 31 subtype edges are permitted, 32 are not.

`OpcUaSessionConnection.OpenAsync` and `OpcUaFederationTarget.SelectEndpoint`
require an `isSupportedTransportProfile` predicate in addition to endpoint
permission. The caller identifies the profiles its installed transports support;
the binding does not restrict custom profiles to a built-in list. A rejected
requested profile produces `unsupported_operation` before discovery, without
dropping the request or trying another transport. An endpoint scheme without a
factory in the SDK's default client transport registry also rejects before
discovery.

An absent advertised endpoint URL produces `not_found`. If the URL is
present but the expected Application URI does not match, the result is
`integrity_error`. The connected Session must also confirm the discovered
application. Matching endpoints that cannot satisfy the requested transport
profile produce `unsupported_operation`; supported
matches denied by caller policy produce `policy_denied`. Multiple supported,
permitted matches remain `ambiguous`. Transport support does not grant endpoint
permission, establish trust, or replace certificate verification.

`OpcUaSessionAdapter` maps read and write operations onto an `ISessionClient`,
using OPC Foundation .NET Stack 2.0.2. `OpcUaRegistryReader` maps Registry,
Group, logical Resource and exact Version properties. Default Resource
operations use the logical Resource's delegated interface; explicit Version
operations resolve a typed `Versions` component and its exact Version child.
The reader also reads document-bearing Resources. `OpcUaRegistryReadSource`
implements `IFederationReadSource` for Registry, Group, Resource, Meta and
exact Version views. It returns Registry Model and Capabilities, complete
collection snapshots and selector results, with local JSON Pointers rebased to
each returned view. Document reads return exact local FileType bytes or an
unfetched external ExpandedNodeId descriptor; the source does not fetch remote
content.

The client exports by browsing and reading the selected hierarchy. It does
not call a domain export Method or interpret a domain Property as an export.
To import documents, use the writer's normal creation and replacement
operations. There is no bulk import Method or implicit transaction across
those calls.

Use `ReadExportAsync` for an offline export of local Version documents or
`ReadLinkedExportAsync` to retain mapped external document URLs. To select
subtrees, use `ReadInlineExportAsync` or `ReadInlineLinkedExportAsync` with Core
inline paths. Export rechecks metadata, document bytes, links, and the selected
Session's ServerArray and NamespaceArray. A Registry view or export also rejects
a RegistryId that differs from the one read when the source opened. These
checks do not provide an atomic snapshot. The final JSON response has a
separate byte limit, so base64 expansion can exceed that limit even when the
raw document bytes fit the transfer budget. A caller can name a domain
String Property with `OpcUaSessionConnection.OpenAsync` or `OpcUaRegistryReader`
using `modelSourceProperty` and request
`modelsource` explicitly. The Property supplies a JSON object (`{}` for an
unset source); the effective `Model` file is never used as a fallback.
`OpcUaRegistryWriter.ReplaceModelSourceAsync` sends the full JSON object to that
same Property in one Write. The server validates and commits the replacement;
the writer does not open the effective `Model` file.
Use `ReadCapabilitiesOfferedAsync` with the name of a documented domain String
Property or a member of the raw `Capabilities` file. The selected value must
be a JSON object; a missing mapping target does not return enabled capabilities.

For a single enabled capability, `ReadCapabilityAsync` accepts the Session's
`CapabilitiesSnapshotDataType` NodeId and a trusted decoder. It checks the
declared type and the encoding's inverse `HasEncoding` reference before
decoding. `FromSnapshot` distinguishes typed values from raw observations.
Missing typed fields and unavailable or oversized snapshots use the raw
`Capabilities` file. Extension fields such as `federation` always use the
file. Neither `CapabilitiesInfo` nor a default supplies a missing field.
Access denial and malformed typed values are errors, not fallback signals.
Independent reads do not establish that two observations share a revision.

`OpcUaMetadataWriter.WriteAsync` processes decoded `WriteMetadata` and
`ApplyChanges` requests for Groups and sole-Version metadata Resources.
Domain mappings can also address an existing document-backed Version by
its exact XID. An ordered change updates only the named attributes. A full
representation uses Core replacement rules. For a Version map, set
`CollectionsOnly` on the Versions collection with zero `ExpectedEpoch`;
each Version carries its own optional epoch. The owning Group must exist.
An empty map cannot create a Resource.
For default selection, use ordered changes on the logical Resource's Meta
path. Only `defaultversionid` and `defaultversionsticky` are accepted there.
The guard checks `MetaEpoch`, not the selected Version's `Epoch`.
For a transaction-returning Method, encode `OpcUaMetadataResult.TransactionId`
in the declared result. It matches `TxId` on the committed notifications.
Do not add outputs to Methods that do not declare a transaction ID.
`OpcUaRegistryEvent.ToCloudEvent()` preserves the native event ID as Base64.
It writes both `xregtxid` and `data.txid` when `TxId` is present and omits
both when absent.
When one interaction creates both a Resource and its first Version, assign
distinct `SourceNode` and `SourceName` values to their routes. The sink
rejects a collision before reporting any event from the batch.

For an alias without materialized Version Objects, declare the native route
before enabling Version events. One mapping uses the alias Version XID as
`SourceName`, a server-owned String NodeId formed from a reserved prefix
and that XID as `SourceNode`, and the alias Resource as notifier. Keep the
target's identity separate. On target deletion use `DeletionNotifierXid`
for each Version: the alias survives even if the target does not. The Core
outbox retains `resource.updated` for the dangling alias. RC2 omits that
native update when the default epoch is unavailable, but still reports
the Version deletions. Do not invent an epoch or report alias deletion.

The host supplies the companion decoder, Method declarations, identity mapper
and a bounded result encoder. The encoder must not send the result: it runs
before commit so an encoding failure can still abort the transaction.
Return the encoded value only after the operation completes. An exception
after dispatch is not proof of rollback.

For a domain mutation with one structured output, use
`OpcUaRegistryWriter.CallStructuredMutationAsync`. Supply the domain's
bounded decoder for the result status and issue codes. The Session adapter
checks Service, Call and input-argument status first. The writer releases
the output only for a Good embedded status. A Bad result with a matching
first issue means no change committed. The exception retains that result
in `Data["OpcUa.ResultStatusCode"]` and its codes in `Data["OpcUa.Issues"]`.
An absent output, Uncertain status or contradictory issues do not establish
rollback. Reconcile the mutation rather than retrying automatically.

`OpcUaMetadataResult.CoreErrorCode` lets a domain encoder include the Core
error code without copying private messages or request values. If the
encoder cannot represent the failure, fail the Call without usable output.
Individual operations in one Write Service request can succeed or fail
independently. Do not infer atomicity from their grouping.

Pass either a replacement record or an ordered list of member and array
changes. Use a JSON null for a `Set` of a nullable value and no value for
`Remove`. The writer checks a nonzero `ExpectedEpoch` separately from a
document `epoch`. A domain Method can request `IgnoreDocumentEpoch` when
enabled, or `CollectionsOnly` to process just the named child collections
of a Registry or Group. The latter rejects owner attributes. A single
request validates and commits all its changes, counters and events together.
Separate Calls are independent. The same UTC precision limits apply as for
`OpcUaRegistryLayout`. The host must refresh its AddressSpace after commit.

Standard Property Writes and Calls do not carry a Core option map.
Use a domain Method that accepts `IgnoreDocumentEpoch` for a replacement;
do not drop an attribute when omission would reset its value. A disabled
`ignore` flag returns `Bad_NotSupported`. If `ignore` is enabled but
`epoch` is not an allowed value, the result is `Bad_InvalidArgument`.
Neither failure changes the target. Ordered changes reject the option
with `Bad_NotSupported`,
and no `ignore` setting suppresses the Method's `ExpectedEpoch` check.

To enable label changes, bind `OpcUaEntityMethodHandler` to the `Labels`
or `MetaLabels` container NodeId and its `AddAttribute` and `RemoveAttribute`
Methods. For delegated labels pass the logical Resource path; for `MetaLabels`
pass its `/meta` path. The engine resolves the current default Version and
checks the owning counter in the transaction. Enable metadata-only label
Methods only if the domain supports them and exposes `Epoch`. A missing
label returns `Bad_InvalidArgument` after the epoch check. An empty String
is a value, not a request to remove the key.

This adapter does not supply the optional `NativeRegistryAccessType` NodeSet,
typed read and snapshot Methods or a generic wire codec. FileType reads and
collection snapshots do not provide those native document views.

The reader resolves named conditional Model attributes from the projected
discriminator before reading the selected siblings. `isdefault` can come from
the logical Resource's `VersionId`, a mapped `IsDefault` Property or evidence
from a complete Versions collection. Mapped flags are checked against the
selected Version and rechecked after projection.

An active wildcard does not identify which OPC UA Variables are domain
attributes. The `wildcardPropertyMapping` supplied to `OpcUaRegistryReader` or
`OpcUaSessionConnection.OpenAsync` selects candidates using their Session-local
entity, owner, reference and converted attribute name. A rejected candidate is
not classified or read. A selected `HasProperty` target must have `PropertyType`
and its value must satisfy the active wildcard definition. Named definitions
take precedence. Without a mapping, an eligible Property reports
`unsupported_operation` rather than silently omitting a possible attribute.
Fixed and binding-specific Properties, including `EventSourceUrl`,
`CollectionName`, `OriginRegistry`, `ExternalReference` and `ResourceUrl`,
are not domain attributes by default. A domain that reuses one of those
BrowseNames supplies `bindingNameDomainMapping` to distinguish its Property
from the binding Property by the browsed reference. When a wildcard applies,
both mappings must select the domain Property. The reader still uses binding
Properties needed for their own roles, such as a Group's `CollectionName`.
`resourceUrlMapping` separately interprets a binding `ResourceUrl` as a
document URL or provider locator. A same-named domain Property is metadata
and does not establish a document retrieval mechanism. Distinct selected
Properties that map to the same attribute report `ambiguous`, including a
domain Property and a document URL that both map to `resourceurl`.

Metadata-only Resources use their pinned `Metadata` file rather than these
Property selectors. Values under a Model `any` definition remain opaque: the
reader preserves their member names. It does not determine whether an object
under `any` represents structured attributes or map keys.

For a nonempty Versions collection with mapped flags or an `isdefault`
condition, one `true` flag identifies the default. If every Version except one
is known to be `false`, the remaining Version is selected. An observed logical
`VersionId` takes precedence. A conflicting flag or a default ID outside the
collection reports `inconsistent_snapshot`. Multiple true flags and a fully
determined set without a default also report `inconsistent_snapshot`. Multiple
undetermined candidates report `unsupported_operation`. The reader checks
whether mapped Properties changed or appeared during the read. The federation
source carries this selection into each Version document and rechecks the
collection. These observations do not establish an immutable Registry snapshot.
Metadata-only snapshots classify the selected fixed Properties before merging
the `Metadata` file. Unrelated domain Properties are not used for those
mappings.

After local document Read and Close succeed, the source rereads the selected
Version's entity Properties, including Epoch and ContentType, and compares
them with the values obtained before file access. Changed Properties report
`inconsistent_snapshot` instead of returning bytes with outdated metadata.
Default selection also rechecks Resource Meta; an exact Version read does not
depend on later changes to the default. Cancellation during Close or either
recheck prevents a document result. File and recheck failures retain their
original outcomes. The shared reader also checks Size, but these observations
do not establish an immutable revision pin or a Registry-wide transaction.
Generic `ReadFileAsync` does not recheck Version metadata.

`OpcUaRegistryWriter` writes scalar Properties; calls create,
get-or-create, delete and attribute Methods; and replaces model-declared
Resource documents through FileTransfer. It supports both entity `Labels` and
Resource Meta `MetaLabels`. Document writes are bounded, start at position
zero, erase the prior contents and close the handle only after the transfer succeeds.
For document replacement, any supplied `expectedEpoch`, including zero,
returns `UnsupportedOperation` before lookup, creation, handle consumption
or transfer. FileType cannot check an epoch at commit. A separate Read or
exclusive file open does not supply that guarantee.
The binding does not advertise or rely on the optional `LockingServicesType`.
It does not treat a host lock as covering document replacement or snapshot
capture without an operation-specific guarantee.
`DeleteByPathAsync` resolves a Group, logical Resource or exact Version
through the mapped collection folders and calls `DeleteAsync` once.
The standard mapping has no atomic collection delete. Collection paths
fail with `UnsupportedOperation` before Browse or Call; separate child
deletes are independent commits.
`DeleteAsync` always sends the required UInt32 `ExpectedEpoch` argument.
Omitting the optional .NET precondition sends `0`. An explicit zero
requires an exact comparison that the native Method cannot express, so
the writer rejects it without dispatch. Nonzero values are sent unchanged.
Projected label keys must be nonempty, fit 512 Unicode scalar values and
contain no C0 or C1 controls. Empty string values are allowed. Typed
extensions do not become string labels. Label and Meta label Methods also
send their required epoch argument. The
caller selects the applicable counter: `Epoch` for Groups, exact Versions and
Metadata Resources, or `MetaEpoch` for document-backed logical Resource
deletion and Meta labels. Sending the argument does not establish that the
Server enforces comparison or performs deletion atomically.

For an engine-backed Server, bind `OpcUaEntityMethodHandler` to the owning
Object, its exact Core path and a host-declared `Delete(ExpectedEpoch: UInt32)`
Method with no outputs. The NodeManager must support asynchronous Calls.
The handler requires `SignAndEncrypt`, an authenticated Session identity,
a host-supplied principal and Core authorization. The host must keep the
Object-to-path mapping current and retire deleted nodes. The handler does
not update a detached `OpcUaRegistryLayout` in place.

The engine checks the counter and removal promises in the deleting
transaction. A metadata-only mapping exposes the sole metadata Version's
epoch, not the Resource Meta counter. A stale guard, future removal date or
attempt to delete the last Version returns `Bad_InvalidState`. Counter
overflow returns `Bad_OutOfRange`. Deleting a sticky default clears stickiness
and selects the newest remaining Version. If the reply is lost or the commit
outcome is uncertain, reconcile the Registry before retrying.

Resource creation results retain the exact Version NodeId and assigned Version
identifier. Both creation Methods reject an empty assigned identifier or one
that differs from an explicit requested Version, including case differences.
If rejected outputs identify a requested file handle and its Object, the writer
attempts an uncancelled Close without writing, retaining any cleanup failure
on the output error. This validates the Method result, not the target's complete
Version metadata or server-side creation semantics.
Both creation Methods check cancellation before calling the Session and after
validating returned outputs, even if the Session ignores its token. Cancellation
after a successful call closes an identifiable requested handle with an
uncancelled token, including UInt32 handle zero, and retains any Close failure
on the cancellation. When no handle was requested, the returned placeholder is
not closed. Malformed output errors retain precedence over later cancellation.
This cleanup releases a handle; it does not undo creation of the Resource or
Version.

`CreateOrReplaceResourceDocumentAsync` composes Resource acquisition and
document replacement. It checks the accepted Core version, compiled
document-bearing collection, request path, required type mappings and byte
budget before calling `GetOrCreateResource` without a creation-time handle.
An omitted or empty Version identifier selects the existing default or lets
the Server assign the first Version; an explicit identifier selects or creates
that exact Version. The writer resolves the returned assigned identifier
through the selected logical Resource's typed `Versions` hierarchy, validates
its `ResourceId`, `VersionId` and other read metadata, and requires the resolved
NodeId to equal the Method result before opening mode 6. It returns the exact
Version identity and `Created` outcome after writing and closing.
The existing `ReplaceResourceDocumentAsync` only resolves an existing Resource
or Version; use the composed operation when creation is allowed. A failed
validation or cancellation after creation can leave the created Resource and
Version in place; the writer does not delete them or retry with another
creation Method. Default selection, validation and document commit are
separate interactions, not one transaction. Other Version metadata changes
remain explicit Property or attribute operations.

Pre-cancelled replacements do not resolve or Open a file. After Open, the
writer checks cancellation before positioning and after positioning or each
Write, including the final chunk and empty replacements. Only a completed
transfer proceeds to an uncancelled Close. If positioning or writing fails,
or cancellation interrupts the transfer, discard the owning Session to
release the abandoned handle. Closing it could commit a truncated document.
Never use a handle on a replacement Session, even with the same user.
Without a write-open request, a nonzero returned handle is invalid. The
client does not close an unsolicited handle. When requesting a file from
`CreateResourceAsync` or `GetOrCreateResourceAsync`,
pass the result's `OpenedFile` to `CompleteCreatedResourceDocumentAsync`.
It binds the Object, handle and opening Session together. A second attempt,
even after a failed Close, cannot consume the same handle again.
The writer closes that handle unchanged, then reopens the same
Object with mode 6 before writing, because a creation-time handle does not
establish truncation semantics. Cancellation or an oversized document still
closes the supplied handle without writing or reopening it. A failed initial
Close prevents replacement. Close is a commit operation, not a rollback:
if its response is lost, reconcile the stored Version before retrying.
Separate create/Open/Write/Close Calls are not one atomic replacement.
FileType has no `ExpectedEpoch` argument. If a caller requires an atomic
epoch comparison, this writer does not support that replacement. Do not
substitute a preceding Read or assume a domain lock covers metadata changes.

On the Server, `OpcUaDocumentFiles.Bind` attaches live FileType services
to an unregistered local Resource or exact Version file. Share one instance
per Registry, and forward Session closure to `CloseSession`. Bind only
local document-backed Objects, not aliases or mirrors. The host authorizes
the complete view and explicitly enables delegated writes. The host also
refreshes projected Properties and notifiers after Core mutations.

Mode 1 reads a pinned copy through EOF (`Size` reports `Bad_NotSupported`).
Mode 2 stages edits without truncation; mode 6 starts with an empty stage.
Logical and exact Opens contend for the same Version. Later default changes
affect new logical Opens, not outstanding handles. If `isUsableDefault`
rejects the selected Version, a logical Open returns `Bad_NotFound` without
trying an alternative. This check is not an access policy. The server checks the
persisted Version lifetime and opening epoch inside the committing transaction.
This internal stale-handle check is not a client-supplied epoch precondition.
Deleting and recreating the same XID cannot redirect an old write. A
successful writing Close commits staged bytes and any domain-derived
attributes together, even if the final bytes match the original. A failed
Write, abandoned handle or unmodified mode-2 Close publishes nothing.
Reconcile an uncertain Close against the exact Version before retrying.

Use `OpcUaEntityMethodHandler.BindGroupCreation` for `CreateGroup` and
`GetOrCreateGroup` on a Registry with one Group collection. Omit them
when the Model declares none. Multiple collections, including empty or
hidden ones, require separately named collection-specific Methods. Supply
the ID allocated from the domain source without reserving it. The handler
checks the exact spelling, Group BrowseName and `Xid` before commit.

Use `OpcUaDocumentFiles.BindCreation` to bind the Group's `CreateResource`
and `GetOrCreateResource` Methods. Supply the Resource collection path, a
side-effect-free domain ID allocator and a resolver for the bound exact
Version file. The resolver must return the matching companion-qualified
BrowseName, not the logical Resource. When multiple document collections
exist, bind separately named domain Methods such as `CreateDocument` to
each collection. The base Methods reject ambiguity before allocation.

The engine checks existence and creates or selects the Version in one
snapshot. An existing pair fails strict creation. An empty ID requests
assignment on creation or the usable default on lookup. A requested write
handle is reserved before publication and released on failure. Creation
requires a valid empty initial Document; otherwise use a complete domain
write. The host owns the `Versions` folder and node registration. Stage
new nodes privately and publish them only after the Core commit. Closing
the returned handle after a Write is a separate transaction.

The production adapter requires `SignAndEncrypt` before Property Writes,
named registry/domain Calls, writable file Opens, file Writes and committing
Closes. A denied operation reports `policy_denied` before its native request.
Only handles opened read-only by this adapter can be repositioned or closed
without that mutation check; the exemption is scoped to the Session, file and
handle, and is removed after a successful Close or a writable reopen. Unknown
handles, including handles returned by creation Methods, require encryption.
A changed channel mode is checked again for each mutation. This does not grant
Roles or Permissions or authenticate an unsecured read; those remain separate
caller and Server responsibilities.

FileType Open validates the Part 20 mode bitmask before native operations.
Read or Write must be selected, reserved bits must be zero, and EraseExisting
requires Write. Append selects the initial position independently of write
access, so mode `9` (Read and Append) receives the same read-handle exemption
as mode `1`; every mode with Write set requires encryption. The adapter sends
the accepted byte unchanged. The Server remains responsible for access rights,
initial positioning and concurrent-open rules.

The adapter rejects non-Good Service, operation and Method argument statuses;
a plausible value cannot override a bad or uncertain status. Good subcodes
remain accepted. Known native failures map to the draft's resolver outcomes.
The original SDK exception, or a `ServiceResultException` carrying the original
status, remains the inner exception. `Exception.Data` retains response headers,
operation diagnostics and Method argument results and diagnostics. Failed
continuation releases remain attached to the original operation failure;
multiple cleanup failures are aggregated rather than replacing an earlier one.
The public message does not copy native diagnostic text. Cancellation remains
cancellation rather than becoming a native error.

Event discovery uses the same Service and operation validation for notifier
reads and Browse pages. A failed page does not become an empty declaration
set. If a failed response returns a continuation point, discovery attempts to
release it as well as any outstanding previous point and retains each cleanup
failure on the original error.
Discovery also requires one ObjectType definition for each event-capable
notifier, at most one ObjectType supertype, Object targets for `HasNotifier`
and ObjectType targets for recognized `GeneratesEvent` declarations. Invalid
declarations are reported rather than filtered out. Returned identities and
the selected notifier must map within the supplied Session namespace table;
discovery does not extend that table. The traversal budgets permit 31 type
edges and 63 notifier edges, with the next edge rejected.
When a Registry and a Group both notify for the same Resource, discovery
reads that Resource once. It checks the depth of each path through the
shared subtree and rejects a reference back to an active ancestor.
Recognized EventTypes must use the xRegistry companion namespace for both their
BrowseNames and NodeIds. Each must directly inherit `XRegistryEventType`, whose
supertype must be `BaseEventType`. Discovery ignores same-named vendor events
and rejects ambiguous companion identities. These checks do not qualify the
companion model version or every event field declaration.
Event discovery also shares page, returned-reference and queued-notifier
budgets across the complete traversal. The defaults are 10,000 pages,
1,000,000 references and 10,000 notifiers, including the selected notifier.
Empty continuation pages consume the page budget; unrecognized event references
still consume the reference budget. A wide notifier tree cannot avoid the
notifier budget by staying within the depth limit. Budget exhaustion reports
`limit_exceeded`, releases any outstanding continuation and retains release
failures on the original error. `DiscoverEventTypesAsync` accepts caller limits;
Subscription creation uses the defaults.
To select notifications that report a change to `name`, check
`notification.Changed?.Contains("name", StringComparer.Ordinal) == true`
after decoding. Do not rely on array order, a fixed index or a server-side
membership operator. An omitted list does not establish which fields changed.

For different subscriber permissions, use `OpcUaRegistryEventSink.PublishToAsync`
instead of broadcasting the same batch. Pass each active monitored item once.
The host checks notifier reachability and event access in `canDeliver` and
checks individual names in `canDisclose`, including names removed by the
transaction. Return false for any name whose disclosure is uncertain. The
sink omits the entire `Changed` list for that item while the SDK still applies
its event filter. Coordinate item deletion and transfer with delivery.
Broadcast only a list authorized for every recipient, or omit it.

`CreateAsync` pins the Session identity before reading `NamespaceArray` and uses
that identity through event discovery and Subscription setup. A changed Session
is rejected rather than applying the previous Session's namespace mappings to
the replacement Session. The checks do not make SDK calls atomic with Session
recovery.

The reader, writer and read source have fake-Session coverage. An in-process
OPC UA Stack server also verifies Session establishment, SpecVersion gating,
event Subscription creation and removal, publishing enablement and native
notification fields, Property writes, Group and Resource Methods, attribute
Methods, expected-Epoch `Delete`, model-resolved Resource
document replacement, created-Resource completion, and FileType byte
readback. The writer workflow uses a `SignAndEncrypt` channel; a separate
`None` case verifies rejection of every public writer operation while reads
remain available. This is client-side admission evidence, not proof that an
arbitrary Server enforces mutation security.
Callers still supply OPC UA type NodeIds for Groups and Resources,
and the `ResourceVersionsType` NodeId for version operations. The binding draft permits
several ways to represent collection names but does not define a deterministic
collection-name-to-ObjectType lookup. `OpcUaRegistryReadSource.OpenAsync` verifies
the selected Registry root before reading its documents. Before returning a
source, it requires exact-name mappings for every Group and Resource collection
in the compiled Model, including collections with no observed instances. Missing
mappings or a document/metadata-only mapping that contradicts the Model report
`unsupported_operation`; the source does not defer these checks until an entity
is requested. An empty Model requires no collection mappings.
The snapshot layout exposes these members of the draft units. It does not
advertise a companion profile URI or certify a host's NodeSet.

| Unit | What to verify on the deployed Server |
|---|---|
| `XREG-Registry`, `XREG-Group`, `XREG-Identity` | The root has the effective `Model` and raw `Capabilities` files, `SpecVersion`, identity and revision Properties. Groups have collection-scoped identities. `Name`, `Description`, `Documentation` and `Labels` are optional. |
| `XREG-Collections` | The owning path uses typed folders with exact `CollectionName` values, even for single and empty collections. |
| `XREG-Resource` | `AddDocumentResource` builds the local logical file and exact Versions. `AddDocumentAlias` projects a same-typed target or exposes only the alias identity and `MetaXref`. |
| `XREG-MetadataResource` | `AddMetadataResource` builds a sole-Version Object with `ResourceId` and a read-only `Metadata` file. It has no domain file, `Versions` folder or model-constant Properties. Do not count it as `XREG-Resource`. |
| `XREG-Capabilities` | The raw file alone is insufficient. Supply the companion codec and verify the canonical typed `CapabilitiesSnapshot` for the same revision. |
| `XREG-Registration`, `XREG-Attributes`, `XREG-Events`, `XREG-Federation` | Check each bound Method, permitted operation, declaration and provider mapping independently. Writable and Full are not inferred from a successful read or a single writable file. |
| `XREG-GroupFederation`, `XREG-StructuredDocuments`, `XREG-NativeSnapshots`, `XREG-NativeWrite` | Separate optional units. The layout does not claim them. Neither a raw file handle nor a decoded domain write implements bounded native snapshot access. |

For a Server snapshot, construct `OpcUaRegistryLayout` with the compiled
Model, enabled capabilities, registered concrete ObjectTypes including
`AttributesType`, and a server-owned
String NodeId. Pass the `GroupType` and `ResourceVersionsType` NodeIds from
the host's xRegistry namespace. Register their domain subtypes in the
Server's type table before building the layout. `AddGroup` and
`AddDocumentResource` reject abstract, unrelated and unregistered Group
and Versions types before attaching the entry.
The root exposes the effective `Model` and enabled `Capabilities` as files
even when there are no Groups. Both are read-only by default.
To expose `CapabilitiesSnapshot`, pass `OpcUaCapabilitiesBinding` with
the registered companion DataType and binary encoding IDs, a body size
limit and a host codec. The codec receives only the standard fields present
in the same committed capabilities as the raw file. Encode them without coercion.
The layout copies the result and checks the same access policy on each
read. A null encoding reports `Bad_NoData`; an oversized body reports
`Bad_EncodingLimitsExceeded` without truncation. Neither disables raw reads.
Retain the layout while handles are open. Publish a new layout for changes
made outside the layout or when the authorized representation changes.

To expose external documents without caching their bytes, include
`"xregistrydotnetexternaldocuments":"locator-only"` in the fixed raw
`Capabilities` file. This is a vendor extension, not a companion field.
It cannot be combined with a writable Capabilities file. Use
`AddExternalDocumentResource` for a credential-free absolute `ResourceUrl`
on the logical Resource and its default Version. `AddRetainedExternalVersion`
accepts either that form or an `ExpandedNodeId` under an explicit domain
mapping for the exact Version. A logical provider reference is not a
delegated Version locator.

The host authorizes locator reads separately for each file. `ContentType`
and `MimeType` mirror the supplied media hint. `Size` reports
`Bad_NotSupported` and an authorized read `Open` reports `Bad_NotReadable`
without creating a handle. Neither status authorizes retrieval. Read the
declared locator from metadata and apply destination policy independently.

To accept full capability replacements, pass an `OpcUaCapabilitiesWriter`
for the same engine, initialized with its current enabled capabilities.
Use a single writable layout. The host maps an authenticated, encrypted
Session to an authorized caller. Core rechecks the write at commit.
`Open(6)` reserves the file exclusively and stages truncation. `Write`
only changes staged bytes. `Close` replaces `/capabilities` in one Core
transaction. The server prepares both views from the normalized response
before committing. A failed write invalidates the stage. Forward Session
closure to `CloseSession` to discard abandoned writes. If the commit outcome
is unknown, the layout disables capability reads and writes until the host
rebuilds it from confirmed state. Refresh other Registry Properties after
commit. This file does not accept patches or combined entity updates.
Supply `OpcUaEntityRevision` timestamps in UTC at 100-nanosecond precision.
The layout rejects values at or before 1601-01-01T00:00:00Z, `DateTime.MaxValue`
and any value that cannot round-trip through the SDK's `DateTimeUtc`.
`CreatedAt` may be later than `ModifiedAt`.
Supply `Description`, `Documentation` and `Labels` on the revision when
present. A null label map omits the container; an empty map retains the
empty container. The snapshot uses the exact key in namespace index 1 for
each String Property. Core-backed writes must satisfy both Core map-key
syntax and the UA QualifiedName limits. Typed extensions do not become labels.
Reserve the root's `/` and `#` suffixes for the generated hierarchy and
Properties. `AddGroup` creates all declared Resource folders, even empty
ones. Pass the default Version's exact path to `AddDocumentResource` and
use `AddRetainedVersion` for other retained Versions. The logical file shares
the default Version's bytes.

Call `AddDocumentAlias` after adding the target and all its Versions. Use
Resource paths without view suffixes. The compiled model must share the
Resource definition, including across `ximportresources`. The target XID
is case sensitive. The effective `Model` file expands imports and cannot by
itself establish that two collections share a type. For imported types,
supply `resolvedModelSource` on the reader or Session connection. Return the
independently verified, include-resolved source for the requested root and
current revision. The reader compiles it without external acquisition and
compares its effective model to the complete file. A mismatch fails with
`inconsistent_snapshot`; equal structures alone never establish a shared type.

The alias keeps its own qualified identity and `MetaXref`.
An accessible local target supplies the default, Meta, retained Versions
and bytes under source-relative XIDs. Projected files require both grants.
Missing targets, a second alias hop and `exposeTarget: false` produce
only the source identity and `MetaXref`. No `ExternalReference` is inferred.
Set `exposeTarget` only for a snapshot whose audience may see the target
metadata. Publish separate layouts for different visibility policies and
rebuild on changes. The Core document view remains unexpanded.

`AddMetadataResource` takes admitted raw JSON,
checks the assigned identity and preserves the original bytes in `Metadata`.
An exact read checks the raw Resource XID before projecting the Version XID.
Given an exact document Version NodeId and its `OpcUaResourceTypeBinding`,
`OpcUaSessionAdapter.ReadVersionIdentityAsync` follows inverse `Organizes`
to `Versions`, then inverse `HasComponent` to the logical Resource. It checks
the xRegistry namespace URI and concrete types in the same Session. The
Resource's default `VersionId` does not identify a retained Version.
For document files, pass the Version's `contentType` to mirror `ContentType`
in the standard `MimeType` hint. The reader never substitutes that hint for
the xRegistry attribute. The snapshot does not advertise a remote cache
or a domain file for metadata-only state. Even a zero `Size` cannot turn a
metadata-only catalog entry into a document, and `Bad_NotReadable` does
not turn a provider locator into a document URL.

Each file's authorization callback returns a stable, nonempty view identifier
only when the Session can read that entire revision. Return `null` to deny.
`Open` pins the Session and view. A changed or revoked view denies `Read`
without returning substitute bytes. Typed Properties have separate access
rules. Call `layout.CloseSession(sessionId)` from the node manager's
`SessionClosing` callback to release abandoned handles. Before registering
the root, the host supplies domain Properties, access rules and any event
links. The layout checks that supplied types are concrete;
the host verifies their companion ancestry. Rebuild for a new snapshot.

Supply the Session-local `GroupCollectionType` and `ResourceCollectionType`
NodeIds in `OpcUaRegistryTypeMap`. Direct Group reads also require the
Group collection type. The reader selects a typed folder by its exact
String `CollectionName`, not by its BrowseName or a Property on an entry.
It never substitutes an entry directly beneath the Registry. Resolve the
Resource collection folder before reading its entries.

The owner normally uses `Organizes`. For a domain-specific forward
hierarchical Reference, supply `collectionReference` on the layout and
reader or Session connection. The callback receives the owner NodeId and
exact model key. Return the declared ReferenceType NodeId or null for the
default. Folder entries always use `Organizes`. The host must let a caller
who can read an entry's identity browse its owning path and read the folder's
`CollectionName`. The layout retains empty folders. Duplicate views or
duplicate IDs in one folder are errors; equal IDs in different folders
remain distinct.
Group, logical Resource and exact Version reads accept an absent `Name`
Property, but a present `Name` must be a String.
The compiled Model supplies the singular names for Group, Resource, Version
and Resource Meta identifiers. `GroupId` becomes `<GROUP>id`, and `ResourceId`
becomes `<RESOURCE>id`. A projected metadata-only Meta receives that
identifier and its XID from the selected Resource. A conflicting value in the
Metadata file is rejected.
Resource document views do not copy default-Version attributes onto the
Resource. Meta retains the default selection, and Version entries contain their
own attributes. If Resource and Meta observations select different Version
IDs during projection, the source reports `inconsistent_snapshot`.
Resource and Meta aliases retain their source identity and `meta.xref` without
copying target attributes. Alias Version and Versions-collection document
views report `unsupported_operation` with `cannot_doc_xref`. A document read
is a separate operation and can follow one local alias hop.

The caller declares whether `ResourceUrl` identifies a domain document or a
provider locator. A selected domain-document URI is projected using the
Model's `<RESOURCE>url` name. A provider locator remains outside Core document
metadata. A relative document URI requires an explicit absolute base, and
embedded credentials are rejected. When `ResourceUrl` and `ExternalReference`
are both present, the caller's conflict policy selects one or reports
ambiguity. An OPC UA ExpandedNodeId remains an unfetched native descriptor,
not a Core URL.

The source rejects an immutable Registry context because Browse and Read
observe live state. Its rechecks can detect changed observations, but do not
establish a Registry-wide transaction or detect every intervening change.
The reader shares its page and reference budgets across the Registry root and
all candidate views during collection selection. It completes each view's
Browse before selecting its Groups and releases an outstanding continuation
when a budget is exhausted. This supports reads, but the base Group creation
Methods do not select a collection-qualified domain creation operation.
An absent Model FileType, malformed Model JSON or Model compilation failure also
reports `unsupported_operation`, retaining the original failure and diagnostic.
Transport, access, integrity, budget and capture failures, cancellation and
other malformed native operations retain their own outcomes; these failures do
not establish that the Model is unsupported.
The source does not provide API views
because the binding exposes no retrievable Core API URL. Metadata-only
`MetadataResourceType` Resources with `hasdocument=false` and `maxversions=1`
are projected from their read-only `Metadata` FileType. Resource Properties
are read while that file handle pins the committed revision; exact Version
selection requires an observed `VersionId`. Missing identity reports
`unsupported_operation`; an observed different ID reports `not_found`.
The source does not invent a
`Versions` hierarchy or document bytes. `MetaDeprecated` is decoded only when
its ExtensionObject encoding resolves to `DeprecationDataType`; its optional
fields retain their JSON types. Other model-defined Properties are projected
when their BrowseNames map to non-system attributes in the compiled Registry
Model. For `ResourceType` metadata, the reader excludes the inherited
namespace-zero FileType `Size`, `Writable`, `UserWritable`, `OpenCount`,
`MimeType`, `MaxByteStringLength` and `LastModifiedTime` Properties from
modelled attributes. A Property with the same BrowseName text in a domain
namespace can supply the attribute, but an inherited FileType Property cannot
satisfy a required model attribute. FileTransfer still reads the
namespace-zero `Size`. The reader uses `ContentType` for `contenttype` and
does not substitute `MimeType`.
On a logical Resource, the reader excludes `Meta`-prefixed Properties from the
delegated Version attributes. Resource Meta reads accept only the
exact `Meta` prefix and remove it before mapping the attribute name. Exact
Versions and structured fields retain that prefix when present. ExtensionObject
values must resolve to a DataType. The reader converts ASCII uppercase letters
in structured field names to lowercase and validates each JSON value against the
model. Unmodelled extension Properties are not projected. The source preserves
OPC UA `ExternalReference` values as unfetched descriptors.
Federation can resolve external Resource and Version targets only through a
caller-injected trusted provider lease; it verifies the target Registry, model
and node roles,
application identity, namespace mapping and origin-relative XID before
returning a target node. Application identity and namespace mapping are checked
before browsing the selected Registry or opening its Model and Capabilities
files. Captured external identities retain URI and identifier values, not table
indexes; each target mapping uses that Session's current namespace table.
`OpcUaExternalNodeId.ParsePortable` reads a Part 6 ExpandedNodeId without
table indexes. Use `svu=` for an explicit Application URI, or supply the
source Application URI separately. Encode semicolons in URI fields as `%3B`.
Only the URI fields are decoded; a string identifier keeps its delimiters.
Application and namespace comparisons preserve case and URI spelling. Neither
the `svu=` value nor the caller's source identity grants access to an endpoint.
`ResolveExternalTargetAsync` requires the caller to retain and supply the
reference's logical Resource or explicitly exact-Version role. A target XID
that contradicts that role is rejected before resolving its Group hierarchy;
the successful result retains the checked role. An unknown role rejects before
provider acquisition. A native `ExternalReference` must select a document
Resource whose actual type derives from `FileType` or is `FileType` itself.
Metadata-only Resources remain readable locally but cannot serve as native
document targets. Exact Versions must belong to the verified `Versions` hierarchy.
`OpcUaRegistryReader.ReadOriginRegistryAsync` separately reads the logical
Resource's `OriginRegistry` Variable, without selecting its default Version.
The adapter checks the Variable's declared DataType and the ExtensionObject's
encoding DataType against the supplied RegistryOriginDataType NodeId. It
decodes the three scalar fields in order from binary, rejects malformed or
trailing data and limits the encoded body to 64 KiB. URI spelling, identifier
kind and source table indexes remain unchanged. When the SDK has decoded the
ExtensionObject body, the adapter checks the body's DataType identity and uses
its binary encoder before reading the three scalar fields. It does not convert
through JSON. Native encoding failures retain their status and cause; both raw
and decoded bodies have the same byte limit. The reader rejects missing,
duplicate or non-Variable properties and mixed or incomplete origin forms.
The returned `OpcUaRegistryOriginValue` is an untrusted source value, not a
provider binding or portable stored identity.
`OpcUaRegistryOrigin.CaptureAsync` resolves the application/root form through
the source Session's tables and rejects disagreement between `ServerUri` and
the root's resolved application. The stable-URI form needs no native tables
and acquires no manufactured root. Origin equality compares exact URI text,
identifier kind and value; opaque identifiers compare their bytes.
`ResolveOriginTargetAsync` compares that captured origin with a separately
configured or verified origin before invoking the provider resolver. The
resolver receives the approved origin and external target identity, not an
endpoint inferred from an Application URI. For an application/root origin,
the target application must agree and the independently bound root must map
to the lease's selected Registry root before any Registry documents are opened.
Failures after lease transfer dispose the lease and retain disposal failures.
Successful results retain the admitted origin alongside the checked XID and role.
The low-level `ResolveExternalTargetAsync` remains available without origin
admission; its result has no origin.
`ResolveExternalResourceAsync` composes those operations for a concrete source
XID and explicit role. It reads the logical Resource's origin for either role,
resolves it in the source Session and compares it with the independent binding
before reading the selected Resource or exact Version reference. A missing
selected reference reports `not_found`; the operation does not substitute the
other role or select a default Version. Invalid source-role combinations and
pre-cancelled requests reject before source reads. This is a source-directed
read sequence, not a new atomic snapshot guarantee.
Origin-admitted results expose an `OpcUaFederationSourcePin` containing the
origin, concrete target XID, logical/exact role and portable remote Node
identity. `HasSameSource` compares the origin/XID/role key independently of
document bytes; different origins or Registry roots remain separate. Equivalent
escaped XID segments compare by their decoded value without case folding.
`Serialize` and `Parse` provide a versioned local JSON receipt bounded to 64 KiB.
This is an implementation storage format, not a standardized wire format.
It preserves all four native identifier kinds and contains no endpoint or
Session table indexes. The host owns durable storage and must supply current
independent trust configuration when reopening a receipt; stored origin text
does not authorize acquisition.
`ResolvePinnedTargetAsync` remaps the retained Node identity through the new
Session and rejects a changed target XID before resolving its hierarchy.
`ResolvePinnedExternalResourceAsync` also rereads the source Resource's current
origin and selected reference; a changed portable Node identity rejects before
provider acquisition. A changed origin or authoritative form is a different
source, not an update to an existing pin. Failed target validation disposes the
acquired lease. Real-server cases flush both origin forms to a host-managed
file and reopen it before selecting a different endpoint for the same
application. The replacement Server assigns the Registry namespace a different
index. The checked result has a new Session-local NodeId and locator but retains
the exact serialized pin, XID and Version bytes.
No automatic pin store, non-OPC-UA target router or native server-side
origin publication is provided. These boundaries still prevent presenting this
as the complete `XREG-Federation` proxy workflow.
Cancellation already requested at resolver entry prevents provider acquisition.
If acquisition returns a lease after cancellation, the resolver disposes that
lease before propagating cancellation. A disposal failure is retained under
`OpcUa.TrustedProviderDisposeFailure` without replacing the cancellation.
Event type discovery, notification decoding and
Subscription management provide client-side support for native xRegistry Events.
Discovery reads `IsAbstract` on recognized companion EventTypes. An abstract
declaration or a value other than Boolean `false` cannot establish a concrete
event. See [event routing](events.md) for the server's direct notifier links
and the choice of a surviving notifier during deletion.
Both native deprecation transitions map to Core's
`io.xregistry.<entity>.deprecated` action. Decoded events retain the concrete
`EventType` NodeId, so a consumer can distinguish setting or changing deprecation
from removing it without inventing a Core `undeprecated` action.
Before decoding and before delivering a recognized notification, the wrapper
checks the original Session and Subscription identity. If either has changed
or cannot be read, it raises `NotificationFailed` with `unavailable` instead of
using the old discovery results. SDK recovery does not repeat discovery. The
caller must create a new wrapper for the replacement Session. These checks do
not make the final identity check and the event handler invocation atomic.

Creation registers a nonpublishing Subscription before creating its event
MonitoredItem and retains the returned Subscription ID and Session token.
The wrapper validates the MonitoredItem Service, operation and `EventFilter`
select-clause results. A null filter result is accepted. A rejected common field
prevents creation. `Epoch` and `MetaEpoch` are required when the discovered
EventTypes need them. Rejections of other fields are available in
`FilterIssues`, including the field name, index, native status and diagnostic
information. If a selected field is unavailable for an individual event, the
wrapper reports the field and native status through `NotificationFailed`
instead of delivering an incomplete event.
The SDK updates its local publishing state without exposing an uncertain
publishing result, so the wrapper repeats the enable request with the retained
token and requires a Good result before returning. The SDK's first publishing
request is not token-pinned and can race Session recovery.
If MonitoredItem creation or publishing fails, cleanup is attempted without
the caller's cancellation token. When cleanup also fails, an `AggregateException`
retains both errors. If an ID was observed, its `Exception.Data` contains the
`OpcUa.SubscriptionId` and an `OpcUa.PendingSubscription` wrapper that the
caller can stop again while the original Session remains available. Cancellation
remains an `OperationCanceledException`, with a cleanup failure retained under
`OpcUa.SubscriptionCleanupFailure` and, when available, the same pending metadata.
If the creation response is lost before the ID is known, the exception has
`OpcUa.SubscriptionCreationOutcomeUnknown` set to true. A remote Subscription
may then remain until its lifetime expires or the Server removes it.
The connection remembers each event Subscription ID it observes, including IDs
from failed setup, for the lifetime of the connection. The default limit is
65,536 distinct IDs. An `OpenAsync` overload accepts a different positive limit.
When the limit is reached, creation reports `limit_exceeded` before sending
another CreateSubscription request.
If the Server returns an ID already remembered by this connection, creation
reports `unavailable` and includes `OpcUa.SubscriptionId`,
`OpcUa.SubscriptionIdReused` and `OpcUa.SubscriptionCreationOutcomeUnknown`
in the exception data. The wrapper detaches its local Subscription without
deleting that ID, because the response may identify an existing Subscription.
The newly created remote Subscription, if any, may remain until it expires or
the Server removes it.

The client acknowledges a delivered event's sequence number and Subscription
ID in a subsequent `Publish` request. This acknowledges receipt, not durable
processing or the authenticity of an event received over `None`. Use
`SignAndEncrypt` unless the deployment explicitly permits an unsecured
channel. The live client does not offer Event History or promise replay
through `Republish`. Historical access requires separate discovery and
authorization; a live Subscription is not evidence of that capability.

The wrapper deletes its dedicated Subscription and its monitored item in
one `DeleteSubscriptions` request. It deliberately does not issue a separate
`DeleteMonitoredItems` first: a subsequent failure to delete the Subscription
would leave it active but unable to deliver events during retry. Cleanup does
not depend on `CloseSession` or its `deleteSubscriptions` option.

Pre-cancelled Subscription removal leaves the Subscription and its notification
handler intact. Each deletion request issued by the wrapper carries the retained
Subscription ID and original Session authentication token. A Good result confirms deletion.
`Bad_SubscriptionIdInvalid` means the original Session no longer owns that ID,
which can also indicate a transfer to another Session. Other failures retain
their native status and permit another attempt while the original Session
remains available. If the Server still owns the Subscription, notifications can
continue after a failed deletion.
After a confirmed removal or loss of ownership, the wrapper detaches and disposes
the local SDK Subscription without issuing another deletion.
`OpcUaSessionConnection` keeps the SDK's default Subscription manager and
guards its unresolved-response path. When neither that manager nor the Session
can dispatch a response that reaches the guard, the guard ignores a remembered
event Subscription ID instead of allowing an orphan deletion under the current
Session. Other unknown IDs still use the SDK's orphan cleanup. The connection's
`IgnoredEventSubscriptionPublishResponses` counter records responses consumed
by the guard. Responses discarded earlier by the SDK are not counted.
A retained reference to the disposed SDK object can still show its old ID and
`Created` state, but it is no longer in the Session's Subscription collection.
The guard cannot distinguish an old response from an unrelated Subscription
that later uses the same ID. It can therefore suppress cleanup for that
unrelated Subscription, or the SDK can dispatch an old response to a live
Subscription before the guard sees it. New event wrappers reject remembered
IDs, but other Session users and SDK recovery are not subject to that check.
IDs assigned by SDK recreation are not necessarily remembered.
When the caller's token is cancelled, SDK `Bad_RequestInterrupted` becomes
cancellation with that token and the native failure retained as its cause.
Without caller cancellation, the same status remains a native failure.
If the wrapper observes a changed Session identity or a different native
Subscription ID before stopping, Stop and Dispose report `unavailable` without
replacing the retained ID. This also applies when the SDK transferred the
Subscription. The wrapper does not yet distinguish transfer from recreation.
It does not delete a recreated Subscription in that case, and the original may
remain on the Server until its lifetime expires. Session recovery can also race
the identity checks and local detachment, so the wrapper cannot establish cleanup
for every creation or recovery race.
Real-server cases cover one and repeated Service failures, cancellation while
the server holds the deletion request, an already-removed remote Subscription,
Session replacement and first and repeated deletion attempts racing replacement.
They check that deletion uses the original Session token. Other cases cover
failed setup, cleanup and cancellation, including a lost creation response.
Concurrent Stop and Dispose calls await the same deletion task rather than
returning while deletion is still in progress. The initiating caller's token
controls deletion; a later caller can cancel its own wait without cancelling
that deletion. A failed deletion permits a later retry; a completed deletion
remains completed. A real-server test pauses `DeleteSubscriptions` to verify
these waiting and cancellation boundaries. Another holds a Publish response
until after deletion and verifies that the guard consumes it without a second
request. A separate test injects a remembered ID into a response after Session
replacement. It does not establish that a response issued under the old Session
can arrive after replacement.

A two-server test resolves a caller-authorized metadata-only Resource to an
exact target Version, reads its FileType bytes, and verifies the selected XID,
ContentType and bytes. The target uses alternate Group/Resource collection
names and distinct ObjectType NodeIds supplied through the caller mapping.
Endpoint security policy remains the caller's choice; this binding does not
impose a secure-only default. It does not claim OPC UA API conformance. The
generic Federation package has no OPC UA stack dependency.

Invalid writes use existing Core errors such as `invalid_attribute`,
`unknown_attribute`, and `required_attribute_missing`, with the Version path
and precise underlying attribute diagnostic. Failed edits retain existing
metadata, Version allocation, outbox batches, and publication generation.
Adding the compatibility declaration validates existing Versions, including
nondefault Versions; incompatible model transitions fail atomically with
`model_compliance_error`. The declaration survives frozen-model restart.
Readonly input is ignored and defaults are applied by Core before domain checks.

Malformed common catalog data in an offline consumer reports `invalid_package`,
including URI user information. Explicit selection/access-policy denial still
reports `policy_denied`.

## Publication snapshots and channels

Loading the Publication model into a Core-only HTTP host exposes its modeled
collections, not Publication support. The host does not advertise or serve a
Publication context unless an adapter explicitly configures it.

`PublicationChannelStore` in `XRegistry.Publication.Server` stores exact
manifest bytes and the supplied objects named by their descriptors. It checks
the manifest size before parsing and the object size before copying. It
verifies SHA-256 against the retained copy. Candidate
validation and storage preparation use independent read-only streams over
that copy. When publication only needs to verify an existing object, the
store checks it in chunks without buffering the full document. Replay grows
its buffer as bytes arrive, up to the pinned size. The store rejects a changed
object at an existing
reference, and commits new objects with the channel-head update in one
`IRegistryPersistence` batch. A channel update must supply the current epoch;
the publication scope remains fixed after channel creation. Before preparing
a replacement, call `OpenChannelAsync` and retain the returned scope, snapshot
descriptor and channel epoch. Pass that epoch to `PublishAsync`, even if a
second publisher selects the same manifest again. A stale candidate must
not acquire a newer epoch and overwrite the winner.

The store writes heads for manifests retained under its own storage access.
It does not offer a foreign-head write operation. `PublicationReadClient`
can open a channel that selects a foreign manifest. It authorizes the
manifest separately and compares its scope before reading the Registry.
A persistence provider must implement generation-checked atomic commits to
support writes. With read-only persistence, the store can open an existing
head but rejects publication and channel deletion.
An epoch mismatch raises `PublicationChannelConflictException` with Core's
`mismatched_epoch` diagnostic and both epoch values. A channel that has not
been created has comparison epoch zero. Zero is not a wildcard for an
existing head, and there is no unconditional update option. When a valid replacement also changes
scope, a stale epoch reports the mismatch before the scope check. A stale
epoch is also reported before prospective storage-access validation or
extension validation.

The store validates the selected storage access and the complete open record
before committing. Invalid storage access leaves an existing head and retained
objects unchanged, or leaves an uncreated channel absent. The store captures
its access parameters at construction. `PublicationStoredObject` also copies
the parameters in its supplied descriptor. Later changes to the caller's
dictionaries cannot change those retained references. Supply `canWriteChannel`
bound to the authenticated publisher to authorize the parsed channel path
and `Create`, `Update` or `Delete` access. The store checks on entry and
again before committing each prepared batch. A denial returns `policy_denied`
without retaining candidate objects or changing the channel. Without this
callback the in-process writer is for trusted callers only. The store does
not automatically validate the captured Core graph.

For a manifest with `requiredExtensions`, or when a `candidateValidator` is
configured, the store checks the channel epoch and releases that persistence
snapshot before invoking validators. Each required extension must have a
registered `IPublicationExtensionValidator` and supplied bytes. The validators
read the candidate manifest, Registry and documents from the supplied objects,
not from a network binding. Validators for optional extensions are not invoked
automatically. For `source-snapshot`, at least one required validator must
implement `IPublicationAtomicSourceCaptureValidator`. The library supplies no
source-specific provenance validator. The caller must trust its validator to
check the source evidence. Supplying bytes for another Registry's Version does
not establish that the referenced Registry can serve those bytes.

The optional `candidateValidator` runs after required extensions, including
when no extension is required. Cancellation stops waiting for either
asynchronous validator. A late result cannot open the snapshot or advance
the channel. A host can use the callback to run the existing captured graph
checks before publication:

```csharp
var store = new PublicationChannelStore(persistence, storageAccess,
    candidateValidator: async (candidate, cancellationToken) =>
    {
        await CapturedRegistryReadSource.FromPublicationAsync(candidate,
            budget: new FederationReadBudget(), cancellationToken: cancellationToken);
    });
```

That reader checks model, containment and several metadata constraints. It also
checks Catalog metadata on every Version whose Resource model explicitly
declares the exact Catalog compatibility URI, including metadata-only Versions.
These checks use the Federation work budget and do not contact advertised
Registries or verify the compatibility declaration. The reader also checks an
API Group's format when its model singular is `apigroup`, and each `api`
Version in that Group for a valid format and agreement with the Group. For a
resolvable API alias, it also checks the target Versions against the referring
Group. A non-null Group format must be a valid identifier string. It does not
validate API document languages.
It checks Message Group selectors and context-free Message
Version metadata when the corresponding model declares the exact Message
compatibility URI. It checks local base Message and Schema Resource reference
types against the captured model and applies owning Message or Endpoint Group
constraints when both model declarations select that contract. It does not
resolve referenced Resources, compare a Schema URI with the Resource's
binding-specific self URL, materialize inherited definitions or verify model
compatibility.
For Groups whose model declares the exact Endpoint compatibility URI, it
checks authored usage, option shapes and templates after excluding contained
Resource collections. Known media-specific protocols receive their authored
media checks. HTTP alone does not establish that an Endpoint is for media.
The reader does not resolve template variables, acquire endpoints or establish
runtime media compatibility. The direct `CapturedRegistryReadSource`
constructor does not run these Catalog, API format-identifier, Message or
Endpoint checks. The reader does not establish complete Core graph or domain
conformance. The host must await all applicable checks and propagate their
failures. Omitting the callback leaves graph and domain validation to the
publisher. A linked
candidate must supply every associated object the callback reads. This path
does not fetch missing bytes from the origin.

Candidate validation permits 4,096 Version reads and 64 MiB in total by
default, including manifest and Registry reads. `maxValidationReads` and
`maxValidationBytes` configure those limits. `maxDocumentBytes` still limits
each object. These limits cover reads through the candidate snapshot, not a
validator's own processing or independently acquired resources. A missing
candidate object, unsupported extension, failed validator, cancellation or
exceeded limit prevents the head update. The store rereads the channel after
validation, so an intervening update reports an epoch mismatch. Validation runs
once per `PublishAsync` call. Unrelated persistence retries do not rerun it.

`PublicationChannelStore.OpenReadBinding()` creates an in-process
`IPublicationReadBinding` for the store's captured Registry access context. It
selects channel scope, head and epoch from one persistence snapshot and verifies
the retained manifest. An exact Version read opens a persistence snapshot and
checks the retained reference, byte size and digest. Equivalent encoded XIDs
match, but identifier case remains significant. The caller owns the returned
read-only stream, which remains usable after the binding is disposed. A
selected head remains readable after channel movement, deletion and a durable
store reopen while its objects remain retained.
An overload accepts a thread-safe Version policy callback. It checks the
stored reference before loading retained bytes, after each chunk it buffers,
and before each read from the returned stream.
A denial reports `policy_denied`, even when the stream was already open.
The same callback protects the manifest selected by a channel read, including
while the store buffers it. If access is denied, the binding does not report
a head.
The deployment supplies the revocation state and still authorizes channel
and Registry access separately.
Pinned offline bundle replay also accepts a Version policy. It checks the
stored manifest and every required object before reading and before returning
the bundle. It cannot revoke bytes already delivered to the caller.

Channel opens, offline replays and binding Version reads check cancellation after
snapshot acquisition, each retained-byte read and snapshot disposal.
Cancellation at those points prevents returning a channel, replay bundle or
Version stream even if persistence returns normally. These reads attempt to
dispose every opened stream and snapshot. If reading or cancellation fails, a
later disposal failure is retained on that exception under
`Publication.StreamDisposeFailure` or `Publication.SnapshotDisposeFailure`.
When reading succeeds but disposal fails, the disposal failure is reported.

The binding serves only the store's own Registry access context. It does not
resolve other Registries or expose a network endpoint. The caller must authorize
each selected channel, Version and referenced Registry, and must route other
access contexts through separately authorized bindings. The binding does not
validate the complete captured Core graph.

`PublicationReadClient` checks cancellation after binding acquisition, channel
metadata and document reads, and disposal of its stream and binding. A binding
or stream that returns normally after cancellation cannot cause the reader to
return document bytes. The reader attempts to dispose a binding received after
cancellation and a stream returned by an interrupted open. If an operation has
already failed, a later disposal failure is retained on that exception under
`Publication.StreamDisposeFailure` or `Publication.BindingDisposeFailure`.
When reading succeeds but disposal fails, the disposal failure is reported.

When an unrelated write changes the persistence generation, the store rereads
the channel before retrying, and publication also rechecks retained objects. It
makes at most eight attempts to publish or delete a channel. A changed channel
epoch reports `mismatched_epoch`. If unrelated writes exhaust the attempts
while the epoch still matches, the store reports `RegistryConcurrencyException`.
It does not retry an uncertain commit outcome.
After a channel-head update times out, read back the head and epoch before
retrying. A matching head confirms the intended snapshot is selected, not
which request selected it. If the head changed to a different snapshot,
reconcile that change before issuing another conditional update.

Publish and delete check cancellation after acquiring a persistence snapshot
and after preparing a commit. If cancellation is observed at either point, the
store attempts cleanup without committing. Once persistence confirms a commit,
later cancellation does not report the mutation as uncommitted. If candidate or
snapshot disposal fails after that confirmation, the store raises
`PublicationChannelCommittedCleanupException` with the channel identity and the
cleanup failure. This exception is a `RegistryCommittedCleanupException`. If
persistence reports a confirmed commit followed by cleanup failure, the channel
exception retains the persistence exception as its inner exception. The channel
change remains committed.

When a read, preparation, commit or cancellation has already failed, later
candidate and snapshot cleanup failures remain on that exception under
`Publication.CommitDisposeFailure` and `Publication.SnapshotDisposeFailure`.
If a concurrency conflict has a persistence or engine cleanup failure,
`RegistryConcurrencyException.HasCleanupFailure` identifies it, and the store
retains the conflict and does not retry. It also stops when disposing a
candidate or snapshot after a conflict fails. If the final conflict reread fails,
its exception retains the original conflict under
`Publication.PreviousConcurrencyConflict`, and a separate reread-snapshot
cleanup failure is retained under `Publication.ConflictSnapshotDisposeFailure`.

Manifest and open-record parsers interpret byte sizes and channel epochs as
exact, non-negative integer values under Core's numeric rules. Decimal and
exponential spellings such as `790.0` and `79e1` are accepted without
floating-point conversion; fractional and negative values are rejected.
`RegistryJsonLimits` applies to numeric tokens, including nested descriptors.
Parsing retains the received bytes. Equivalent numeric values do not imply
equal Snapshot IDs because manifest identity covers exact bytes.

Reference comparison decodes XID segments once and compares Group, Resource
and Version IDs case-sensitively. Equivalent percent-encoded spellings identify
the same entity. Different-case IDs do not. Snapshot Resource IDs must match the
manifest's lowercase SHA-256 hex value, and the Version ID must be `manifest`.
Parsing does not rewrite the manifest, descriptor or open record. Captured
view-Version uniqueness remains case-insensitive.

The channel store keeps case-insensitive uniqueness indexes for its own Group
and channel identities, while opening and updating a channel requires the exact
IDs. A conflicting creation cannot replace an existing channel, and a rejected
case collision does not advance its head or epoch. These indexes do not create or
validate Core Group entities through `RegistryEngine`.

`DeleteChannelAsync` removes the channel and records its exact decoded Resource
identity in the same persistence batch. The store rejects recreation of that
identity, including equivalent percent-encoded spellings, and retains the
manifest and object bytes. A different-case Resource ID is a distinct identity
and can be created after deletion. Active sibling IDs remain case-insensitively
unique. The caller supplies the current epoch, and a stale deletion leaves the
channel unchanged. This operation does not delete a Core Resource or enforce an
adapter's authorization policy.

Publication byte descriptors using Git require complete commit object IDs.
Descriptors using OCI, including File OCI layouts, require lowercase SHA-256
digests instead of tags. The parsers reject mutable or missing selectors, and
the reader checks again before opening a programmatically supplied channel
head. These checks do not authorize acquisition or select an alternate
binding. Document-tree and extension bindings retain their own selection rules.

A channel selection is a Resource reference, not a byte descriptor. It can use
a Git ref or OCI tag, subject to the selected binding's rules. The open record
retains that selection and its observed epoch. Replay uses the pinned manifest
and document descriptors without resolving the channel selection again.

Parsed references and programmatic channel access use the same endpoint
guard before the binding resolver runs. Endpoints must be well-formed absolute
URIs without embedded user information; local path spellings are not converted
into File access. This check does not authorize a destination or replace the
selected binding's endpoint and parameter rules.
An explicit empty user-information component such as `https://@host` also
rejects; URI normalization does not remove that declaration before validation.
Selected built-in bindings reject unknown parameter names before acquisition.
Publication and Federation share that vocabulary through `XRegistry.Models`;
separately named extension bindings retain their caller-supplied parameters.
Parsing and acquisition apply the same Models declaration rules for
HTTP roots, Git repositories and paths, OCI repository locators, and File layouts.
A rejected value produces `invalid_binding` with its reference-relative pointer;
the resolver is not invoked for that access context. Parsed descriptors and
offline contexts also reject unknown built-in parameters without acquiring the
referenced object. OPC UA access requires a host-bearing endpoint without a
query or fragment and a non-empty `registryroot`; optional `applicationuri`
and `transportprofileuri` values must be well-formed, credential-free
absolute URIs. The adapter preserves their spelling for endpoint matching. It still
validates the selected transport and portable NodeId grammar.

`HttpPublicationReadBinding.OpenAsync` opens one explicitly selected HTTP
Registry through `HttpFederationReadSource`. HTTP access has no supported
parameters. `XRegistryHttpClientOptions` supplies destination-scoped credentials
and network policy. The binding retains the selected endpoint spelling,
requests the advertised root itself and owns its HTTP source.
A caller can share a `FederationReadBudget` across binding sessions.

The binding reads `scope`, the complete `head` and `epoch` in one HTTP Meta
response. It reads document bytes by exact Version XID and reports an external
document redirect as unsupported without fetching its target. The caller owns
the returned stream, including after the binding is disposed.
`PublicationReadClient` checks subsequently retrieved bytes against the
selected descriptors. The Meta response does not establish a Registry-wide
transaction. The reader copies the channel access parameters before acquiring
the binding and copies the selected head descriptor before disposing that
binding. Later changes to those dictionaries cannot redirect retrieval or alter
the retained open record.

`FilePublicationReadBinding.OpenAsync` requires an explicitly authorized local
boundary for the selected File endpoint. The access parameters select
`document-tree` or `oci-layout`. The latter also requires a reference. The
binding reads channel Meta and exact Version documents through that selected
source and retains the original access parameters. The caller owns returned
streams after the binding is disposed.

An OCI layout tag is resolved again when a new binding session opens. Use a
digest reference when the same OCI root must be selected across openings.
Missing or changed Version bytes are rejected instead of substituted for a
pinned descriptor.

`GitPublicationReadBinding.OpenAsync` acquires the selected Git reference using
the configured transport, credentials and trust options. `OpenSnapshotAsync`
accepts a caller-acquired snapshot. The caller must authorize the repository and
acquire the requested mutable ref. Both expose the resolved commit ID and reject
a complete object ID that does not name that commit. An annotated-tag object ID
is not a commit pin. SHA-1 snapshots require an independently trusted lowercase
SHA-256 of the selected `registry.json`. A supplied commitment is checked
against that root. The binding reads channel Meta and exact Version bytes
without a checkout. The caller owns returned streams after disposal. These checks
do not establish authorship or retention of the selected objects.

`OciPublicationReadBinding.OpenAsync` uses a caller-authorized, caller-owned
Distribution transport for the selected repository. It resolves the
selected reference once per binding session and exposes the verified root
digest. Disposing the binding closes its snapshot, not the caller's transport
or streams already returned to the caller. A later binding session resolves
the recorded reference again.

Publication scope and provenance URIs are checked as authored absolute
URIs. Their spelling is preserved for comparison and replay.
OPC UA Publication references require a portable, non-null Registry root
NodeId. A decoded namespace URI must be absolute, and its spelling is
preserved when matching the Session's `NamespaceArray`.
Optional Application and Transport Profile URIs must be absolute
and cannot contain credentials.
MQTT references must name a TLS broker and a concrete `topicbase`.
Validating a reference does not open a broker connection.
`MqttPublicationReadBinding` can use a caller-authorized native reader for
that exact broker and topic. Supply a model independently verified for
the selected Registry and its replies. The binding reads Channel Meta or
an exact Version, checks the returned XID, and never fetches an external
Document URL. `PublicationReadClient` still verifies the size and digest
of each retrieved Version document.
The authenticated broker fixture exercises this path end to end: it reads
Channel Meta, advances the channel, and reopens the original pinned
manifest, Registry, and Document through the native host. A same-size
change to the retained Document fails digest verification.

`OpcUaPublicationReadBinding.OpenAsync` uses a caller-authorized connection and
type map. Its access context must match the connection's selected endpoint,
Registry root and any selected application or transport profile. The binding
does not acquire another connection or choose a fallback.
`ReplaceChannelHeadAsync` returns `unsupported_operation` without sending
a UA request. This binding has no atomic channel update Method, and epoch
zero is not permission to bypass the comparison. A deployment Method or
separate Property writes cannot substitute for the guarded operation.
If the verified Session is replaced, the binding rejects subsequent reads
and discards an in-flight result rather than reusing a Session-local root.

For a channel mapped to `MetadataResourceType`, the binding reads `scope`, the
complete `head` and the Meta epoch from the same pinned `Metadata` file.
Within a binding, a changed scope, a regressing epoch or different heads
at the same epoch report `inconsistent_snapshot`. A newer epoch can refer
to an earlier head during rollback. The last observation for each channel
counts toward the reader's metadata byte budget until disposal.
Missing scope, head or authoritative epoch, or another metadata-only representation, report
`unsupported_operation`. Invalid metadata is reported as an error. Exact
Version reads return local FileType bytes only when the selected Version XID
matches the requested XID. An external document descriptor is not fetched,
and an alias that selects a different Version XID is rejected.

`PublicationReadClient` can use this binding through its caller-supplied
resolver and returns the checked open record to the caller. The resolver must
authorize each referenced Registry independently. Disposing the binding does
not dispose the connection. The caller retains it until all reads finish.
This read path does not provide OPC UA Publication writes or a Registry-wide
snapshot.

A `source-snapshot` manifest must declare at least one included mandatory
extension. Missing or empty `requiredExtensions` rejects before a channel
update changes persistence. This is a necessary structural check, not proof
that an extension retains a source identity or establishes an immutable
capture guarantee. Generic readers still reject unsupported mandatory
extension semantics; the parser does not assign a provenance vocabulary.

Setting `requireAtomicSourceCapture` on `PublicationReadClient` or either
`PublicationPackage` open method rejects `live-observation` and `assembled`
before acquiring the captured Registry. A `source-snapshot` can be opened
only when a required extension has an
`IPublicationAtomicSourceCaptureValidator` registered for its exact URI and
all required validators succeed. The caller must trust that validator to check
the source identity and atomic capture evidence. The reader cannot determine
whether the validator performed those checks, and registering a validator for
an optional extension does not satisfy the policy. Without this option,
the reader also accepts non-atomic capture kinds, but still verifies every
`source-snapshot` claim. The library supplies no
source-specific provenance format or validator.
`PublicationReadClient` and `PublicationPackage` check all required extension
sizes before reading the Registry, including required atomic capture provenance.
If the caller denies access to any required extension Version, the reader
also stops before opening the Registry. It rechecks all required extension
permissions after reading the Registry, before opening any extension.
An offline package must also index every required extension before the reader
opens the Registry, even when the package is `linked`.

Federation's ordinary publication preparation APIs emit `live-observation`,
even when the package is offline-complete or records pinned composition inputs.
Use `PrepareSourceSnapshotOffline` only for an authorized producer view
configured with exactly one immutable source. A multi-source view does not
qualify even if only one source returned data. The method checks the
captured source context against the expected context and retains the caller's
nonempty provenance bytes under the named required extension. The encoder
is called only after the scope, storage reference, and extension URI pass
syntax checks and the producer reserves one object and at least one byte
for the evidence. It receives the publication scope, exact Registry descriptor, and Version
associations so its evidence can bind the immutable source to this specific
output. The trusted validator must check
that binding using the selected provenance format. Neither the method nor
the manifest label authenticates the evidence. Preparation charges work for
hashing the retained bytes and for comparing objects that share a digest.

`PublicationReadClient` accepts explicit `IPublicationExtensionValidator`
registrations, keyed by exact extension URI. It retains the registrations at
construction and checks that every required extension is supported before
acquiring the captured Registry or extension documents. Duplicate registrations
reject rather than replacing a validator. Registering a validator does not
cause an optional extension to be interpreted.

When a caller requests a specific profile, pass its extension URI in
`requiredProfileExtensions` and register its validator. For example, use
both `WotPublicationClosure.ExtensionUri` and `WotPublicationClosure.DocumentIdentitiesUri`
with a trusted `WotPublicationGraphValidator`'s `ProfileValidators`.
Online and offline opens reject a selected snapshot that omits the extension
or declares it only as optional, before opening its Registry Document.
This request applies to the selected snapshot, not to constituent manifests
retained for composition.

The storage Registry's model determines whether a Version XID names a
document-bearing Resource. This is not the model inside the captured Registry
document. For a custom or retained-object binding, check the selected access
context and call `reference.ValidateAgainstModel(storageModel)` in the trusted
Version policy before returning permission. Select the model by the whole
authorized access context, including binding parameters. The check does not
prove existence or authorize a read. A binding that supplies no model must
perform the equivalent validation itself.

Hosts can also give `PublicationReadClient` a thread-safe `canReadVersion`
policy for exact Version references. The reader checks it before binding
acquisition, before and after each stream read, and before returning checked
bytes. If access is revoked during an incomplete read, the reader reports the
denial rather than the size mismatch.
A revoked read reports `policy_denied` and never reopens the channel or
substitutes another Version. This is separate from the binding's own
authorization and cannot revoke bytes the caller already received.
Before returning a newly opened snapshot, the reader rechecks its manifest,
Registry, and required extension references after validation completes.
It also checks access between required extension validators, so a revocation
of the manifest, Registry, or extension being validated stops admission
before the next extension is opened.
Later Document and extension reads check the same context before opening
the object and before returning its bytes. Copies of the retained manifest
and Registry bytes also check the full context.
An alternate binding mapping checks access to all alternate Version references
before opening any and again before returning the mapping. It checks the
original retained context throughout verification, so alternate access does
not bypass revocation of that context.
Composition input reads recheck the original retained context throughout
acquisition, including between policy, Model, and constituent reads. They
recheck the composition definition and admitted constituents before returning
combined inputs.
Reconstructed producer views also recheck the composition definition before
serving a new result, including model-only reads that open no constituent.

For each required extension, the reader verifies the descriptor's size and
digest, then awaits its validator with those exact bytes and the pinned
snapshot context. The validator can read associated documents through that
context; those reads retain the same exact-Version and integrity checks.
Validation errors propagate without retry or fallback. Cancellation during
validation prevents the reader from returning an accepted snapshot, even if a
validator returns normally after cancellation.

`PublicationPackage.OpenDirectoryAsync` and `OpenSnapshotAsync` accept the same
registrations and use the same validation path with local verified objects.
A supplied `canReadVersion` policy applies before reading each local object,
before returning the package snapshot, and when replaying retained objects.
Package completeness does not grant a retention lease.
Federation sources built from a Publication snapshot recheck that policy
before returning a retained exact Document or Registry metadata; they do not
reopen the binding. Asking an opened snapshot for a new copy of its exact
manifest or Registry bytes also rechecks access.
A producer view backed by a captured Publication rechecks access before
serving cached Registry metadata or exact Documents.
A linked package cannot omit a required extension merely because optional
document bytes may be absent. Unknown required extensions still reject before
Registry or domain object reads. This registration path does not itself
implement WoT closure or source-snapshot provenance validation; those require
validators for the selected domain contracts.
`WotRegistryResolver.ReadCapturedThingModelVersionLineageAsync` gives a
Producer the exact retained Document bytes for a selected Thing Model Version
and its Core `ancestorid` chain, nearest first. It does not choose the default
Version, follow `tm:extends`, or acquire a missing Document from a live source.
The object budget is checked before each read, and the result byte limit
applies to the combined length of every Document in the lineage.
For a compatible SemVer TM publication, call
`ProducerPublicationCapture.PrepareCompatibleThingModelOfflineAsync`.
Supply the same Registry capture, the selected entry's exact Version XID
and a graph containing its entire Core lineage. After structural checks,
the producer's `isCompatible` callback receives each ancestor, nearest
first, and the candidate. Check the complete public contract, including
unsupported constraints, under the supplied budget. Reject uncertain
comparisons. A breaking revision needs a successor Resource. Neither the
Registry's compatibility mode nor a successful generic closure preparation
substitutes for this producer check.

`ValidateCapturedThingModelVersionStructureAsync` uses those exact
Versions and a captured graph to reject affordance removal
and new mandatory affordances relative to any ancestor.
Callers can supply the graph, or supply captured contexts and exact-Version
`DocumentBase` associations so the validator builds the graph from the
retained lineage. The latter requires a retained base on each Document.
When a captured Registry has a Publication policy, the Versions used
from it must remain authorized. The validator checks dependency Versions
before use and again before returning, using the policy source retained
when each captured node was resolved. This includes observed submodels
that did not need a structural comparison. It does not reopen bindings.
Graph capture does not merge otherwise identical Version nodes obtained
under distinct retained Publication policies.
The validator checks
that every ancestor's authored root `@type` is retained after JSON-LD
expansion. The check compares affordances that have one declaration on
each Version's captured extension chain and that do not overlap an
ordinary reference in their declaring model. References scoped to a different
authored affordance do not disable comparison, even in another model on the
extension chain. References outside known affordances can still affect the
comparison. Inherited declarations use their own
document's JSON-LD scope.
For scalar overrides on an extension chain, when ordinary references do not
overlap the property, the check compares the base type and merges replacements
that preserve the authored member name and its expanded meaning. It also checks
new scalar constraints that have no inherited declaration of the same expanded
term. If a presentation annotation shadows a constraint under the same name,
the check does not assume the inherited constraint still applies. For these
scalar properties it also retains local URI variable schemas from each layer.
Repeated local declarations use the same bounded scalar merge as repeated
root declarations. Other repetitions retain the name without assuming a
merged schema. An override that reuses the same authored name for a URI
variable map and another member falls outside this comparison.
Scalar constraint overrides also retain inherited property access and Form
operations unless an override shadows the declarations needed for comparison.
For array properties, the bounded check compares length overrides and a new
`items` declaration when no inherited one exists. Item schemas use the
JSON-LD scope of the layer that declares them.
For object properties, the check compares newly declared members in the
layer that defines them, and checks additions to the required-name list.
It also compares inherited property access and Form operations for these
member overrides.
For bounded scalar, array, and object overrides, the check retains inherited
semantic types when a later layer leaves `@type` alone or supplies the same
expanded type set. It does not infer a merged type set otherwise.
It does not interpret overrides that replace an inherited member schema or
change the authored spelling of an inherited `properties` or `required` term.
Adding recognized presentation annotations or replacing them without changing
their expanded meaning does not hide inherited DataSchemas or access and
operation declarations on properties, actions, or events. A member that shadows a differently mapped inherited
member is not treated as presentation-only.
For imported properties, the check follows captured `tm:ref` chains and
compares the terminal DataSchema in its declaring scope. It applies
scalar constraint replacements and removals when the authored member
name and expanded meaning match an existing terminal member. For a pure
import whose terminal target is a directly authored property, the check
also compares declared access, recognized Form operations and semantic
types. These additional comparisons do not apply to patched imports.
It checks primitive DataSchema type changes on
otherwise unconstrained properties with recognized expanded types: an
`integer` can widen to `number`, but not the reverse. For `number`
and `integer` properties with no other constraints, it compares expanded
numeric bounds, including whether each boundary is inclusive. Integer
bounds compare the allowed whole numbers, including when a Version widens
the type from `integer` to `number`. For strings with no other constraints,
it checks `minLength` and `maxLength`; an omitted minimum is equivalent
to zero. When an ancestor declares scalar `enum` or `const` values, the
check selects those admitted by its type and bounds, then checks each
against the candidate's constraints. The finite-value check also covers
`multipleOf`. Both integer ranges and number ranges can include
`multipleOf`. The candidate must preserve the admitted endpoints and
spacing of the ancestor's values, with exact decimal arithmetic. A change
from `number` to `integer` preserves the type for this comparison only
when the supported ancestor constraints admit no fractional values.
Changing to a disjoint type is rejected when the supported constraints
establish that the ancestor admits at least one value. For objects, the
check looks for an admitted value for each required member. For arrays,
it checks that the shortest allowed array can satisfy its item schema
or the corresponding declared tuple positions.
The check compares scalar `enum` and `const` with or without a declared
type. When the candidate adds a finite set, the check compares it against
numeric ranges, booleans, null, and strings with or without length bounds.
Untyped value sets containing arrays or objects remain outside this check.
Recognized WoT titles, descriptions, and DataSchema defaults, including
aliases, do not prevent these comparisons. Other properties can still make
the DataSchema comparison unsupported. For `oneOf` with distinct JSON
types, the check compares alternatives by type, not position. It also
checks changes between such a `oneOf` and a single supported type or an
untyped scalar value set.
For overlapping branches that each declare a finite scalar set and no
additional semantic type, the check compares values that match exactly
one branch. Other overlapping alternatives remain outside the check.
Forms, security declarations and URI template variables do not disable
comparison of directly declared property value constraints. URI variables
on the base property also do not hide supported scalar inheritance overrides.
The check compares root URI variable schemas declared once across the
captured extension chain.
If a root URI variable map or named DataSchema map shares an authored name
with a differently mapped member in another layer, the check defers that map
comparison rather than assuming the inherited declarations still apply.
For repeated root variables in the same authored map, it compares supported
scalar overrides that preserve existing constraint names or add a new
expanded constraint term. Other repetitions retain the variable name without
comparing the merged schema. For comparable affordances, it checks
local variable schemas and uses the known root map for names without a local
declaration.
For object properties with no other constraints, the check rejects removal
of a declared member or addition of a mandatory member. Adding a mandatory
member does not narrow an ancestor object schema already proven to admit no
values. An unknown required schema is not proof of an empty object schema.
The check also rejects
a new member schema that excludes values the ancestor's open object
accepted for that member, even if the ancestor already required it. It checks
supported scalar and array-length constraints in nested object member
schemas, using their own JSON-LD scope and a shared depth budget. It also
compares expanded semantic types at those schema positions and at supported
array item, payload and named schema positions. It checks length bounds
for arrays with a single `items` schema, tuple items, or no item schema.
Reducing `maxItems` does not narrow an ancestor array if a supported item schema
is proven to admit no values and already prevents longer arrays.
Neither length bound narrows the ancestor if such a schema makes its required
item prefix impossible. The same check applies to nested arrays with a
positive minimum length; a nested array that allows `[]` is not empty as a
value domain.
It compares homogeneous item schemas unless the ancestor cannot admit any
items. If either Version declares
tuple items, it compares declared positions that a valid ancestor array can
reach. When the ancestor declares a tuple, the check also rejects new
constraints on reachable positions beyond its prefix, whether the revision
extends the tuple or replaces it with a single `items` schema.
A shorter tuple or a tuple replacing a homogeneous schema cannot remove an
item schema at a position the ancestor could reach.
The check uses the ancestor's length bounds and known admissible item values.
A minimum length larger than the tuple's declared prefix is
not, by itself, proof that the array admits no values. The check still compares
reachable positions in that prefix.
If the ancestor permits nonempty arrays, removing its item schema is
rejected. If a provably empty item schema makes the ancestor's nonempty arrays
impossible, removing the item schema does not trigger that check.
Introducing a recognized item type is also rejected where the
ancestor allowed unrestricted items at that position.
An empty property or nested DataSchema is unrestricted. A schema without a
specific type and with only recognized non-value annotations, such as a
default, is also unrestricted. Replacing it with a recognized type or a disjoint
`oneOf` that excludes a JSON type is narrowing. Even when all JSON types
are present, supported bounds, finite value sets, object member constraints,
or array item constraints can narrow a branch.
The same schema comparisons apply to action inputs and outputs and event
subscription, notification, response, and cancellation
schemas, including supported `tm:ref` imports within a payload slot.
Removing a previously declared payload schema is rejected. References
that import an entire action or event without merge-patch fields are
checked when their terminal target is a directly authored affordance
of the same kind. The check uses that target's JSON-LD scope.
Named `schemaDefinitions` are compared by name across captured extension
chains. Each definition uses its declaring scope, including supported
`tm:ref` imports, and sibling references do not prevent comparison.
For imported named and payload schemas, the check compares semantic types
in the terminal schema's own scope.
References that replace the entire model or schema map remain outside
the check. Extension layers cannot replace an inherited name.
The check also rejects new `readOnly` or `writeOnly` restrictions and loss
of declared `observable` support on directly authored properties. It
compares recognized operations across an affordance's Forms, including
[TD 1.1 operation defaults](https://www.w3.org/TR/wot-thing-description11/#sec-default-values)
for Forms with a concrete target. It does not infer operations for incomplete
Forms or compare endpoints, general merged overrides, other schema
constraints, or inherited root types. It matches submodels by a unique
`instanceName` across each Version's captured extension chain and compares
affordance membership and authored root types on the exact child models.
Each matched child uses the same supported affordance and named schema
checks as the main model, including supported extensions and imports.
The comparison follows nested matches within the shared depth and hop
limits. It does not match unnamed, ambiguous, or removed submodels.

`WotPublicationClosure.ReadAssociatedAsync` checks the closure record against
the selected manifest: every entry, binding source, and binding target must
name an exact Version with an associated document. Before retrieval, the
reader charges one request, one object, and the declared extension size to
the supplied read budget. This check alone does not
verify authored reference occurrences or establish domain completeness.
`WotPublicationGraphValidator` checks the supplied closure bytes against
the manifest's size and digest before building the graph. Those bytes count
against the same byte budget the graph builder uses.
Incomplete coverage reports `closure-incomplete` unless a more specific
failure applies. Cyclic composition reports `composition-cycle`. Ordinary
finite reference cycles can retain all occurrences without reloading nodes.
Closure admission follows `tm:ref` chains by exact Version and decoded
object pointer, including local imports. A return to another object in an
earlier Version is allowed if expansion terminates. Returning to the same
active object fails before the producer can encode a complete closure.
The baseline codec accepts only `tm:extends`, `tm:submodel`, `tm:ref`,
`td:extends`, `td:subthing`, `td:ref` and `type`. The experimental projection
operator requires explicit agreement: set `allowProjectionOperator` only
for that profile. Baseline readers reject the extended representation.
`ValidatePublicationGraph` checks an independently established graph
against the closure bindings and verifies each graph node's bytes and
document base against its exact manifest association. The resolved Version's
digest must agree with the digest in that association.
Entries and edge endpoints must use the same graph nodes that undergo these
checks; an identical XID does not authorize replacing a node. Each node's
XID must identify the Version and Resource that own its Document. Every graph
node must be a closure entry or reachable by following outgoing dependency
edges from an entry. Each node must have exactly the outgoing edges in its
source-derived inventory of external occurrences. This check compares the
graph with its inventory; it does not rediscover references from the bytes.
An edge must target the inventoried captured Registry and Resource. For a
Resource alias, the captured `xref` identifies the Document owner. If the
URI identifies an exact Version, the edge must target that Version.
When opening a snapshot, `WotPublicationGraphValidator` also checks the
graph against the snapshot's retained Registry model and Version metadata.
A manifest association alone does not establish an exact Version's existence
or the identity of the Resource that owns the Document.
When a reader has a Version policy, closure entry and binding Documents
and the closure record itself must remain authorized across graph construction
and projection validation. `ReadAssociatedAsync` also checks these permissions
without reading the associated Documents.
When a node supplies a media type, the validator rejects malformed types
and the standard media type for the other WoT Resource kind. It does not
verify deployment registration of alternative media types.
Producers can use `WotPublicationClosure.Encode` to author the record from
independently discovered occurrences and their exact selected Versions.
Encoding checks retained Publication access before returning the record.
`ProducerPublicationCapture.PrepareWotClosureOffline` retains that record as
a required extension and checks graph nodes against the captured manifest.
The second required extension holds `wot-publication-document-identities/1`
in a separate exact Version. Each mapping comes from the original document
access mapping, not the closure targets. Its fragment-free `uri` identifies
either a `resource` or a `version` XID. When no mappings apply the array is
empty. Document bases, storage locations and origin Registries do not grant
target identities or permission to fetch a URI.
`FederationDocument.PublicationOrigin` retains the checked original Registry,
Version XID and base separately from the document locator. `SelectedXid`
remains the captured view's XID; `OriginXid` names the supplying Version.
WoT resolution reports that supplier in `Version.Origin` while `Context`
identifies the snapshot.
Each graph node's WoT Resource kind and `wotid` must also agree with the
retained Registry model and exact Version metadata. When both supply a media
type, their types and parameters must agree. The WoT Version profile must
match, and Incremental Versions must preserve their exact compatibility line.
A Version that declares `format` in the retained Registry must use
`JSON-LD/1.1`, compared case-insensitively.
If the exact Document declares an `id`, it must match the Version's `wotid`
verbatim.
An authored `version.model` (TM) or `version.instance` (TD) must match the
exact Version ID if it is a canonical positive integer in the Incremental
profile or a valid SemVer in the SemVer profile. Authored revisions that
exceed Core's ID length limit or include SemVer build metadata are rejected.
When retained metadata declares `versionorigin`, it must
agree with whether the Document provides a revision under that profile.
A SemVer Version marked `generated` must use `0.0.0-N` with a canonical
positive integer `N`. The validator does not reconstruct which `N` was
available when the Version was created.
For a materialized composition, `PrepareComposedWotClosureOffline` includes
both required WoT records and leaves the composition extension optional.
When the graph contains projection plans, use
`PrepareValidatedWotClosureOfflineAsync` or
`PrepareValidatedComposedWotClosureOfflineAsync` instead.
The host must still enforce domain admission before advancing a channel.
Register `validator.ProfileValidators` with the channel store and each reader.
The host supplies an independently captured graph for
the selected snapshot and must enforce its domain and projection rules.
For consumers, `WotPublicationGraphValidator.ForBoundSources` verifies
authored occurrences from retained inputs before following the exact Version
pins, without selecting a new default. Reference pointers retain their authored
location, including `@nest` paths, while type checks apply to the expanded node.
To admit snapshots containing projection
plans, use `ForBoundSourcesWithProjectionValidation` and supply an ordinary WoT
validator. Neither mode is registered by default.
`WotPublicationGraphInputs.FromSnapshotAsync` builds those retained inputs
from the selected Publication and caller-selected entry Versions. The reader
verifies the identity artifact's digest, shape and targets before matching.
Extra URI associations cannot add unrecorded targets to a required closure.
JSON-LD contexts must come from independently retained input;
the helper snapshots the supplied context map before reading the Publication
and does not fetch another Registry or a remote context.
JSON-LD input keeps timestamp-shaped strings as strings, without normalizing
their spelling or offset before expansion.
The reader applies the session's JSON depth limit when parsing input and
checks expanded values against the same limit before cloning or serializing.
It validates each captured context's base URI before parsing or caching the
context.
The validator reuses the already checked Registry when inputs were captured
from the same snapshot with its supplied budget.
If a graph Document came from a different opened Publication, the validator
also checks that Publication's retained context and exact Version access
before using the graph and again before accepting it. Producer preparation
performs the same checks before returning a candidate.
After graph verification, `SelectGraphProjectionAffordancesAsync` uses the
graph's exact projection source Versions to select affordance membership.
It rejects a missing source edge instead of selecting another Version. It
rechecks retained Publication access for the plan and the sources it visits.
It does not produce a final resolved TD or TM. Bound consumer admission runs
this membership check before accepting a required WoT closure extension.

**Live identity lookup.** Set `HttpFederationReadOptions.FilterWotCandidates`
only for providers whose `wotid` filter returns every visible candidate,
including matching aliases. The default is off. With filtering enabled and
advertised, the resolver requests a filtered Group collection, follows all
pages and checks decoded identities exactly. A case-only hit is not a match.
Pinned Resource lookups and identifiers with wildcard or separator syntax
use ordinary unfiltered reads.

**Proposed OPC 10100 Refresh mapping.** `OpcUaWotRefresh` operates on
decoded `OpcUaJsonValue` ExtensionObjects. The host verifies the companion
types and supplies the native encoders. `EncodeDependencySelectors` keeps
`RequiredVersion` a string and omits an absent `RequiredCompatibilityLine`.
`ResolveDependency` applies the trusted target's SemVer or Incremental rules.

`RefreshAsync` uses live selection only when `PublicationContext` is absent.
Otherwise the host authorizes and opens the channel once, or maps `Uri` and
the canonical `sha256:` manifest digest to an exact snapshot. The adapter
checks the digest, follows captured bindings using independently specified
entry Versions and reports the selected digest in `WoTRefreshSummaryDataType`.
Missing closure data, unavailable content or a mismatched pin produces
`closure-incomplete`, without live fallback. Access denial remains separate.
This implements the proposal's field semantics, not an adopted NodeSet,
standard Method signature or universal URI mapping.

**Optional event payload schema replay.** The publisher and consumer agree
on the same immutable `WotEventSchemaProfile` outside the snapshot. Before
advancing a channel, open the staged manifest by exact descriptor with
`PublicationReadClient.OpenSnapshotAsync` and call
`WotPublicationPayloadSchema.ReadAsync(snapshot, profile)`. Consumers repeat
the check on the selected snapshot. This does not add a closure binding or
establish that a schema describes a particular payload or envelope.

The profile selects one exact TD Version and one named event with exactly
one explicit `subscribeevent` Form. It supports the standard TD 1.1 context
alone, single-string operations and a schema member written as its full
IRI. An optional absent member returns `null`; malformed or ambiguous
selection fails. The embedded TD `base` takes precedence over the captured
association base. Neither `href` nor the publication location supplies it.
The resolved fragment-free URL must match the agreed HTTP Registry root
(without a trailing slash) plus the exact `originVersion` of one non-alias
Schema in the agreed origin Registry. The returned bytes must validate as
`JsonSchema/draft/2020-12` using the Schema association's own base and no
external resolver. No default, live URL or Descriptor bundle substitutes
for missing, inaccessible or corrupt bytes.

For a WoT publication closure, producer preparation and bound consumer
verification check the exact bytes of each graph document. Link discovery
recognizes relation, href, minimum-version, and compatibility-line members
contributed by JSON-LD `@nest`. It rejects competing floors or lines on the
same link. The
closure key still identifies the original link object, while exact href
validation uses the authored object containing the href. A Thing Description
or Thing Model must include `https://www.w3.org/2022/wot/td/v1.1` in its
top-level `@context`. Explicit resolved Thing Description publication also
requires this context. A captured-model producer checks these same markers on
every reached source Document before deriving the view. A Thing Model must
include `tm:ThingModel` in its top-level `@type`, and that term must expand to
the WoT Thing Model IRI in the captured context. These checks do not replace
WoT format validation or change what generic Registry storage accepts.
When the closure supplies a Document or Version media type, it must be
`application/json` or an `application/*+json` subtype. The media type for the
other WoT Resource kind is not accepted.

For Thing Model or Thing Description lookup, use
`WotRegistryResolver.ResolveTrustedAsync` to exclude untrusted writers.
Multiple trusted matches remain ambiguous. For Thing Model lookup within one captured Group, use
`WotRegistryResolver.ResolvePreferredThingModelAsync` to rank candidates after
checking writer trust. Supply a writer policy based on the captured source and
Resource XID, not on authored provenance fields. Both an alias and its target
must pass that policy. Ranking uses the default Version's `maturity`,
`standardsbody` and `canonicalurl`, not Resource Meta. The selected Resource's
Version rules then determine which document to read.
An optional canonical URL policy breaks maturity ties
using URLs you already trust. The resolver does not fetch those URLs. If
preferences are equal, lookup reports ambiguity. Ordinary lookup does not rank
competing Resources.

`ResolvePreferredThingModelAcrossGroupsAsync` applies the same policy to
an explicit list of authorized Group collections of one model type. It
checks all collection results in one capture before fetching the winning
Version. An untrusted Group cannot win by claiming a standards body.
Omitting an inaccessible Group from the requested scope is a caller policy
decision, not a fallback after a failed read.

`WotProjectionFormRoute.MatchesEndpoint` optionally compares the resolved
Form address with the exact URI strings in a materialized `EndpointDefinition`.
An unexpanded Form template does not match. A match identifies neither the
Endpoint Group nor a trusted peer and does not authorize network access.

Opening a channel reads the retained manifest and checks its descriptor, scope
and completeness. Offline replay is limited to `offline-complete` manifests,
which must supply every referenced object. Replay verifies each object again
and rechecks access after each chunk and before returning the bundle.
Replay retains the verified bytes without copying each object again.
Public byte accessors return independent copies. Passing a retained open
record to `ReplayOfflineBundleAsync` selects its exact snapshot without
reopening the channel, even after the channel moves or is deleted. Replay
rejects mismatched context, missing objects and records with constituent
sources. It does not substitute the current head. Replay checks extension
bytes, but the package reader validates required extension semantics when the
package is opened. Durability depends on the selected persistence provider.
The store does not resolve external references through binding adapters.

`PublicationBundle.WritePackageAsync` writes the selected manifest and required
objects to a directory containing `publication-package.json`. It writes from
the bundle's retained bytes without copying each object into a second buffer.
It creates each file exclusively. After writing all objects, it moves the
completed index into place without replacing an existing index. An interrupted
export can leave object files without a published index.
`PublicationPackage.OpenDirectoryAsync` reads that package without network
access. It keeps the selected directory anchored while opening each path,
rejects symbolic links and Windows reparse points during traversal, and checks
regular-file sizes before reading. This prevents a concurrent path replacement
from redirecting a read outside the package root. Handle-anchored package reads
support Windows and Linux x64/arm64. Other operating systems and Linux
architectures throw `PlatformNotSupportedException`.
Distinct listed paths that collide under Windows case folding fail with
`invalid_package`, even if the bytes agree. Identical path spellings can
share one verified file. An unrepresentable host filename reports
`unsupported_operation`; an absent file at a usable path reports `unavailable`.
Readers apply object and traversal limits and verify bytes against their
descriptors. They check the JSON byte limit before opening manifest and
composition files. They reuse verified manifest buffers, including those for
constituents, and return copies through public byte accessors. Readers grow
object buffers as bytes arrive, up to each declared
size, rather than allocating the full size from the file length alone. They
recheck access after each read, before retaining any bytes from that read. After
validating the package's snapshot manifest, the reader
checks that all indexed objects referenced by it fit the remaining aggregate
byte budget together and pass the caller's access policy before opening them.
It rechecks access during each read. Multiple references to the same
local file count once and must agree on size and digest. If an indexed object passes those checks
but its file is missing, opening reports
`unavailable`; if its bytes have the expected size but a different digest,
opening reports `digest_mismatch`. Neither case falls back to a live source
or a newer channel head.

`PublicationOpenRecord.Create` omits `sources`. To repeat them, use
`PublicationOpenRecord.CreateWithSources` with the selected manifest, its
snapshot descriptor and the exact composition bytes. The factory checks
both pins and copies the source list in composition order. It does not
open the source snapshots. Parsing an incoming open record checks syntax,
not the provenance of a repeated list. A materialized reader can ignore
that list and use the verified Registry document alone.

`PublicationOpenedSnapshot.ReadCompositionAsync` verifies the composition
extension's bytes against the manifest and checks any repeated source list
against the extension in order. It returns the checked source list and the
policy and model descriptors. `OpenCompositionInputsAsync` also verifies the
exact policy and model bytes and opens the pinned constituent snapshots
without reading their channels. Both definition objects must pass access
and size checks before the reader fetches either. The reader also checks
access and size for all constituent manifest pins before opening any, and
rechecks authorization as it reads.
The caller must support and interpret the recorded policy and model;
neither method reconstructs the composed view.
`OrderedPublicationComposition.OpenViewAsync` checks the composition
record's declared size against the caller's object limit before reading it.
The reader checks the source count before decoding individual source pins.
The record, policy, and model share the caller's byte, request, and object
budgets. The reader reserves against all three limits together and checks
that the policy and model both fit before fetching either.
It reserves source slots and the bytes and requests for all distinct
constituent manifests before fetching any of them. Materializing a reserved
source does not consume another slot. Once a constituent manifest is
verified, the reader reserves the Registry and all mandatory extension reads
before fetching any of those objects. The same budget does not charge those
Registry bytes or object slot again when the read source is materialized.
Document associations are charged before the source reads their bytes.
Use `PrepareComposedOffline` for a capture already materialized from pinned
sources. It writes the optional composition extension with the supplied
source, policy, and model descriptors. Before advancing a channel, the
store validates any supplied composition record and rejects an
offline-complete manifest that marks it as required. Retain the inputs separately if
readers need to reconstruct the view rather than read the materialized copy.
To export those inputs alongside a retained snapshot, pass the authorized
reader's `OpenCompositionInputsAsync` result to `WriteCompositionPackageAsync`.
Open the resulting package with
`includeCompositionInputs: true` to verify and retain them locally. This mode
checks the policy, model, and each direct constituent's manifest, Registry,
documents, and extensions. It checks both definition sizes against the
per-object and remaining aggregate limits before reading either definition,
and applies the same limits to each constituent manifest before reading any.
After validating all constituent manifests, it checks their referenced objects
against the remaining budget. The reader also checks authorization for each
batch before opening files in that batch. It does not recursively reconstruct
constituents.

`OrderedPublicationComposition.OpenViewAsync` reconstructs a producer view
from the local policy format `urn:xregistry-dotnet:publication-policy:ordered-sources:1`.
Record the public HTTP Registry `root`, the `registryid`, and `precedence` as
an ordered array of entries with a zero-based `source` index and unique `name`.
The recorded `root` must be well formed as written; the reader does not trim
whitespace or repair invalid escapes.
Every source must appear exactly once. `precedence`, not the source list,
decides which source supplies an entire Resource and its Versions. Supply the
exact view model source, including resolvable local model definitions. This
format preserves source XIDs and does not support identifier remapping.
To replay external includes without network access, use the local
`urn:xregistry-dotnet:publication-model:retained-includes:1` model format.
The pinned model object contains `format`, the original `sourceUri`, the
authored `model`, and an `includes` array of `{ "uri": ..., "document": ... }`
entries. Each URI must be absolute and fragment-free. Missing or duplicate
documents are rejected. The reconstructed view uses the include-resolved
source. It compares each constituent's include-resolved source and
effective model, so local includes can use different layouts without
losing import identity. This format does not supply missing external
includes for an individual constituent's captured Registry.

The reader checks both declared byte sizes
against the Federation object limit before fetching either document. It
then validates the policy and compiles the model before opening constituent
snapshots. The same limit applies to constituent manifests and their Registry
documents.

Limits supplied to `PublicationPackage.Parse` or `OpenDirectoryAsync` also
govern the captured manifest during replay. Tightened numeric budgets reject
before accepting its bytes; relaxed budgets remain in effect when opening the
verified snapshot. Replay uses that checked manifest without a second parse
under different limits, and rejects unsupported mandatory extensions before
reading captured Registry or domain objects.
Use `PublicationReadClient.OpenSnapshotAsync` if you have the exact manifest
descriptor but no open record. It checks the digest-named manifest Version,
verifies both descriptors, and returns a record without channel provenance.
Online reads check the JSON byte limit before opening bindings for manifests
or composition records. Before opening any constituent, the reader checks
the declared sizes of all constituent manifests.
If an open record repeats the composition sources, their order, access and
pins must agree with the verified record. A mismatch reports
`inconsistent_snapshot` before the reader opens constituent inputs.
`PublicationOpenedSnapshot.OpenAlternateBindingAsync` checks an explicit
mapping to a pinned alternate binding. Supply the Version holding the
Registry JSON and one exact alternate Version for each authored
`viewVersion` in the manifest. The reader verifies sizes and digests without
changing the original manifest or selecting a channel. It verifies exact-byte
Registry and Document pins in chunks without retaining their bodies during
mapping. If an independently pinned Registry differs from the original pin,
both must fit the JSON byte limit before the reader opens the alternate binding.
The returned
snapshot reads Documents through the alternate binding and verifies the
bytes again on each read. Extension and composition access still use the
original references. The open record does not persist the alternate mapping.
An overload accepts a separately pinned Registry JSON serialization. It
allows different object member order, whitespace, and equivalent numeric
spellings, but rejects changes to metadata, models, or array order. It retains
the original Registry bytes. Mapped Document bytes must still match exactly.
If several mappings name equivalent alternate Version XIDs, they must agree
on the byte pin. Conflicting pins and objects above the reader's byte limit
are rejected before any alternate read.
Opening a channel also checks the scope syntax and digest-named `head`
Version before fetching any snapshot object.
Reopening an existing record checks its manifest pin before contacting the
binding. When present, channel provenance must name a channel Resource,
not an object, snapshot, or Version.
By default, `PublicationReadClient.OpenRecordAsync` and package readers open
only the materialized top-level snapshot. They do not use repeated `sources`
to fetch constituents.

Use `CapturedRegistryReadSource.OpenPublicationAsync` to open an existing
record through a `PublicationReadClient` without reading the channel again.
The manifest, Registry, required extensions and associated documents share a
Federation read budget. Each distinct binding, endpoint and parameter set
counts against `MaxSources` before the binding opens. Repeated Versions at
the same destination still count against request and byte limits. Authorize
each destination independently in the binding resolver. A source count or
valid digest is not authority to forward credentials. Revoking access also
blocks subsequent reads of retained bytes.
A reader requiring atomic capture rejects `assembled`
and `live-observation` with `UnsupportedOperation` before opening the Registry.
`source-snapshot` still requires a trusted validator for mandatory provenance.
Publication failures retain their original diagnostic as the inner exception
of `FederationException`. In particular, missing bytes are `Unavailable`,
whereas a wrong size or digest is `IntegrityError`.

If the snapshot is already open, `CapturedRegistryReadSource.FromPublicationAsync` reconstructs the captured
document-view graph from the retained Registry JSON and its model. It validates
modeled Registry, Group, non-alias Meta and Version attributes, including
nested values, enumerations, conditional attributes and read-only values.
Except for document-view omissions, required modeled values and Group-defaulted
values must already exist when their containing object exists. The reader does
not insert defaults into the capture.
Values of type `any` remain opaque. References constrained by `target` are
checked against the captured model without resolving dangling XIDs.
Metadata responses use a byte-bounded JSON writer. A collection writes one
member at a time and returns no partial result if the response exceeds the
limit. Model and capability responses write the retained JSON values directly
without building a separate mutable JSON tree.
Collection label selection requires exactly one match. It charges the shared
work budget for label keys and the selected value comparisons without building
a list of matching members.

When no model is supplied, or the manifest is `offline-complete`, the factory
compiles the retained `modelsource` without external acquisition. If that field
is explicitly `{}` and the capture includes an effective `model`, the factory
compiles the effective model and retains `{}` in the model response. A
supplied model for an offline-complete snapshot must match the reconstructed
effective model and any nonempty retained source. The reconstruction supplies
Resource type identity. Missing
source or external model-document includes reject before domain Documents are
acquired. Resolving external includes from immutable checked references remains
unsupported. A linked snapshot can use a caller-supplied compiled model. The
caller retains its external-include provenance.

Producer capture describes the view's capabilities, not the capabilities of
its input Registries. An explicitly supplied view capability that advertises
writes rejects capture before any Version documents are read.

A Federation `model` read on the captured source returns the interpreted model
and any retained original model source. If Registry JSON lacks `model`, the
read uses the compiled model without changing the retained Registry bytes.
Comparing captured model material and constructing this read use the shared
Federation work budget.

Every captured Group, Resource and Meta must include its ID. Each Version must
include both its Resource ID and `versionid`. These values must match their
containing collection keys exactly, including case. The same rule applies to
alias identity. The Registry must include `registryid`.

For a document-bearing Version, at most one inline, Base64 or external URL
representation can be supplied. The reader rejects an inline JSON `null`;
use Base64 for those bytes or an empty Document. Null Base64 and URL fields
do not supply a representation. The reader checks Base64 syntax
before acquiring associated Documents. When an associated Document is present,
its exact bytes must match the decoded Base64 value. An empty Base64 string
represents empty bytes. Inline JSON is compared by value, ignoring object member
order and numeric spelling but retaining array order. Inline text is compared
using its declared charset, or UTF-8 when no charset is declared. Unsupported
or ambiguous charsets report an unsupported operation when text interpretation
is needed. JSON comparison accepts UTF-8 bytes. Neither an inline value nor a URL
replaces a missing association, and the original Document bytes are retained.
When a version access policy is configured, the reader checks every
association before opening any Document payload. It checks access again
during acquisition and before returning the captured view.

The `available` capability must include `capabilities`, `entities` and `model`.
Every available entry must declare `mutable: false`. The reader checks Core
Boolean and list shapes and required list values, and rejects request wildcards
in responses. Extension capabilities and additional fields on available entries
are retained. Each compatibility key must match an enabled format. Matching is
case-insensitive. `*` matches zero or more characters and `?` is literal. The
reader does not check whether the original server offered each compatibility
mode.

Registry, Group, non-alias Meta and Version entities must contain an unsigned
`epoch` and valid `createdat` and `modifiedat` timestamps. Alias Meta omits
these target attributes. A Resource can contain its model-defined identity and
navigation attributes but cannot copy default-Version attributes. Collection
counts must equal the captured membership as exact unsigned integers, including
integer-valued decimal and exponent spellings. The reader currently rejects
Version validation statuses and their reasons. Core explicitly removes the
statuses in document view, but whether it also removes the reasons remains
unclear. Identical names within modeled extension values are not treated as
Version validation fields. These checks occur before associated Documents are
acquired and do not change the retained Registry bytes.

Each captured Version must have a Boolean `isdefault` that agrees with its
Resource Meta's `defaultversionid`. A root's `ancestorid` identifies itself.
Other ancestry links must resolve within the Resource and cannot form a cycle.
The Version set must satisfy the captured model's retention and single-root limits. For
`createdat`, `modifiedat` and `semver` modes, ancestry must form a single chain
ordered by the selected mode. A present, non-sticky default must identify the
newest leaf. If `defaultversionsticky` is absent, the reader does not infer its
value. Static `matchversions` attributes are compared across the captured
Versions using their typed values. For a Resource with multiple Versions, a
required or defaulted matching attribute must be present when its containing
object is present. The reader does not reconstruct an omitted value from the
current model or Group default. The formats of `api` Versions in an `apigroup`
are compared case-insensitively, including those exposed through a resolvable
API alias. An `api` Resource in another Group follows its model-declared rules.
Core document view removes `formatvalidated` and
`compatibilityvalidated`, so their cross-Version equality cannot be established
from the captured graph. The reader does not establish Group constraints on
omitted validation fields, complete Registry configuration semantics or full
Core graph conformance.
For an `offline-complete` manifest, the factory rejects a document-bearing
Version without an association before requesting domain bytes. Aliases use
their included target's document. Metadata-only Versions need no association.
A linked snapshot may omit documents. Reads of omitted content return
`not_found` without acquiring it from the origin. This check does not establish
domain closure or reconstruct constituent sources.

Captured graphs retain the source identity and `meta.xref` of dangling aliases
and aliases whose target is another alias. Their metadata remains readable.
A document-view alias Meta cannot contain target metadata. A logical document
read returns `not_found` without following a second hop.
WoT and CloudEvents collection lookup skips these aliases and can select an
independent matching Resource. A resolvable alias uses one same-type target.
Two matching Resource identities report ambiguity. Access denial, source
failure, changed context and cancellation remain errors. A captured URI pinned
to an unavailable alias does not fall back to another Resource.

`PublicationHttpContext.OpenAdvertisedSnapshotAsync` reads the context Link
from an HTTP root response using a caller-authorized callback, then verifies
the bounded open record and its pinned manifest and Registry. The context
reserves one request and one object together and charges the received bytes
against the work budget before parsing. The same budget bounds Link field
enumeration and parsing, including empty fields. If the callback
denies access, no pinned binding is opened. Cancellation
stops waiting for the callback without using a late response. This does not certify
that the projected response or its navigation matches those bytes.
Both discovery methods check the advertised manifest and Registry Document
sizes against the object limit and reserve their combined bytes, requests,
objects, and work together before opening either. After parsing the
manifest, they apply the same limits to required extensions before reading
the Registry.
If the HTTP context callback reports a media type or effective origin, the
reader checks that it is JSON and that the origin is a credential-free
HTTP(S) URI without a fragment. The callback still authorizes each redirect.
Context Link resolution preserves a scoped IPv6 authority and rejects IPv4
host spellings the URI parser would reinterpret.
Use `OpenVerifiedAdvertisedSnapshotAsync` with the metadata from the same
root response to verify that its Registry ID matches the capture. It also
rejects conflicting `specversion`, `epoch`, `createdat`, and `modifiedat`
values when both roots supply them. Matching values do not prove equivalence
for later responses or their navigation.
Verified reads on an open HTTP source apply the same check to the bootstrap
root before requesting projected metadata, exports, or Documents.
`ReadVerifiedPublicationExportAsync` checks the projected graph and inline
Document bytes before building the returned view. It rechecks access to the
snapshot and associated Documents before returning that view, including when
the export retains an external Document URL rather than inlining its bytes.
Verified Version and Version-collection reads check access to these
associations before requesting metadata and again before returning it.
Neither path fetches the URL. Matching metadata
does not make a malformed retained Document media type valid.
For both engine-backed and custom HTTP projections, the host checks access
to the supplying Version before returning an associated external URL.
An alias uses the supplying Version of its retained target.
Verified HTTP Publication reads charge comparisons of retained metadata
and model values against the source's work budget. They check access before
and after parsing the retained Registry bytes, without copying those bytes
for the comparison.
For exact Version, paged Version collection, and export reads, a supplied
`isdefault` marker must agree with the captured Resource's default.
Verified exports also reject collection counts that disagree with their
inlined maps, in either the retained graph or the HTTP response.
Scoped collection reads reject inconsistent retained counts, invalid members,
IDs that differ only by case, and retained XIDs or entity identifiers
that don't match their positions before fetching any pages.
A default declared in the retained graph must identify a Version in that
Resource's captured Version collection. Scoped metadata reads reject an
inconsistent retained Version collection or malformed retained Document
media type on a selected Version before fetching the projection.
Verified raw Document reads also reject an associated Version missing from
a retained Version collection, or a retained Version whose identity
contradicts its position, before fetching the Document.
Malformed retained `contenttype` metadata also rejects the read before
requesting projected Meta or Document bytes.
The pinned decoded size must fit the remaining aggregate byte budget before
the reader checks projected Meta and again before it opens the Document URL.
It must also fit the result byte limit. An unencoded `Content-Length` is
checked against the object, result and remaining aggregate byte limits before
buffering. HTTP Document reads also check those limits as decoded bytes arrive.
The reader rechecks access after receiving the response headers and checks
the projected media type and any unencoded `Content-Length` before
buffering a Document. The decoded body must reach the exact size declared
by the retained descriptor: the reader stops buffering if it exceeds that
size and rejects a short body before returning bytes.
An HTTP context destination cannot include user information, even an empty
userinfo field. An absolute Link target must include an HTTP authority.
The loopback fixture follows the projected root's real Link to its
context endpoint and reopens the exact snapshot the fixture serves.

Use `MapPublicationChannelRedirect` to expose a moving channel root. Supply an
opener that checks the caller's access and returns the verified channel
selection. Mount each admitted snapshot under the configured prefix followed by
its manifest digest, without `sha256:`. The channel returns a noncacheable
307 redirect that preserves the query. Only the snapshot root advertises the
context Link. Advancing the channel changes new redirects, not the snapshot
URLs already returned. Don't reuse a snapshot mount for another snapshot.

`MapPublicationSnapshot` exposes a read-only Core HTTP view for a
`PublicationOpenedSnapshot`. The caller must build its backend from that
snapshot's captured Registry bytes and matching model; the mapper cannot verify
that provenance. Projected GET and HEAD responses and the context endpoint
recheck access to the retained manifest, Registry, and required extension
Versions separately from the backend's HTTP authorization. A recheck does
not reopen a binding or rerun extension validation. These responses use
`Cache-Control: private, no-store`.
The host rejects a captured Registry without a valid `registryid` or with
an `xid` other than `/`.
The root advertises the context only when its `registryid` and retained
root attributes match the captured Registry, even when the capture has no
Group model. If the projected root includes an `xid`, it must be `/`.
When the retained model identifies Group collections, the host
doesn't require their captured maps, counts, or navigation in a standalone
root response. Returned Groups, Resources, and non-alias Versions in an
inlined collection must belong to the corresponding captured collection
and preserve their retained attributes. If the capture omits a modeled
collection, the projection may show it as empty but can't add members.
The host rejects invalid members or IDs that differ only by case in the
captured collection, even when the response returns only a subset.
If the capture supplies a count alongside a collection map, that count
must match the captured members.
A count accompanying an inlined map must match the number of members
returned in that map, including a filtered subset.
Inlined Meta for a non-alias Resource also preserves its retained attributes,
including the default Version ID; the default Version URL may vary by view.
Direct and inlined Meta must preserve the captured `xref` for aliases and
must not introduce one for ordinary Resources.
Standalone reads of modeled Groups, Resources, and non-alias Versions
also reject successful backend responses for entities outside the capture.
A standalone Meta response requires its modeled Resource to be in the
capture. The same membership checks apply when the capture includes the
Group collection but omits the Model.
A Version returned through an alias, whether read directly or included in
a standalone or inlined Version collection, must exist at the captured
target reached in one hop. Its retained attributes must match the target
Version, but its `xid` and Resource identifier identify the alias.
When the captured Registry retains `model` or `modelsource`, the host compares
the corresponding model endpoint and any inlined copy with the retained
JSON. Object member order does not matter; an empty Model Source stays empty.
For `/export` and its equivalent root view `/$doc?inline=*,capabilities,modelsource`,
the host also checks the Registry ID and, when an effective
Model is retained or can be compiled from the retained Model Source without
external includes, the case-sensitive Group, Resource, and Version membership
of its model-defined collections. Supplied counts must match the inlined
members. Supplied XIDs and entity identifiers must match their positions
in the graph.
The host checks retained attributes at each level, including the presence
of Resource Meta and its default Version or alias selection. A malformed
retained Document media type prevents export even if the backend repeats it.
Supplied document-view
pointers must identify their inlined entities, collections, or default
Versions rather than a different or omitted target. Binding capabilities
may differ; the host does not fetch links to check retrievability.
Exported aliases preserve their reference without including the target's
Meta attributes or Version collection members.
The Core backend reports the supplying Versions, original byte lengths, and
SHA-256 digests for inlined JSON or Base64 Documents, including in retained
query pages. The projection checks access and integrity before sending a
response. It uses inline JSON only when the serialized value preserves the
associated bytes exactly; reformatted JSON and mapped text use exact Base64.
The host verifies either representation against the same captured association.
For custom backend
metadata, the host walks model-defined collections and Versions, verifies
canonical Base64 and the exact UTF-8 bytes of inline JSON in fixed-size
chunks. A Resource-level inline value must identify the default Version
in the capture; the host does not guess an identity
when the capture has no default. Inline Documents read through an alias
use the exact Version and access policy of the captured one-hop target.
A custom backend cannot inline bytes in place of a retained external
Document URL. Any external Document URL it reports must match the captured
supplying Version, including when the response projects an alias.
Nested checks require the retained effective Model or a
locally resolvable Model Source.
Standalone Group, Resource, Meta, and exact Version metadata reads also
check retained attributes when the entity is in the captured graph.
The host rejects a successful metadata response if the backend reports a
different entity or collection than the request selected. A supplied
metadata `xid` or modeled entity identifier must identify the projected
entity, including in collection members and inlined Meta. A
Resource API view that reports a default Version must agree with the
captured Resource Meta and that Version's retained attributes. An alias
applies this check to the default Version of its captured one-hop target.
If the capture includes a Version collection, the reported default must
belong to it. In metadata reads and exports, a supplied `isdefault`
marker must agree with the captured default selection.
Standalone reads can omit Document fields that were inlined in the export.
Collection reads check each returned member against its captured collection
when that collection is retained. A page or filtered result can return a
subset, but cannot add or change a captured member. This check does not
reconstruct an alias's Version collection from its target.
Version metadata and exports cannot add, remove, or change a retained
external Document URL. The host checks the reference without fetching it.
An export must inline an associated Document when its Version has no
retained external URL. The model-based export check also rejects manifest
Document associations that do not identify a document-bearing Version in
the captured graph.
The backend still authorizes each projected read. If the snapshot has a
Version policy, the host also checks the retained object for the exact Version
that supplied a raw Document or redirect, including reads through aliases.
A custom backend must identify that Version in `RegistryResult.DocumentVersion`;
the host denies a policy-controlled Document read without a matching
manifest association. The backend's result path must also identify the
requested Resource or Version. If the retained graph identifies the requested Version,
default, or one-hop alias target, the supplying Version must match it even
when another Version contains identical bytes. For a Group type identified
by the capture, a Document cannot come from an unrelated Version when the
requested Resource has no captured selection. A manifest association can't
substitute for a missing Version in the captured Resource. When a retained
alias cannot resolve to a Version in one hop, the host rejects a successful Document
response rather than accepting a substitute. Supplied Document metadata
headers must agree with the requested XID and selected Version, including
its epoch when retained. Before serving local Documents
or their HEAD responses, the host checks the bytes against the association's
length and digest, and the prepared `Content-Type` against any retained media
type. Matching declarations do not establish agreement if either uses
wildcards, repeated parameter names, or parameters without values.
An external redirect must exactly match the retained, credential-free
absolute URL, and any Document URL response header must agree with `Location`.
A local response cannot advertise an external Document URL or replace a
retained redirect, even if its bytes match the manifest. The host does not retrieve the target or verify
equivalence of the whole graph. If the open record repeats
constituent `sources`, use
`MapPublicationSnapshotAsync`. It checks the repeated list against the
verified composition record without opening constituent snapshots.
The mapper enforces read-only persistence and the open-record
response-size budget, serves the context at `/.well-known/xregistry-open` on
GET and HEAD (other methods receive 405 with `Allow: GET, HEAD`), and
adds the Publication context relation only to successful Registry root
metadata responses to GET or HEAD.

## No acquisition authority

Validation does not fetch a URI, open an advertised file path, execute Git,
follow relationships or federation, resolve a model reference, or forward
incoming credentials. `weburl` and `authority` references are retained without
guessing a missing catalog-root URL context. Dangling descriptive links remain
valid.

URI syntax cannot prove that a remote location really is a Registry root, Git
repository, directory, or another catalog's entry. Those producer assertions
and consumer checks are not replaced with path-name heuristics or reachability
probes. Advertise an HTTPS Git repository, not its HTML file viewer. The
Git client requires a Git service advertisement and never follows HTML links.
Opaque extension values are not a secret-detection mechanism; producers
must still keep credentials out of all catalog metadata. Acceptance never
grants filesystem, network, transport, or publisher trust.

## Descriptive URI references

`CatalogDescriptiveReferences.Resolve` handles only `weburl` and `authority`.
An absent attribute returns null. A relative value without an explicitly supplied
catalog Registry root returns its original text with an unresolved target; it
does not guess an entry-Version URL, advertised endpoint or storage directory.
Absolute values retain their original spelling.

With an explicit credential-free HTTP(S) catalog root, relative references use
that root as a directory. A missing trailing slash is added, but existing empty
path segments are not collapsed. Source, root and resolved-value UTF-8 limits
are checked independently, and cancellation is explicit. The result remains
descriptive metadata, not permission to fetch it or a federation advertisement.

These rules address bounded catalog publication behavior, not complete
working-draft clause coverage, native qualification, or a release claim.

## Explicit source acquisition and retained origin

`CatalogSourceSelection.OpenByLabelAsync` reads a named
`/categories/{id}/registries` collection under the catalog's effective model.
It requires metadata-only Registry descriptions. The source compares the
exact label key and literal value on each entry's default Version and finishes
pagination before returning a unique match. An explicit description Version
changes which advertisement is used, not which entry matches. Pass the
catalog's read budget to share limits with target acquisition.

`CatalogDescription.IsFederationResolvable` checks whether the description
offers a usable binding the caller supports. Supply a parameter validator
for extension bindings. Classification neither invokes the access policy
nor contacts the target. A positive result does not override denial or
allow fallback from a malformed selected advertisement.

The server rejects changes to a stored description's `registryuri`, including
adding or removing it when only one Version remains. Use a new entry for a
different identity. Pass previous target contexts in `ObservedTargets` to
detect conflicting identities for unchanged advertisements in the same
catalog and description Version. Observations grant no access and do not
replace the selected root's identity check.

Configure credentials independently for the catalog and target. Inspect
`Annotations.ModelVersion` and `Annotations.ModelCompatibleWith` on both
the selected source's Group and Resource definitions before applying
domain-specific rules. These declarations do not prove runtime validation.

`CatalogSourceSelection.OpenAsync` composes a previously acquired, selected
description Version with one explicitly authorized binding factory. Selection
uses the existing priority, exact-profile and access-policy rules. The factory
is called once; its failure never tries another advertisement.
Access policy evaluates supported candidates, or a specific advertisement
chosen by position so that an explicit denial remains visible.
A denied candidate is never contacted. Selection may still use another
permitted candidate unless the caller chose the denied one by position.
Cancellation stops selection before the next policy decision or acquisition.
For Git, the returned source must retain the advertised revision selector
and mapping path, plus an immutable full commit ID. An omitted path selects
`xregistry`; an empty path selects the repository root.
For File, the acquired source must retain the selected layout. For OCI and
File OCI layouts, it must retain the advertised tag or digest and an immutable
root digest. A digest selection must resolve to that exact digest.

```csharp
// Read the description under catalogContext first; select its explicit or
// Meta-default Version before passing it here.
var description = CatalogDescription.FromResource(capturedResource);
await using var selected = await CatalogSourceSelection.OpenAsync(
    description, catalogContext, descriptionVersionXid,
    new AdvertisementSelectionOptions(["http"]),
    async (advertisement, budget, token) =>
    {
        // This explicitly allowed factory chooses its own destination-scoped
        // credentials, network policy and finite session deadline.
        var http = await HttpFederationReadSource.OpenAsync(
            new Uri(advertisement.Endpoint), transportOptions: null,
            options: null, budget: budget, cancellationToken: token);
        return new FederationSourceLease(http,
            () => { http.Dispose(); return ValueTask.CompletedTask; });
    },
    cancellationToken: cancellation);
var result = await selected.Source.ReadAsync(request, cancellation);
var origin = result.Context.CatalogOrigin;
```

The immutable `FederationCatalogOrigin` keeps the catalog's context/revision,
the exact description Version XID and the chosen advertisement, including its
parameters and original array position. The described Registry's context and
the requested content Version remain distinct. Metadata, exact/empty Documents
and external descriptors retain that origin without adding fields to Core
entities or fetching external bytes.

The acquired binding must match the selected locator and establish an effective
model and well-formed enabled resolution ownership. Source/model/owner changes fail
explicitly. The returned lease retains the factory's credential stamp and owns
its disposal; cancellation or validation failure after acquisition releases the
new lease. Already returned result content remains independently owned.

Selection work, source acquisition and nested catalog-origin hops are bounded.
Repeating the same selected description and destination on an active catalog
path returns `limit_exceeded` with diagnostic `discovery_cycle` before
reacquisition. This is not a missing Resource. Separate sibling selections
do not share a visited set. A different revision, access view or native
root can select the same endpoint without establishing a cycle.
The shared budget includes both the catalog-selected context and any context
opened by its binding. The HTTP overload uses those same counters for bootstrap,
model includes and all subsequent wire reads; callers must not create a new
budget inside the factory. Other bindings already accept a supplied read budget.

This is explicit entry acquisition, not automatic composition or a catalog
crawler. Callers must respect producer-owned resolution before traversing a
view's catalog, retain its chosen description capture, and authorize every
destination independently. Supplying metadata/context is not proof of publisher
authenticity. Descriptive relationships and websites are never executed.
