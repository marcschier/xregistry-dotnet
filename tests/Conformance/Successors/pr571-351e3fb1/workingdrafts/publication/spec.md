# xRegistry Publications: Channels and Snapshots

<!-- words: aba bytewise cas contenttype crlf etag etags jsonld namespace -->
<!-- words: offline readonly rebase rebasing readme subtrees walkthrough -->
<!-- words: versionid versionids xids xref xregistry -->
<!-- words: channelid originregistry originversion publications -->
<!-- words: REQUIREDEXTENSIONS reserialization workflow workflows -->
<!-- words: workingdrafts -->
<!-- words: sequencediagram -->
<!-- words: viewversion publication -->
<!-- words: filetransfer filetype metaepoch nodeid nsu opc opcua registryroot ua -->
<!-- words: registryuri mqtt topicbase expectedepoch -->

## Abstract

This working draft defines publications for any xRegistry domain. A publication
is the set of snapshots and channels that a publisher maintains under one scope
URI. A snapshot is an immutable captured Registry view. Its manifest is an
immutable JSON document that binds the view to the exact bytes of its model,
metadata, and selected documents. A channel is a mutable name, such as `stable`,
whose `head` selects one manifest.

All captured content is stored as xRegistry Version documents. A reader
retrieves an exact Version through its selected binding and checks its bytes.
An HTTP binding uses Core document operations. An OPC UA binding reads the
Version's native file object using FileType. Publication does not require an
HTTP facade or a separate content download service.

A reader opens a channel once and retains the selected manifest identity while
the publisher advances or rolls back the channel. Pinning does not extend
retention. Compatibility is checked separately. Neither a channel nor a
snapshot asserts compatibility.

## Table of Contents

- [Overview](#overview)
- [Scope and Terminology](#scope-and-terminology)
- [Model and Placement](#model-and-placement)
  - [Responsibilities and Prepared Content](#responsibilities-and-prepared-content)
  - [Storage Boundary](#storage-boundary)
  - [Resource Types](#resource-types)
- [Manifest and Integrity](#manifest-and-integrity)
  - [Byte Descriptors](#byte-descriptors)
  - [Manifest Format](#manifest-format)
  - [Registry JSON and Document Associations](#registry-json-and-document-associations)
  - [Capture Classification](#capture-classification)
- [Publishing and Opening a Channel](#publishing-and-opening-a-channel)
  - [Publishing a Snapshot](#publishing-a-snapshot)
  - [Head Update Rules](#head-update-rules)
  - [Opening a Channel](#opening-a-channel)
- [Open Context and Discovery](#open-context-and-discovery)
  - [Open Record](#open-record)
  - [OPC UA Access](#opc-ua-access)
  - [HTTP Projection](#http-projection)
- [Export, Federation and Binding Equivalence](#export-federation-and-binding-equivalence)
  - [Export](#export)
  - [Offline Packages](#offline-packages)
  - [Reference Comparison](#reference-comparison)
  - [Binding Equivalence](#binding-equivalence)
  - [Federated Sources](#federated-sources)
- [Domain Closure and Compatibility](#domain-closure-and-compatibility)
- [Workflows and Lifecycle](#workflows-and-lifecycle)

## Overview

Publication allows a publisher to replace a reviewed Registry state without
changing the state seen by readers that already selected it. For example, a
team can release a reviewed manual through `stable`, then publish an edit or
roll it back while a reader pages through the original state.

A live Registry serves its current state. That state is a poor release
artifact:

- Metadata and documents can change between two page requests, so a reader
  paging through a large Registry can combine two states.
- A Version ID names a Version, not its bytes. A Registry that permits
  document updates can serve other bytes under the same ID.
- Readers cannot tell a reviewed state from work in progress, and a
  publisher has no single switch to release, promote, or roll back a state.
- An offline copy of live state alone does not establish that it matches
  what the publisher released.

This extension separates preparing a state from releasing it. The publisher
stores everything a reader needs as immutable Version documents and records
their digests in a manifest. Releasing the state is one conditional update
of a channel's `head`. A reader follows `head` once, checks every byte it
reads against the manifest, and keeps using that manifest after the channel
moves, subject to the [retention rules](#workflows-and-lifecycle).

Publishing and reading involve three roles:

- The **publisher**, such as a release job, prepares content, stores the
  manifest and asks for the channel update.
- The **publication adapter** enforces the publication rules. It keeps
  snapshots immutable, retains the bytes they reference, and accepts only
  conditional updates to `head`.
- The **reader** opens a channel or an exact manifest and checks what it
  reads.

A publisher releases a snapshot using the same steps for every domain:

1. The publisher retains the exact domain Versions immutably or copies
   their bytes to publication object Versions.
2. It captures the Registry model and metadata as JSON and stores it as a
   Version document.
3. It writes a manifest that references those Versions with their digests and
   sizes, and stores it as a new snapshot.
4. The publisher submits a conditional update. The adapter moves `head`
   only if the channel Meta's `epoch` matches the expected value and the
   [head update checks](#head-update-rules) succeed.

[Model and Placement](#model-and-placement) describes the stored content,
[Publishing and Opening a Channel](#publishing-and-opening-a-channel) the
update and the reader, and
[Export, Federation and Binding Equivalence](#export-federation-and-binding-equivalence)
offline packages.

To apply the extension, a deployment adds channel, snapshot, and object
Resource types to its model. Object Versions store captured Registry JSON,
extension documents, or copied domain bytes. The deployment provides an
adapter that enforces the publication rules and chooses the bindings
readers use. A Registry reachable only through OPC UA serves the publication
through UA reads; HTTP is not needed.

## Scope and Terminology

The key words "MUST", "MUST NOT", "REQUIRED", "SHALL", "SHALL NOT", "SHOULD",
"SHOULD NOT", "RECOMMENDED", "MAY", and "OPTIONAL" in this document are to be
interpreted as described in [RFC 2119](https://www.rfc-editor.org/rfc/rfc2119).

This draft uses [xRegistry Core](../../core/spec.md#registry-model) and
the Core model from the same repository revision, with wire version
`1.0-rc4`. A binding's explicit Core edition governs that binding.
Core defines Registry entities and their
[IDs](../../core/spec.md#singularid-id-attribute). The
[Core model](../../core/model.md#registry-model) governs model interpretation.
The [Core `epoch` attribute](../../core/spec.md#epoch-attribute) governs the
expected state for an update to an existing entity.
[Federation](../federation/spec.md) defines Registry contexts, source selection,
reference bases, snapshot completeness, and package interpretation.
This extension adds publication descriptors and updates to named channels.
Publishing a local Registry does not require federation.

Automatic merging, rebasing, and write-through federation are outside this
extension. It also does not define global document IDs, signature formats
or distributed transactions.

The examples use one local Registry, `publication-example`. Its `set` Group
`manual` holds the `file` Resource `intro` in the `documents` collection.
Version `7` of `intro` is a 36-byte `text/plain` document. The publisher
releases this state under the scope `urn:example:manual-publication` and
selects it with the channel `stable`. The document contains the UTF-8 text
`Exact bytes of authored revision 7.` followed by one LF. Inline JSON
examples use UTF-8 and LF line endings, including a final LF after the
closing brace, for the size and digest checks.

A generic snapshot fixes bytes without interpreting them. The example
snapshot captures the 36 bytes of `intro` without inspecting its references.
Domain interpretation can require additional information. A Web of Things
(WoT) Thing Description (TD) can reference a Thing Model (TM). For snapshot
composition the WoT Consumer needs the exact TM Version that the publisher
validated. The
[WoT companion design](design/design.md#wot-channels-snapshots-and-dependency-bindings)
illustrates this use. The
[WoT closure rules](../models/wot/spec.md#544-publication-closure)
govern which reference occurrences the WoT Consumer checks and how it checks
them. Binding coverage does not on its own establish that the Consumer
can reconstruct a resolved TD. Other domains define their own closure
rules without changing channel or snapshot identity.

| Term | Meaning |
| --- | --- |
| Publication | Snapshots and channels that a publisher maintains under one scope. |
| Scope | Absolute URI naming the publication under its authority; not proof of authority. |
| Snapshot | Immutable captured Registry view as defined by Federation. |
| Manifest | Immutable JSON document binding a snapshot's view to exact stored bytes. |
| Byte descriptor | `reference`, `digest`, and `size` selecting and checking an exact Version's document bytes. |
| Snapshot ID | SHA-256 digest of the exact manifest bytes. |
| Channel | Resource identified by its owning Registry and Resource XID. Its Meta `head` selects one manifest. |
| Open context | One snapshot selection, with checked manifest and Registry descriptors, scope, and completeness. See [Open Context and Discovery](#open-context-and-discovery). |
| Open record | Schema-defined JSON representation of an open context. |
| Publication adapter | Component that enforces this extension over a Core store. |

Channel names and snapshot IDs are not document Version IDs. Groups remain
organizational containers. A Group that holds channel or snapshot Resources
MUST NOT be used or interpreted as a channel, a snapshot, or a compatibility
declaration.

## Model and Placement

Publication state uses ordinary Core Resources:

- A channel Resource holds the mutable selection in its Meta.
- A snapshot Resource holds one immutable manifest.
- An object Resource stores captured Registry JSON, extension documents, or
  copied domain bytes.

Existing domain Versions can also supply retained content. A publication
adapter enforces the behavior that a Core model cannot express.

### Responsibilities and Prepared Content

The publisher prepares the content, validates its Core graph and applicable
domain requirements, and arranges for readers to retrieve it. It can be an
authorized application or a release job. The publication adapter checks
the manifest and scope, and enforces snapshot immutability, retention, and
conditional channel updates. The Registry serves the captured bytes through
its supported bindings. The publisher and adapter can be part of the same
deployment; they are responsibilities, not a requirement for separate
processes or hosts.

Before selecting a snapshot through a channel, the publisher prepares:

| Content | Prepared by the publisher | Purpose for the reader |
| --- | --- | --- |
| Domain documents | The publisher retains exact domain Versions or copies their bytes to object Versions. | The reader obtains the content associated with the selected Versions. |
| Captured Registry JSON | The publisher captures or assembles the selected view's complete internal graph and model in Core document view, then stores those bytes as an object Version. The example calls the local file `registry.json`. | The reader interprets the selected entities, Versions, and model without reading changing live metadata. |
| Manifest | The publisher records descriptors for the captured Registry JSON and documents and stores those bytes as the snapshot's `manifest` Version. | The reader identifies and checks the exact bytes belonging to this snapshot. |

The captured Registry JSON is a stored representation of the selected view,
not the live Registry endpoint. It is an ordinary Version document. For
example, a publisher can obtain document-view JSON through Core export or
assemble it from the selected content. The
[capture classification](#capture-classification) describes how that state
was obtained; exporting a live Registry does not by itself establish atomic
source capture.

The Registry JSON and manifest serve different purposes. The Registry JSON
describes the captured entities and their model. The manifest binds that
representation and the separately stored document bytes to their digests.
Reading only the live Registry could observe later metadata changes; reading
only the manifest would not supply the model and entity graph.

The captured view is the domain state being released. Its model need not
include the publication store's control Resources. The publisher prepares
that view before storing its manifest; the manifest does not describe itself.

### Storage Boundary

The publisher is responsible for storing the referenced Version documents,
directly or through its publication service. Setting `head` does not
generate, upload, or copy them. The publication adapter validates the prepared
`head` before making it visible.

This extension defines the representations and their publication behavior,
not a general upload API for backing storage. An authorized publisher uses
the Registry's supported create and write operations or an internal
publishing process. The Registry can use a database, an object store, or a file
system internally. The interoperable retrieval contract is an exact
xRegistry Version document; an arbitrary downloadable file is not a
publication reference. A read-only binding can expose content prepared
through another interface without offering publication writes.

Loading the model does not enforce publication immutability, conditional
updates to `head`, retention, digest identity, or authorization. A publication
adapter, such as a server module or storage layer, MUST enforce those
behaviors. A Core-only store MUST NOT advertise publication
support merely because it loaded the model. Public APIs MAY be read-only.

The example's `manifest.json` and `registry.json` names illustrate one
snapshot. Publishing another snapshot does not authorize replacing bytes
reachable from current heads or retained snapshots. An already-open read is
subject to the same [retention rules](#workflows-and-lifecycle).

### Resource Types

The [model](model.json) defines `channels`, `snapshots`, and `objects`, with
singular names `channel`, `snapshot`, and `object`. It places them in an
example organizational Group type, `publications`, whose singular name is
`publication`. The sample channel `stable` belongs to the Group `team`, at
`https://publisher.example.test/publications/team/channels/stable`.
A deployment MAY import these Resource types into its existing organizational
Group types using Core
[`ximportresources`](../../core/model.md#reuse-of-resource-definitions).
It MUST preserve the shared Resource definitions. Group IDs identify neither
channels nor publication scopes.

The generated model schemas describe the Registry
metadata in JSON Schema, JSON Structure, Avro, and OpenAPI. These schemas are
separate from the manifest and open-record schema below. Model loading and
schema validation do not enforce channel updates or snapshot retention.

A channel is a metadata-only Resource. The caller MUST identify it by
its owning Registry and channel Resource XID. The `channelid` names the
channel within its Group. For example, `/publications/team/channels/stable`
and `/publications/docs/channels/stable` can coexist in one Registry under
the same publication scope. The channel's Meta contains:

| Attribute | Meaning |
| --- | --- |
| `scope` | Immutable publication scope URI. |
| `head` | Byte descriptor of the selected manifest. The adapter updates `reference`, `digest`, and `size` together. |
| Core [`epoch`](../../core/spec.md#epoch-attribute) | Expected-state token for conditional Meta updates. |

The sample [channel Meta](samples/channel.json) for `stable` contains these
attributes. Core's other Meta attributes are omitted:

```json
{
  "scope": "urn:example:manual-publication",
  "epoch": 12,
  "head": {
    "reference": {
      "registry": {
        "binding": "http",
        "endpoint": "https://publisher.example.test"
      },
      "version": "/publications/team/snapshots/9c594b8c974c860df54d58e8a94a5126ba71b1374eba7a3a368d3880bcb1631c/versions/manifest"
    },
    "digest": "sha256:9c594b8c974c860df54d58e8a94a5126ba71b1374eba7a3a368d3880bcb1631c",
    "size": 1145
  }
}
```

A snapshot Resource serves its manifest as its sole document Version, with
explicit Version ID `manifest`. Its Resource ID is the 64 lowercase
hexadecimal characters of its Snapshot ID. The snapshot Resource for the
manifest selected above therefore has the ID given by `head.digest` without
the `sha256:` prefix.

An object Resource in the example uses the explicit Version ID `content`;
its document media type depends on the captured content. A publisher MAY
reuse existing exact Versions instead of copying their bytes, provided the
adapter ensures their immutability and retention. Changed captured bytes
need another object identity; `registry-capture` is not an overwrite target
for every release.

A channel's `head` can select an existing manifest in another Registry that
the caller is authorized to access, provided the manifest has the channel's
scope. The model declares `head.reference.version` as a string because
Core's [`xid` data type](../../core/spec.md#data-types) checks types in
the local Registry. The adapter checks the target in the Registry selected
by `head.reference.registry` under [Byte Descriptors](#byte-descriptors).
Forking in this way does not require copying the snapshot's document
revisions. The current manifest's `parent` descriptor MAY reference a
predecessor manifest in another authorized Registry. The descriptor
records preparation history rather than channel selection.

The following graph distinguishes references from storage layout. Only the
channel's `head` moves; an open context retains the selected manifest and
Registry descriptors. Reads do not depend on parent history, when present.

```mermaid
flowchart LR
    C["Channel Meta: mutable head and epoch"] --> M["Immutable manifest"]
    O["Reader's open context"] --> M
    O --> R["Registry document-view bytes"]
    M --> R
    M --> D["Exact document bytes and origin associations"]
    M --> E["Domain or provenance extensions, when present"]
    M -. "Preparation history, when present" .-> P["Parent manifest"]
```

## Manifest and Integrity

A manifest defines one snapshot in JSON. It identifies the publication scope,
records how the state was captured, and lists byte descriptors for the
Registry JSON and every captured document. The digest of the exact manifest
bytes is the Snapshot ID. A change to the state described by a manifest
therefore produces another snapshot.

### Byte Descriptors

A reader needs to obtain the exact bytes that the publisher checked. A
Version reference alone cannot identify those bytes: its content can change,
while unchanged bytes can be shared by several snapshots or moved to another
location. A byte descriptor separates access from byte identity. Its
`reference` selects an exact Version, `digest` identifies the bytes, and `size`
gives their exact length. The channel's `head`, the manifest's `registry`
field and each document's `content` use byte descriptors.

A byte descriptor MUST contain `reference`, `digest` as `sha256:` followed
by 64 lowercase hexadecimal characters, and non-negative integer byte `size`.
Its `reference` MUST contain `registry` and `version`:

- `registry` contains the selected `binding`, credential-free absolute
  `endpoint`, and OPTIONAL `parameters`. Their meanings and validation follow
  the Federation
  [binding definitions](../federation/spec.md#discovery-and-binding-selection).
  This is one selected access context, not a catalog advertisement list.
  Priority and implicit HTTP access are not part of this reference.
- `version` is a string containing an exact
  [Version XID](../../core/spec.md#xid-attribute). The reader or adapter
  checking the descriptor MUST validate that XID against the model of
  the Registry selected by `reference.registry`. It MUST NOT substitute
  a Resource's default Version or interpret a NodeId as the XID.

A reader or adapter MUST reject a descriptor that omits any of these
mandatory fields, for example one that supplies only a URL.

The referenced Version MUST serve the stored document bytes, not a fresh
serialization of entity metadata. This applies to Registry JSON and JSON
manifests as well as binary documents. Snapshot manifests, captured Registry
JSON, captured domain bytes, and extension documents MUST be stored as
Version documents.

Publication constrains the references a publisher can supply and a reader
can use. The following rules apply to each supported binding:

- For [Git](../bindings/git.md#revision-and-object-selection),
  `parameters.revision` MUST be a complete commit object ID even though
  the binding also accepts refs.
- For [OCI](../bindings/oci.md#2-advertisement-and-root-selection) and
  [File OCI layouts](../bindings/file.md#layout-selection-and-reads),
  `parameters.reference` MUST be a digest even though the bindings also
  accept tags.
- For a File document tree, the reader applies the binding's
  [containment and change checks](../bindings/file.md#containment-and-concurrent-changes).
- HTTP, OPC UA and MQTT references rely on the publication adapter's retained
  immutable Versions; the binding endpoint and Core Version ID do not prove
  immutability. The same applies when a Registry uses external physical
  storage: the Version document operation supplies the retained
  checked bytes.

For HTTP, the reader uses the selected Registry root and exact Version XID
in [Core's Version `GET`](../../core/http.md#get-groupsgidresourcesridversionsvid)
without `$details`.

For MQTT, the reader requests `document/read` followed by the exact Version
XID under the selected `topicbase`. It applies
[Federation's MQTT read rules](../federation/spec.md#mqtt-native-reads)
for model applicability, provenance and external locators. It verifies the
[document bytes](../bindings/mqtt.md#document-bytes), not the Base64 text
or a locator. This extension does not require MQTT support.

For OPC UA, the reader follows the
[binding's selection rules](../bindings/opcua.md#101-advertisement-and-registry-selection)
for the endpoint, application, and `registryroot`. The latter is a native
NodeId for the Registry root, not the Core XID of the Version. The reader
[resolves the exact Version](../bindings/opcua.md#42-resolving-xregistry-xids-to-opc-ua-nodes)
under that root, uses the
[UA FileTransfer lifecycle](../bindings/opcua.md#5131-filetransfer-read-lifecycle),
and checks the raw bytes after bounded reads.
The following reference selects a captured Registry JSON document without
HTTP:

```json
{
  "registry": {
    "binding": "opcua",
    "endpoint": "opc.tcp://ua.example.test:4840",
    "parameters": {
      "registryroot": "nsu=urn:example:publication;s=Registry"
    }
  },
  "version": "/publications/team/objects/registry-capture/versions/content"
}
```

The example selects the `content` Version of `registry-capture` under the
specified UA root. The NodeId identifies that root, not the Version.

Before contacting a destination, the reader or adapter applies
[Federation's security rules](../federation/spec.md#security-considerations)
under caller policy. A descriptor grants no authority. The reader MUST
report a failed read and MUST NOT automatically retry through another
binding, a live export, or a newer channel head.

For federated reads, the reader MUST report the following
[Federation outcomes](../federation/spec.md#errors). These are not new
Core protocol errors. More specific binding and domain failures apply
where defined, including failures while obtaining bytes for verification.

| Condition | Outcome |
| --- | --- |
| Unsupported binding | `unsupported_binding` |
| Malformed descriptor, record or mandatory evidence; missing mandatory key; duplicate equivalent object-map reference | `invalid_package` |
| Unsupported publication format version | `unsupported_version` |
| Unsupported mandatory extension semantics or evidence profile | `unsupported_operation` |
| Conflicting checked scope, context or source state | `inconsistent_snapshot` |
| Size or digest mismatch for retrieved bytes | `integrity_error` |
| Access denied by policy | `policy_denied` |
| Referenced bytes unavailable without a more specific failure | `unavailable` |

### Manifest Format

The [schema](schemas/publication.json) defines format
`xregistry-publication/1`. Every manifest has:

| Field | Meaning |
| --- | --- |
| `format` | Exact publication format discriminator. |
| `scope` | Publication scope URI. |
| `capture` | [How the selected state was captured](#capture-classification): `assembled`, `source-snapshot`, or `live-observation`. |
| `completeness` | Federation `linked` or `offline-complete` classification. |
| `registry` | Descriptor of the selected view's complete internal graph and model in Core document-view JSON. |
| `documents` | Associations between captured Version XIDs, origin information, and descriptors used to retrieve the bytes. |
| `parent` | OPTIONAL descriptor of the preparation predecessor. |
| `extensions` | OPTIONAL object mapping extension URIs to byte descriptors, including closure and provenance descriptors. |
| `requiredExtensions` | OPTIONAL array of URI keys identifying extensions needed to interpret this manifest. |

The running example's complete [manifest](samples/manifest.json) is:

```json
{
  "format": "xregistry-publication/1",
  "scope": "urn:example:manual-publication",
  "capture": "assembled",
  "completeness": "offline-complete",
  "registry": {
    "reference": {
      "registry": {
        "binding": "http",
        "endpoint": "https://publisher.example.test"
      },
      "version": "/publications/team/objects/registry-capture/versions/content"
    },
    "digest": "sha256:aa7e621b0e82a119a6c729da6ce732c20fed2541348ba724accdbc9923c9c1ac",
    "size": 19093
  },
  "documents": [
    {
      "viewVersion": "/sets/manual/documents/intro/versions/7",
      "originRegistry": "https://author.example.test/registry",
      "originVersion": "/sets/manual/documents/intro/versions/7",
      "base": "https://author.example.test/manual/intro.txt",
      "content": {
        "reference": {
          "registry": {
            "binding": "http",
            "endpoint": "https://publisher.example.test"
          },
          "version": "/sets/manual/documents/intro/versions/7"
        },
        "digest": "sha256:0a3fdd7ff022bd6a263d031e640fd0bc074fa877ed320a367784067b7a1d78e1",
        "size": 36
      }
    }
  ]
}
```

The channel's `head` carries the digest of these 1145 bytes. The `registry`
descriptor selects the 19093-byte Registry JSON Version document.
The one `documents` entry associates Version `7` of `intro` in the view
with its origin and its 36 bytes. The view and origin XIDs happen to match;
they are interpreted in different Registry contexts. The reader uses the
`content` reference to retrieve the retained bytes. This manifest records no
preparation history, so it has no `parent`.

For each descriptor it uses, the reader MUST check the byte count and
SHA-256 of the referenced document against the descriptor's `size` and
`digest`. Manifest identity covers exact UTF-8 bytes, not parsed JSON
equality. Whitespace changes can produce another ID. Publishers SHOULD use
deterministic serialization. This format does not canonicalize arbitrary
domain documents.

A manifest MUST NOT include its own digest. The reader MUST reject an
unsupported manifest format. Each `requiredExtensions` entry MUST identify
a descriptor in the manifest's `extensions` object. The reader MUST check
that each listed descriptor is present and reject unsupported mandatory
extension semantics. [Byte Descriptors](#byte-descriptors) distinguishes
the federated read outcomes. Unlisted extensions are OPTIONAL to generic
readers. A caller requesting a domain profile requires that profile's
extension and validation.

### Registry JSON and Document Associations

The manifest's `registry` descriptor covers the captured metadata,
[full model and available model source](../../core/model.md#retrieving-the-registry-model).
Registry JSON MUST use Core [document view](../../core/spec.md#doc-flag).
It MUST contain a
[complete internal graph](../federation/spec.md#snapshots-and-completeness)
and preserve model material and includes under
[Federation's read rules](../federation/spec.md#read-operations).
The enabled capabilities MUST describe the captured view rather than the
source server's write capabilities. Where disclosure is authorized, the
publisher MUST preserve the captured view's reported
[`registryuri`](../federation/spec.md#registry-identity) at the root of the
captured JSON.

In the [example capture](samples/registry.json), the root's `self` is `#`.
The `intro` Resource's `metaurl` identifies its inlined Meta entity.
That entity's `defaultversionurl` and Version `7`'s `self` both point to
`#/sets/manual/documents/intro/versions/7`. The `documents` association
supplies the descriptor for the separately stored bytes.

Each document association identifies one captured document:

| Field | Meaning |
| --- | --- |
| `viewVersion` | Version XID in the captured view. |
| `originRegistry` | Authorized absolute origin URI for the supplying Registry. This is provenance, not a retrieval instruction. |
| `originVersion` | Exact Version XID of the supplier in that source Registry under [Federation's origin rules](../federation/spec.md#read-operations). |
| `base` | Captured absolute document URI available as a reference base under the domain profile. |
| `content` | Byte descriptor of the exact document bytes. |

When a view is served from another location, the origin fields preserve the
document's source identity. The domain profile determines how the reader
uses the captured `base`. For example, the
[WoT closure rules](../models/wot/spec.md#544-publication-closure) give
a TD's embedded `base` precedence when it is present. The association does
not override that value or establish a retrieval location.
View Version XIDs MUST be unique, including under Core's
case-insensitive uniqueness rules. The association MUST NOT change the
document's authored identifiers.

If the source Registry reports `registryuri`, the association's
`originRegistry` MUST equal that exact decoded string. If the source
Registry does not report `registryuri`, the publisher uses the previously
established absolute origin URI for that source as provenance. This
fallback does not assert a Federation identity. The publisher MUST NOT
infer either URI from a serving endpoint. If the publisher lacks an
established absolute origin URI or policy forbids disclosing the applicable
URI, the publisher MUST NOT publish the association.

For example, the source in the manifest above does not report `registryuri`.
The publisher already has permission to disclose the established origin URI
`https://author.example.test/registry`. The `content` descriptor identifies
a different serving location, `https://publisher.example.test`.

An offline-complete manifest MUST supply a document association for every
declared Version document in the captured view. A Core alias whose document
operation resolves to an included Resource does not need a separate
association. Linked snapshots MAY reference exact Versions in another
Registry, but MUST NOT claim that bytes omitted from their offline package
are available offline. An authored link inside a Version document remains
part of its bytes; generic completeness does not require retrieving the
link's target. If the publication captures the target's bytes, the publisher
stores them as a Version document too. Metadata-only types do not acquire
documents by appearing in a manifest. The publisher MUST capture domain
bytes through raw reads or the byte-preserving
[Core binary representation](../../core/spec.md#binary-flag), not by parsing
JSON and serializing it again.

A change to the model, captured metadata, document selection, or extensions
changes the manifest's checked graph and therefore its ID. A parent records
preparation history only; it establishes neither compatibility nor numeric
order and defines no merge algorithm. Reading a snapshot MUST NOT require
reading its parent.

### Capture Classification

The `capture` classification describes how the selected state was obtained:

- `assembled` denotes an intentionally constructed set.
- `live-observation` denotes source reads without a source-wide consistency
  guarantee.
- `source-snapshot` is permitted only when the source guarantees that the
  reads used one immutable captured state. The publisher MUST store the
  source identity and capture evidence in a provenance extension Version
  document. It MUST put the document's byte descriptor in `extensions`
  under the extension URI and list that URI in `requiredExtensions`.

All three classifications require immutable output and a complete
internal graph. A reader requiring atomic source capture MUST report
`unsupported_operation` for `assembled` or `live-observation`.

For `source-snapshot`, every reader MUST check the provenance declaration
and verify the evidence, even if the caller does not require atomic capture.
The reader checks the descriptor and its mandatory marker before evaluating
the evidence. It MUST verify the provenance document's bytes against that
descriptor before interpreting them. It MUST use a supported evidence
profile and a trusted source to establish that the captured model, metadata
and document bytes came from one immutable source state. The classification
and digest alone do not establish that fact. This extension does not define
a universal evidence format.

The reader reports `invalid_package` if the manifest omits the provenance
descriptor or its `requiredExtensions` entry, or if the verified evidence
is malformed. It reports `unsupported_operation` for an unsupported evidence
profile and `inconsistent_snapshot` if verified evidence identifies different
source states. A size or digest mismatch yields `integrity_error`. The
reader preserves the applicable access or retrieval failure when it cannot
obtain the referenced bytes. For example, a missing file at a valid bundle
path yields `unavailable`, not a missing declaration.

## Publishing and Opening a Channel

An authorized publisher makes a prepared snapshot visible through a channel
by updating its `head`. The update procedure below starts with an existing
channel, rather than creating one and setting its initial `head`. A reader
opens the channel once and keeps the snapshot it selected, whatever the
channel selects later.

### Publishing a Snapshot

The manifest and necessary content are written before `head` is updated;
they become part of the channel's published state only when selected by `head`.
An authorized publisher MUST follow this procedure:

1. The publisher reads the channel's Meta and retains `scope`, `head`,
   and `epoch`.
2. It publishes or reuses the desired document revisions and captures or
   assembles the Registry metadata and model as document-view JSON.
3. The publisher validates the captured Core graph and applicable domain
   requirements. It stores the necessary content as Version documents
   and stores the manifest that references them under the
   [prepared content rules](#responsibilities-and-prepared-content).
4. The publisher submits a conditional update to the same channel Meta
   with the `epoch` from step 1. The adapter applies the update atomically
   under the [head update rules](#head-update-rules).

S12 and S13 below are short labels for manifest descriptors, not literal
snapshot IDs. S12 is the sample manifest, which `stable` selects at epoch 12.
It references the retained `intro` Version at
`/sets/manual/documents/intro/versions/7` and the captured Registry JSON at
`/publications/team/objects/registry-capture/versions/content`. An author
edits `intro`, and the publisher releases the edit as S13:

- Step 1 returns `head` S12 and epoch 12.
- Step 2 stores the edited `intro` bytes as a new Version. Unchanged Versions
  and their bytes are reused.
- Step 3 stores the new Registry JSON under an object identity that differs
  from S12's. It stores any newly captured document bytes as Version
  documents. The publisher constructs a manifest with descriptors for those
  Versions and stores it as the `manifest` Version of a new snapshot Resource.
  The digest of the manifest bytes identifies the snapshot whose descriptor
  is labeled S13. The content is available before the
  publisher attempts to move `stable`.
- In step 4, the adapter sets `head` to S13 if the epoch is still 12 and
  advances the epoch to 17 in the [state table](#opening-a-channel).

The new `head`'s `reference` selects the snapshot's exact `manifest`
Version through a supported Registry binding. The new `head`'s `digest`
and `size` identify the manifest bytes independently of storage location.

For HTTP, step 4 uses Core's
[Meta update](../../core/http.md#patch-and-put-groupsgidresourcesridmeta).
The expected epoch belongs to that channel's
[Meta entity](../../core/spec.md#meta-entity), not the Registry root.

A failure before step 4 prevents this attempt from changing the channel. In
the example, a failure in step 2 or 3 leaves `head` selecting S12 if no other
publisher changes it.
Unreferenced staged objects are not part of the channel's published state,
so no transaction across document uploads is needed.

### Head Update Rules

The following rules govern step 4. The manifest, scope, and retention
checks also apply to a channel's initial `head`. The expected-state
comparison applies to an update of an existing channel, not creation.

- The adapter compares decoded `scope` strings exactly, without URI
  normalization. It MUST preserve the channel Meta's `scope` on update and
  reject an attempt to change the scope with
  [`invalid_attribute`](../../core/spec.md#invalid_attribute) on `scope`.
  If the new manifest's scope differs from the channel's scope, the
  adapter MUST reject the proposed `head` with `invalid_attribute` on `head`.
- The adapter MUST NOT use the channel's Core default Version as a
  second authority for publication selection.
- Before making the new `head` visible, the adapter MUST perform the
  checks on the manifest itself described under
  [Opening a Channel](#opening-a-channel), including its descriptor and
  scope. The adapter MUST enforce the
  [immutability and retention rules](#workflows-and-lifecycle) for the content
  selected by that `head`. The adapter is not REQUIRED to repeat the
  publisher's validation of the Core graph or applicable domain requirements.
- The adapter MUST reject a `head` update that omits the expected Meta
  `epoch` or supplies `null`, with `invalid_attribute` on `epoch`. Core
  treats both values as an unconditional update, which Publication does
  not permit for `head`. The adapter rejects a stale non-null value with
  Core's [`mismatched_epoch`](../../core/spec.md#mismatched_epoch).
- On rejection, the adapter MUST leave `head` and the channel Meta's
  `epoch` unchanged.
- The adapter MUST make an accepted `head` update durable.
- An implementation lacking atomic compare-and-update MUST NOT offer
  publication writes.

For example, a second publisher that also read epoch 12 cannot replace S13
with its own S14. Its update supplies epoch 12, the adapter returns
`mismatched_epoch`, and `head` stays S13.

The adapter MUST advance the channel Meta's `epoch` on every successful
`head` update, including rollback. Rolling `stable` back from S13 to S12
moves the epoch from 17 to 21, not back to 12.

After deletion, the authority MUST NOT reuse the channel Resource XID in
its owning Registry. It MUST retain the non-reuse history or use a distinct
Resource identity. This prevents an old epoch from authorizing a write to
a recreated channel. The restriction does not reserve the bare `channelid`
in other Groups.

A timeout does not tell the publisher whether its update to `head` took
effect. Before retrying, the publisher MUST reread the same channel's Meta
and reconcile the observed `head` and `epoch` with the intended update.
A matching `head` can confirm the intended selection without showing which
request set it. A different `head` can reflect an intervening authorized
update. This read-back applies to updates to `head`, not to the underlying
API's document-write retry semantics.

### Opening a Channel

An authorized reader opens a channel by reading its Meta once, verifying the
manifest at `head`, and establishing the immutable context described in
[Open Context and Discovery](#open-context-and-discovery). The reader uses
that snapshot for every subsequent read and page request. The reader
MUST NOT reread the channel to fill missing members. Refresh is a new
open operation.

The reader MUST verify the manifest's size and digest against the selected
descriptor. The reader MUST check that the exact Version reference
identifies the `manifest` Version of a snapshot Resource whose ID is the
digest without the `sha256:` prefix. The reader MUST check the format and
semantics of the manifest's `requiredExtensions` under
[Manifest and Integrity](#manifest-and-integrity). When opening a channel,
the reader MUST compare the decoded `scope` strings of the manifest and
channel Meta exactly, without URI normalization. If they differ, it MUST
reject the open with `inconsistent_snapshot`. This read outcome differs
from the adapter's rejection of an invalid write under
[Head Update Rules](#head-update-rules).

A reader opening `stable` after step 4 reads `head` S13 and epoch 17. It fetches
the manifest through the exact Version reference in `head` and checks its
size, digest, snapshot identity, and scope. The reader retrieves and
verifies the Registry JSON using the manifest's `registry` descriptor.
For each document it needs, the reader uses that document association's
`content` descriptor. If bytes are missing or fail verification, it reports
the applicable retrieval or integrity failure without reopening the
channel.

For a direct open, the caller supplies the exact manifest descriptor instead
of obtaining it from a channel. The reader checks the manifest and Registry
descriptors and applies the caller's authority policy to retrieval. There
is no channel scope to compare. If an open record is supplied, its `scope`
MUST match the checked manifest as specified under [Open Record](#open-record).

The reader retains the manifest and Registry descriptors in its open record.
Later reads and offline replay use that record instead of reopening the
channel.

The sequence below illustrates one publisher and reader:

```mermaid
sequenceDiagram
    participant P as Publisher
    participant C as Publication adapter (channel Meta)
    participant S as Immutable snapshot store
    participant R as Reader
    P->>C: Read head S12 and epoch E0
    P->>S: Stage and validate S13 and necessary bytes
    P->>C: Set head S13 if epoch still E0
    alt Expected epoch matches
        C-->>P: Head S13, epoch E1 greater than E0
        R->>C: Open once
        C-->>R: Select S13
        R->>S: Verify S13 and retain its context
        P->>C: Request rollback to S12 if epoch still E1
        C-->>P: Head S12, epoch E2 greater than E1
        R->>S: Continue reading S13, not the channel
    else Another publisher changed the epoch
        C-->>P: mismatched_epoch, do not replace head
    end
```

These illustrative states summarize the sequence. Epochs increase. The chosen
values do not require increments of one.

| Operation | Expected epoch | Head after operation | Meta epoch | Reader state |
| --- | --- | --- | --- | --- |
| Initial state | Not an update | S12 | 12 | Not opened |
| Publish S13 | 12 | S13 | 17 | Opens S13 |
| Stale attempt to publish S14 | 12 | S13 | 17 | Remains on S13 |
| Roll back to S12 | 17 | S12 | 21 | Remains on S13 |
| Update times out | Previously read epoch | Unknown until read-back | Unknown until read-back | Remains on S13 |

## Open Context and Discovery

A reader MUST follow the rules for each access interface it supports:
[HTTP projection](#http-projection), [native OPC UA](#opc-ua-access),
or [offline packages](#offline-packages). These interfaces use the same
manifest, scope, completeness, pinning, and failure rules.

An open record carries the reader's snapshot selection beyond the request
that opened the channel. It allows a later page request, another process or
an offline replay to use the same snapshot without consulting the channel
again.

### Open Record

The schema defines the `open` record with `format`, `scope`, `snapshot`,
`registry`, `completeness`, OPTIONAL `channel` selection, and OPTIONAL
constituent `sources` copied from the checked
[composition record](#federated-sources). Here
`format` is `xregistry-open/1`. On a direct channel open, the reader can
record the selected Registry access, channel Resource XID, and Meta epoch
from the coherent observation it used. A channel `reference` has `resource`
instead of `version` because it identifies a channel Resource. The sample
[open record](samples/open.json) for a reader that opened `stable` at epoch 12
is:

```json
{
  "format": "xregistry-open/1",
  "scope": "urn:example:manual-publication",
  "snapshot": {
    "reference": {
      "registry": {
        "binding": "http",
        "endpoint": "https://publisher.example.test"
      },
      "version": "/publications/team/snapshots/9c594b8c974c860df54d58e8a94a5126ba71b1374eba7a3a368d3880bcb1631c/versions/manifest"
    },
    "digest": "sha256:9c594b8c974c860df54d58e8a94a5126ba71b1374eba7a3a368d3880bcb1631c",
    "size": 1145
  },
  "registry": {
    "reference": {
      "registry": {
        "binding": "http",
        "endpoint": "https://publisher.example.test"
      },
      "version": "/publications/team/objects/registry-capture/versions/content"
    },
    "digest": "sha256:aa7e621b0e82a119a6c729da6ce732c20fed2541348ba724accdbc9923c9c1ac",
    "size": 19093
  },
  "completeness": "offline-complete",
  "channel": {
    "reference": {
      "registry": {
        "binding": "http",
        "endpoint": "https://publisher.example.test"
      },
      "resource": "/publications/team/channels/stable"
    },
    "epoch": 12
  }
}
```

The reader MUST compare the open record's `snapshot` with the selected
manifest descriptor and the open record's `registry` with the checked
manifest's `registry` descriptor. The reader compares references under
[Reference Comparison](#reference-comparison) and digests and sizes exactly.
It MUST compare the record's decoded `scope` and `completeness` strings
exactly with the checked manifest's values, without URI normalization.
The reader MUST report `inconsistent_snapshot` if these checks establish
a disagreement. In the sample, `snapshot` equals the channel's `head`,
and `registry` equals the manifest's `registry` field.

When replaying a supplied open record, the reader MUST validate the shape
and declared access mapping of any `channel` member. That member is
informational provenance. The reader does not authenticate the recorded
observation by verifying the manifest. It MUST NOT reread the channel
or use the member to authorize access or select a snapshot.

An open record is transport and access context. It is neither a new Core
entity nor a replacement for `self`. The record supplies the information
needed to retrieve the manifest and captured Registry JSON Version document.
It MUST be available to the caller rather than kept only in logs. A library
or native-binding implementation providing publication-context access MUST
return the equivalent schema-defined record or report that access as
unsupported.

### OPC UA Access

For OPC UA, the adapter follows the
[binding's publication rules](../bindings/opcua.md#104-trust-and-live-consistency).
It MUST obtain the channel Meta's `scope`, complete `head` and
authoritative `epoch` from one coherent observation. The domain mapping
identifies the authoritative counter for the
[native representation](../bindings/opcua.md#510-resource-metadata-and-resource-documents).
The adapter uses a metadata-only Resource's `Epoch` only if that mapping
equates it to the channel's Core Meta `epoch`. For a mapping that exposes
logical Resource Meta, the adapter uses that Resource's `MetaEpoch`.
Neither a Registry counter nor a delegated Version counter qualifies.

The adapter MUST report `unsupported_operation` if the declared mapping
cannot supply that state. It MUST report `inconsistent_snapshot` if it
observes a mixed `head` or a `head` with another update's epoch. Other read
failures follow the
[OPC UA resolver outcomes](../bindings/opcua.md#111-federation-resolver-outcomes).

The reader resolves the retained references through the selected bindings.
The publication-context provider returns the checked open record to the
caller. No HTTP Link, standard UA context node, or new companion Method is
implied.

An adapter offering UA publication writes MUST atomically replace the
complete `head` against the expected authoritative channel epoch and
enforce the [head update rules](#head-update-rules). It MAY use a declared
native update that provides those guarantees. A Core Meta `epoch` of zero
is a value. The adapter MUST NOT use a native update that disables the
comparison for the supplied value, for example a Method that treats
`ExpectedEpoch = 0` as an unconditional update.
Separate Property writes or a batch of Write requests do not establish
atomicity. Without a supported guarded write mapping, the adapter MUST
report `unsupported_operation` for publication writes; native read
support does not imply write support.

### HTTP Projection

A publication HTTP projection MUST serve a snapshot-specific Registry root
through Core HTTP. The root response MUST contain an HTTP `Link` with an
absolute `rel` URI of
`https://xregistry.io/workingdrafts/publication/context`, targeting the
associated open-record JSON. The root's metadata response and its open
record MUST describe the same snapshot. The link target is subject to the
same credential and redirect policy as any other destination.

A moving channel endpoint MAY redirect to that snapshot-specific root.
If it serves a response directly, navigation, pagination, and the context
link MUST remain bound to the selected snapshot. A service unable to supply
this guarantee MUST report live behavior, not publication conformance. It
does not supply the publication context link for an unpinned live response.
The extension does not change ordinary non-publication HTTP endpoints.

A pin-aware reader MUST obtain and validate the open record and manifest
before reporting that a result is pinned. In an HTTP projection,
snapshot-specific API `self` and navigation URLs MUST be retrievable Core
URLs. Checking the stored Registry descriptor verifies the captured JSON
bytes, not the bytes of a projected API response. The HTTP adapter serves
the same [graph](../bindings/http-federation.md#live-capture-and-errors)
and document associations. Native projections use their binding's addressing
and selected context. The manifest associations retain source identities.
Equal XIDs or root epochs do not establish a common context.

The following synthetic response fragment illustrates how an HTTP adapter
could expose the checked open record. It is neither traffic from an
implemented adapter nor a prescribed URL layout:

```http
HTTP/1.1 200 OK
Content-Type: application/json
Link: <https://publisher.example.test/contexts/manual-12.json>; rel="https://xregistry.io/workingdrafts/publication/context"
```

Here the response is from a snapshot-specific Core root such as
`https://publisher.example.test/views/manual-12`. The context target
returns the open record above. Its `registry` descriptor fixes the captured
graph. A second collection page follows the snapshot-specific response's
navigation rather than reopening `stable`. The API's navigation URLs
belong to the selected projection. The manifest's document associations
retain the original Registry and Version identities and the base for
relative references. A domain extension can record original document
URIs separately.

## Export, Federation and Binding Equivalence

### Export

Export is a binding operation over the selected view. For HTTP,
Core [`GET /export`](../../core/http.md#get-export) is the
[document-view](../../core/spec.md#doc-flag) and inlining operation. On a
publication root it MUST serialize only the already selected snapshot.
Native bindings use their own export operations; this extension does not
require them to issue HTTP requests.

A publisher MAY also expose the exact captured Registry JSON Version document.
API serialization and exported JSON can differ byte for byte from the
stored Registry JSON while representing the same captured graph. The reader
checks only the stored Registry JSON bytes against the manifest's
`registry.digest`.

### Offline Packages

A byte-preserving offline export MUST include the manifest and all objects
needed for the manifest's completeness classification. Captured bytes
MUST NOT be rewritten when a package moves to another location. Publication
readers MUST NOT fetch external objects during offline replay.

The byte bundle is a directory with `publication-package.json`.
Its schema-defined `context` supplies the open record. `objects` is an array
of entries with an exact Version `reference` and a bundle-relative `path`.
Each entry maps a stored document reference to its local bytes. The reader
uses [Reference Comparison](#reference-comparison) to look up references
without rewriting any reference inside the manifest.

Paths use `/` between nonempty segments of ASCII letters, digits, underscores,
and hyphens. The final segment has a base name and exactly one extension
separated by `.`, with the same alphabet for both parts. Absolute paths,
`.`/`..`, backslashes, and percent encodings are prohibited. Readers MUST
enforce resolved containment, including symbolic links, and apply byte and
traversal limits before reading.

The grammar does not guarantee that every host can represent each path.
The reader MUST report `unsupported_operation` for an otherwise valid path
that the host cannot represent. If distinct listed paths are ambiguous on
the host, such as case-only spellings that identify the same file, the
reader MUST report `invalid_package`. If a listed file at an otherwise
usable path is missing, the reader reports `unavailable`. The publisher can
choose new local filenames without changing the document references or bytes.

The `objects` array MUST cover the selected manifest, captured Registry
JSON, associated documents, and extensions needed for the manifest's
completeness classification. Parent manifests are not needed merely to read
the selected snapshot.

The [sample bundle](samples/publication-package.json) consists of
five files. It includes both HTTP and UA manifest examples over the same
Registry JSON and document bytes. The local map does not replace the
original references or provide either network binding.

```text
bundle/
  publication-package.json
  manifest.json
  opcua-manifest.json
  registry.json
  intro.txt
```

One entry in its `objects` array is:

```json
{
  "reference": {
    "registry": {
      "binding": "http",
      "endpoint": "https://publisher.example.test"
    },
    "version": "/sets/manual/documents/intro/versions/7"
  },
  "path": "intro.txt"
}
```

For `intro.txt`, a reader obtains the 36 local bytes and checks them against
the document's `content` descriptor in the manifest. Moving the bundle
preserves that check. If `intro.txt` is missing during an offline read,
the reader reports `unavailable` rather than reading from the referenced
Registry over the network.

The byte bundle provides direct offline publication access; it does not
define another Federation native Registry layout. A bundle can accompany a
directory mapping or OCI layout. Native readers need their own format
and verified equivalence with the manifest before reporting the same Snapshot
ID. This extension adds no OCI role or Git directory-mapping field.
A byte-bundle reader MUST NOT advertise unsupported native binding
conformance.

### Reference Comparison

The reader MUST compare Registry access contexts by `binding`, `endpoint`,
and validated `parameters`. A context alone does not include an entity XID.
An entity reference MUST also match the decoded XID of the expected kind:
an exact Version for a byte descriptor, or a Resource for a channel
reference. The reader splits the XID at literal `/` separators, decodes
each component once, and validates the resulting components under
[Core's XID rules](../../core/spec.md#xid-attribute). An encoded slash
does not create another path component.

- Object-member order has no significance.
- Omitted `parameters` equals an empty object.
- For Git, omitted `parameters.path` equals the
  [default `xregistry`](../bindings/git.md#advertisement). An empty string
  selects the repository root. The reader compares hexadecimal commit IDs
  in `parameters.revision` in lowercase.
- Different URI spellings of the same valid XID compare equal after the
  component decoding step.
- Group, Resource, and Version IDs compare case-sensitively under
  [Core's ID lookup rules](../../core/spec.md#singularid-id-attribute).
- Endpoint spelling and other parameter values remain explicit access
  context, not guessed aliases.

The reader MUST reject two `objects` entries with equivalent `reference`
values as `invalid_package`, even when their `path` values differ. A
reference in the open record or manifest can also occur in the object map.

### Binding Equivalence

Before using an alternate Registry API or package for the same publication, a
reader MUST verify an explicit access mapping to the same unchanged
manifest. The mapping MUST establish that the alternate binding preserves
the model, metadata, and associations from exact Version references to
document bytes fixed by the manifest. Neither an equal Registry ID nor an
unchecked assertion of equivalence establishes the mapping. Two
bindings reporting equal `registryuri` values assert access to the
same logical Registry, not the state fixed by this manifest. Binding-specific
Git commits, OCI digests, and Snapshot IDs remain distinct. A binding without
such a checked mapping MUST NOT claim that Snapshot ID.

Binding access fields inside a manifest contribute to its exact-byte identity.
Changing HTTP references to UA references creates another manifest and
Snapshot ID, even if the captured graph and document bytes agree. An access
mapping does not rewrite the manifest or its recorded Version references.
This extension defines neither an alternate-endpoint discovery protocol nor
a common wire format for equivalence evidence. Readers MUST NOT silently
substitute bindings.

### Federated Sources

A Federation resolver MAY discover publication roots through existing
HTTP advertisements. A source MAY serve checked packages through other
bindings. The bindings' format and version rules apply without a new
advertisement parameter. A publication reader need not implement a native
package binding to use the manifest and Registry descriptors directly.

To claim reproducible composition of a view from several sources, the
publisher MUST capture each immutable source context, the interpreted view
model and the exact composition policy. The manifest MUST include a descriptor
in `extensions` under `urn:xregistry:publication:composition:1`. The
composition descriptor identifies an exact UTF-8 JSON Version document
with the following fields under `composition` in the
[Publication schema](schemas/publication.json):

| Field | Value |
| --- | --- |
| `format` | `xregistry-publication-composition/1`. |
| `sources` | Nonempty array of entries with `registry`, the selected Registry access context, and `snapshot`, the exact selected manifest descriptor. The access context need not be the Registry that stores the manifest. |
| `policy` | Descriptor for the exact composition policy, including mappings and precedence. |
| `model` | Descriptor for the interpreted view model, including or pinning any model includes needed for interpretation. |

The composition record is authoritative. The recorded policy identifies its
inputs in `sources` and defines their precedence; array order does not
imply precedence. The component creating the open record MUST NOT include
`sources` unless the manifest has this composition extension. If the open
record repeats `sources`, the entries MUST match
those in the checked composition record in the same order. Registry access
contexts and snapshot references MUST match under
[Reference Comparison](#reference-comparison). Snapshot sizes and digests
MUST match exactly.

Before reconstructing, the reader MUST verify the manifest and the
composition record's bytes against their descriptors. It MUST use the
checked composition record as its source list and reject a mismatch in
repeated `sources` with `inconsistent_snapshot`. It MUST verify the
policy and model bytes and verify each selected source snapshot before using
it. The reader MUST support the recorded policy and model semantics; this
extension does not define a common policy language. An open record listing
source pins does not by itself establish reproducible composition.

A materialized producer-resolved snapshot can instead be read through its
own complete Registry descriptor. For such a snapshot, the publisher MUST NOT
list the composition extension in `requiredExtensions`. A reader using
only the materialized view need not interpret the composition record or
use a repeated `sources` list.

Independently pinned sources do not establish one simultaneous capture.
Federation precedence selects whole Resources, not compatible Versions or
substitute channel heads. The resolver MUST preserve source failures under
[Federation's selection rules](../federation/spec.md#discovery-and-binding-selection).
Publication writes are outside Federation.

## Domain Closure and Compatibility

Generic completeness covers declared xRegistry content. It does not cover
arbitrary links embedded in that content. A domain profile MAY define closure
extensions that bind source Version and reference locations to exact target
revisions. It MUST identify the recognized reference kinds, source bases,
target identities, mandatory validation, and handling of cycles and external
dependencies. The profile also defines whether and how its checked closure
can support reconstruction. Exact bindings alone do not establish an
equivalent resolved document.

For a profile that defines a closure extension, the publisher MUST identify
the entry documents for the closure. The publisher MUST determine
references from those documents and their transitive dependencies; the list of
bindings alone is not evidence that the closure is complete. Each reference
occurrence that the profile defines as external in that closure MUST have
exactly one binding to an exact target Version. A binding MUST identify its
source Version and reference location using the profile's defined rules.

Each entry, source Version, and target Version MUST be represented in the
captured Registry view and have a document association in the manifest.
Bindings MUST be unique under the profile's binding key, MUST match the
source bytes, and MUST cover the complete reachable closure from the entries.
A reader MUST reject missing, duplicate, inconsistent, or unreachable
bindings and MUST NOT replace a bound target with a live or newer Version.
The profile MUST define how a reader determines that a target satisfies
the reference and the caller's acceptance requirements.

Each binding's target MUST identify one exact Version XID in the captured
Registry view. The captured Registry model determines that Version's Resource
kind; a reader MUST NOT infer the kind from the XID text or the binding's
operator alone. The domain profile MUST define how the source occurrence's
identity and expected kind match the target. If a reader cannot establish
that match from the captured content and the profile's rules, it MUST reject
the binding rather than resolve the reference against a live Registry.

Readers requesting such a profile MUST reject absent or unsupported closure
data. Exact selection and compatibility validation are separate operations.
A snapshot fixes what to evaluate. It does not waive a domain constraint,
such as an authored minimum compatible revision, or the caller's acceptance
policy. A Resource's Core
[`compatibility`](../../core/spec.md#compatibility-attribute) value is a
claim, not evidence that the domain checks succeeded.

One document revision MAY appear in several snapshots and channels. A channel
name such as `stable` or `preview` does not establish a compatibility class.
When the selected channel head is incompatible with a constrained request,
the reader MUST reject the request under the selected profile's acceptance
rules and MUST NOT search older snapshots. Raw exact retrieval is distinct
from validated consumption.

For example, in
[WoT snapshot composition](../models/wot/spec.md#542-resolver-algorithm),
the WoT Consumer reports `unsatisfied` for a bound revision below the
applicable floor, `closure-incomplete` for missing closure coverage and
`composition-cycle` for a composition that would recurse without termination.
The [WoT errors](../models/wot/spec.md#543-errors) and
[closure rules](../models/wot/spec.md#544-publication-closure) govern those
outcomes. They do not replace more specific retrieval failures.

## Workflows and Lifecycle

- **Automated conversion.** The publisher reuses unchanged Versions, stores
  changed Versions, captures the complete set and submits one conditional
  update to `head`. A failure before that update leaves `head` unchanged.
- **Server capture.** The server records source revision and provenance and
  reports a live observation if it lacks consistent capture. A manifest
  alone does not prove simultaneous source reads.
- **Individual edit.** The publisher derives S13 from S12 with one changed
  document and retained exact dependencies. Unchanged Versions are reused.
- **Fork.** The publisher creates another channel pointing to S12 without
  creating snapshots or document revisions.
- **Promotion.** The publisher submits a conditional update to `stable`
  selecting the reviewed snapshot. If the supplied epoch is stale, the
  adapter rejects the update with `mismatched_epoch` and leaves `head`
  and the channel Meta's `epoch` unchanged.
- **Reconciliation.** The publisher produces another complete snapshot
  after explicit conflict resolution. This extension defines no automatic
  JSON merge.
- **Rollback.** The publisher submits a conditional update selecting S12.
  On success, the adapter advances the channel Meta's `epoch`. Existing
  operations keep their selected snapshot identities.
- **Replay.** The reader opens an exact manifest descriptor without
  consulting a channel. If content is missing or corrupt, the reader
  reports the applicable retrieval or integrity failure without reopening
  the channel or selecting another snapshot.
- **Export and offline use.** The export retains the checked manifest,
  Registry graph and necessary bytes. Without domain closure, it cannot
  satisfy the requested profile.

The adapter MUST protect the bytes reachable from current channel heads and
retained snapshots against overwrite and ordinary deletion. Snapshot
metadata and manifest bytes MUST NOT be overwritten under their existing
identity. Domain revisions used by a retained snapshot MUST be captured
immutably or served from retained checked bytes. A Core Version ID alone
does not ensure immutable content.

A pin fixes the snapshot's identity, not its lifetime. It grants no
retention lease, including to a read already in progress. If the bytes a
read needs are no longer available because normal retention ended or
because of an emergency revocation, the reader MUST report the applicable
access or retrieval failure for the selected snapshot. The reader MUST NOT
follow a newer channel head or substitute another snapshot.

Access authorization and retention are deployment policy. Integrity does not
grant access or authenticate a publisher. Readers MUST apply
[Federation's destination, credential, traversal and byte-limit policies](../federation/spec.md#security-considerations).
Model or schema validation alone cannot authorize publication.
