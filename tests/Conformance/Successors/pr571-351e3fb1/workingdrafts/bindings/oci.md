# xRegistry OCI Binding - Working Draft

<!-- words: OCI DAG DAGs artifactType mediaType schemaVersion -->
<!-- words: modelresolved formatversion hasdocument ximportresources -->
<!-- words: offline-complete bytewise config configs shards sharding -->
<!-- words: unsharded referrers sha256 xref xid xids jsonschema -->
<!-- words: compatibilityvalidated docx federationerror federationprofiles fileid formatvalidated imagelayoutversion namespace opencontainers py readme reparse reserialized standalone symlink -->
<!-- words: resolvedmodelsource registryuri -->
<!-- words: registryconfig registrymetadata sequencediagram versionconfig -->
<!-- words: dockerfile emptygroups prebuilt tarball workflow workflows -->

## Abstract

This working draft defines version 1 of an Open Container Initiative (OCI)
snapshot format and a native, read-only Federation binding for xRegistry.
It supplements
[Core](../../core/spec.md), the [model language](../../core/model.md) and
the [shared federation contract](../federation/spec.md). The format is an
unreleased proposal, not a released Core feature or a container image format.

One OCI image index identifies the selected complete Registry snapshot.
Nested standard image indexes describe its Registry, Group, Resource and
collection containment. Image manifests reference portable metadata configs
and independently addressable Version document blobs. Ordinary OCI
descriptor edges reach all REQUIRED content. A descriptor names a child
object by its media type, digest, and byte length.

## Table of Contents

- [1. Scope and Notation](#1-scope-and-notation)
  - [1.1. Motivation and Example](#11-motivation-and-example)
- [2. Advertisement and Root Selection](#2-advertisement-and-root-selection)
- [3. Media Types and Descriptor Rules](#3-media-types-and-descriptor-rules)
- [4. Containment and Range Shards](#4-containment-and-range-shards)
- [5. Metadata and Documents](#5-metadata-and-documents)
- [6. Native Read Operations](#6-native-read-operations)
  - [Example: Retrieve One Version](#example-retrieve-one-version)
- [7. Production and Publication](#7-production-and-publication)
- [8. Errors and Security](#8-errors-and-security)
- [9. References](#9-references)

## 1. Scope and Notation

The key words "MUST", "MUST NOT", "REQUIRED", "SHALL", "SHALL NOT", "SHOULD",
"SHOULD NOT", "RECOMMENDED", "MAY", and "OPTIONAL" in this document are to be
interpreted as described in [RFC 2119][rfc2119].

Core and Model refer to the repository revision of this draft. The Core
wire version is `1.0-rc4`.

This profile uses OCI Image Specification **v1.1.1** and Distribution
Specification **v1.1.1**. The [OCI Image Index clause][oci-index-properties]
states that implementations SHOULD support nested indexes. Within this
profile, producers, native resolvers and compatible artifact copiers MUST
support them. This requirement does not imply support for the format in
every OCI client or container runtime.

An OCI registry service stores artifacts; it is not the xRegistry Registry
entity. One OCI repository can hold many snapshots, including snapshots
from different Registries. An xRegistry `versionid`, an OCI tag, a Version
manifest digest, and the snapshot root digest identify different things.
They are not interchangeable, and an XID alone does not identify an entity
across Registries.

Consuming a [package](../federation/spec.md#notations-and-terminology)
is read-only. Constructing and publishing a package are
separate operations. This binding does not define write-through,
replication, synchronization, delta replay, arbitrary domain-document
dependency discovery or conflict resolution. An xRegistry HTTP facade is
OPTIONAL and MUST separately conform to [the HTTP binding](../../core/http.md).

A declaration of support for this profile MUST identify all applicable
roles: producer, native resolver or compatible artifact copier.

### 1.1. Motivation and Example

OCI artifact stores distribute immutable, content-addressed data. This
binding represents a Registry as an ordinary OCI descriptor graph. A
producer can copy and distribute its metadata and documents together.
A consumer follows that graph to retrieve one Version without downloading
every payload.

For example, `oci://registry.example.org/team/catalog` with
`reference: "release-1"` selects a Registry snapshot. The resolver looks up
that tag once, pins the root digest and walks the typed path for
`/dirs/main/files/sample/versions/v1`. Metadata comes from the Version
manifest's config. The document bytes come from its separate layer.

A consumer can read the OCI snapshot directly, or a federating API server
can read it as a source for its consumer-facing API. Both arrangements
follow the [shared hosting models](../federation/spec.md#design-hosting-models).
The repository locates the snapshot without defining the Registry's XID
namespace. A pinned read is unaffected by new publications.

The following figure separates the index hierarchy from metadata configs
and document blobs. The hierarchy box includes the Group, Resource,
collection-directory and range-shard indexes described in Section 4, along
with their metadata manifests.

```mermaid
flowchart TD
    Root["Registry snapshot root (OCI index)"]
    RegistryMetadata["Registry metadata manifest"]
    RegistryConfig["Config blob: Registry metadata and model"]
    Hierarchy["Index hierarchy: Groups, Resources and Versions"]
    Version["Selected Version manifest"]
    VersionConfig["Config blob: Version metadata"]
    Document["Layer blob: exact document bytes"]
    Root --> RegistryMetadata
    RegistryMetadata --> RegistryConfig
    Root --> Hierarchy
    Hierarchy --> Version
    Version --> VersionConfig
    Version --> Document
```

Figure 1 (informative): the snapshot's descriptor edges connect metadata
and document bytes. The layer is not a nested container image.

## 2. Advertisement and Root Selection

This `federationprofiles` entry selects the `release-1` tag in the
`team/catalog` repository:

```json
{
  "binding": "oci",
  "endpoint": "oci://registry.example.org/team/catalog",
  "priority": 10,
  "parameters": {
    "reference": "release-1"
  }
}
```

The advertisement's `endpoint` MUST have the form `oci://host/repository`,
with an OPTIONAL port on the host. This is an advertisement locator, not
an HTTP API URL.
The repository name MUST be nonempty and obey the repository grammar in
[Distribution Pulling manifests][oci-pull-manifest]. The endpoint MUST NOT
contain credentials, a tag, an `@digest`, a query or a fragment.

This version recognizes one `parameters` member, `reference`. It is
REQUIRED and MUST be a tag under
[Distribution Pulling manifests][oci-pull-manifest] or a digest in this
profile's `sha256:` form with exactly 64 lowercase hexadecimal digits.

Under [Registry advertisement selection][selection], the resolver
validates common fields before filtering. After ranking and
selection, it checks the selected advertisement's
[parameters](../models/registry/spec.md#514-parameters) before accessing
the endpoint. It MUST report `unsupported_operation` for an unknown
parameter name before checking `reference`. Otherwise it reports
`invalid_package` for a missing or malformed `reference`. It MUST NOT
remove a parameter and retry or switch advertisements in the same operation.

The resolver applies the [advertisement schema](schemas/oci-profile.schema.json)
to the selected advertisement. It also checks the URI authority and applies
the caller's access policy.

### 2.1. Distribution selection

The example locator maps to the HTTPS Distribution repository
`https://registry.example.org/v2/team/catalog`. The following rules use
Distribution API paths; Section 2.2 defines selection from a local OCI
layout.

The resolver MUST request the selected reference with a
[Distribution manifest GET][oci-pull-manifest] at
`/v2/<repository>/manifests/<reference>` using the `Accept` rules in
[Section 6](#6-native-read-operations). The returned object MUST be a
Registry index as defined in Section 4, not a flat inventory, Version manifest,
layout index, or collection index.

The resolver MUST compute SHA-256 over the exact returned bytes. If the
reference is a digest, the resolver MUST compare the computed digest with
the requested digest and report `integrity_error` for a mismatch. It MUST
retain the verified root digest as the snapshot pin before traversing any
child, including when it selected the root by tag.

The resolver MUST use descriptor digests for subsequent reads of the
pinned snapshot's objects. It MUST NOT resolve the tag again or try a
newer root when a descendant is missing. Separately authorized retrieval
of an external document follows [§5.3](#53-version-documents-and-placeholders).

[Distribution v1.1.1][oci-pull-manifest] permits a client to ignore
`Docker-Content-Digest` but requires verification when the client uses it.
For a root GET in this profile, the resolver MUST verify a supplied SHA-256
header against the returned bytes and independently verify a header using
another supported algorithm. It reports `integrity_error` for a mismatch.
The header is OPTIONAL and does not replace the computed SHA-256 pin.

### 2.2. Image layout selection

A local layout uses the [OCI Image Layout][oci-layout] entry point and
[blob paths][oci-layout-blobs]: `oci-layout`, `index.json` and
`blobs/sha256/<hex>`. `imageLayoutVersion` MUST be `1.0.0`.
The layout's `index.json` provides an entry point rather than the Registry
snapshot itself. It MAY list several roots and unrelated OCI artifacts.
Every index, including this entry point, MUST satisfy the bounds in
Section 4. The entry point need not list every blob stored in the layout.

To advertise a snapshot root for tag or unqualified selection, a layout
entry descriptor MUST use the standard index media type and
`artifactType: application/vnd.xregistry.registry.v1+json`. Its OPTIONAL
`org.opencontainers.image.ref.name` annotation supplies its tag. This
annotation MUST NOT be used as Version identity or on internal edges.
Profile-specific edge annotations are not REQUIRED on layout entries.

For tag selection, the resolver considers only entries with that tag,
the standard index media type, and the Registry `artifactType` specified
above. It reports `not_found` if none match and `ambiguous` if more than
one matches, even if the entries name the same digest. The resolver MUST
select the sole eligible entry and MUST NOT try another entry if that
entry fails byte verification or Registry index kind checks. A digest can
select a stored Registry index directly, including one not advertised in
`index.json`.

For unqualified selection, if supported, the resolver MUST select the sole
distinct eligible Registry root digest. It reports `not_found` for zero
eligible digests and `ambiguous` for more than one. If eligible descriptors
for the same digest disagree on size, it reports `invalid_package`.
Advertisements always have an explicit reference.

If a selected layout descriptor points to a missing root blob, the resolver
MUST report `invalid_package` without trying another entry. For a direct
digest not listed in `index.json`, it reports `not_found` if the blob does
not exist. If it cannot determine whether the blob exists, it reports
`unavailable` unless a more specific error applies.

After selection, the resolver MUST verify the root's bytes and Registry
index kind and retain its digest. This check is not a full closure audit.
The resolver MUST NOT merge different roots. Extra blobs and other roots
are outside the selected root's closure. These rules also govern the File
binding's `layout: oci-layout` mode.

## 3. Media Types and Descriptor Rules

The following identifiers are proposed by this unreleased draft. Their
use here does not claim IANA registration.

The [graph schema](schemas/oci-graph.schema.json) supplements the
[standard OCI schemas][oci-schemas]. Both sets apply. JSON Schema alone
does not validate exact encoded sizes, digests, sorted non-overlapping
ranges, model semantics or graph completeness.

| Object | `mediaType` | `artifactType` |
| --- | --- | --- |
| Registry index | `application/vnd.oci.image.index.v1+json` | `application/vnd.xregistry.registry.v1+json` |
| Group index | Same standard index type | `application/vnd.xregistry.group.v1+json` |
| Resource index | Same standard index type | `application/vnd.xregistry.resource.v1+json` |
| Collection directory index | Same standard index type | `application/vnd.xregistry.collections.v1+json` |
| Collection index | Same standard index type | `application/vnd.xregistry.collection.v1+json` |
| Metadata manifest | `application/vnd.oci.image.manifest.v1+json` | `application/vnd.xregistry.metadata.v1+json` |
| Version manifest | Same standard manifest type | `application/vnd.xregistry.version.v1+json` |
| Entity config blob | `application/vnd.xregistry.entity.v1+json` | Not applicable |
| Opaque document blob | `application/vnd.xregistry.document.v1` | Not applicable |
| Unused layer placeholder | `application/vnd.oci.empty.v1+json` | Not applicable |

All indexes and manifests in the selected Registry graph MUST set
`schemaVersion: 2`, the indicated
`mediaType`, and the indicated `artifactType`. Their annotations MUST
include `io.xregistry.oci.version: "1"`, `io.xregistry.oci.kind`, and
`io.xregistry.oci.xid`. The kind is `registry`, `group`, `resource`,
`collections`, `collection`, `meta`, or `version`, as appropriate.
Metadata manifests use the kind of the entity they describe.

Every internal descriptor MUST contain `mediaType`, `digest`, `size`,
and string-valued annotations `io.xregistry.oci.role` and
`io.xregistry.oci.xid`. The XID is the target entity or collection path.
For collection directories it is the owning entity's XID. A shard
retains its routing index's XID. A config, document, or empty layer
descriptor retains its owning entity's XID.

Internal descriptors MUST use SHA-256 and the exact byte length, including
JSON whitespace and any final newline. They MUST NOT use `urls`, `data`,
or `platform`. Blobs MUST be available in the same repository or layout,
even for tiny placeholders. The resolver MUST verify both size and digest
before interpreting content. It reports `integrity_error` for a mismatch.

An internal descriptor's `artifactType` is OPTIONAL for index and
image-manifest targets. For an image-manifest target, a supplied value MUST
match the manifest's `config.mediaType` under
[OCI descriptor properties][oci-descriptor-properties]. Here that value is
`application/vnd.xregistry.entity.v1+json`, not the manifest's own
`artifactType` in the table above. For an index target, a supplied value
MUST match the index's `artifactType` in this profile. Internal blob
descriptors omit `artifactType`. The resolver
reports `invalid_package` for a mismatch. Section 2.2 defines when a layout
entry needs `artifactType` for selection.

Descriptor roles have these exact meanings:

| Role | Edge and target |
| --- | --- |
| `metadata` | Entity index to its metadata manifest |
| `meta` | Resource index to its Meta metadata manifest |
| `collections` | Entity index to its collection directory |
| `collection` | Directory leaf to one collection index |
| `entity` | Collection leaf to Group/Resource index or Version manifest |
| `shard` | Routing branch to a range shard of the same routing kind |
| `config` | Manifest to the portable entity config |
| `document` | Version manifest to the exact domain-document bytes |
| `empty` | Manifest to the unused-layer placeholder |

`root` MAY annotate a layout entry, but is not an internal containment
role. Producers MUST use a descriptor role, media type, and XID that
agree with the target and its kind. The resolver MUST report
`invalid_package` for an unknown internal role or a supported target
that disagrees with the descriptor or containment role. See
[Errors and Security](#8-errors-and-security) for unsupported artifact
kinds and format versions.

Under the [OCI annotation rules][oci-annotation-rules], OCI processing
ignores unknown annotation keys. During xRegistry version-1 graph
validation, the resolver MUST report `invalid_package` for an unrecognized
key in `io.xregistry.oci.`. The defined suffixes are `version`, `kind`,
`xid`, `role`, `mode`, `lower` and `upper`. The resolver does not reject
unknown keys outside that namespace.

Other OCI annotations MAY be included but MUST NOT carry REQUIRED
containment, model, labels, or other authoritative entity metadata. Configs
store the full metadata; stringified JSON annotation values do not replace
them. Annotation keys and string values also follow OCI's annotation rules.

OCI's [`subject` descriptor][oci-manifest-properties] associates an artifact
with another object. It does not express a containment edge. Producers
MUST NOT use `subject` in the REQUIRED snapshot graph. OPTIONAL
provenance and signatures can be separate artifacts associated with the
root through `subject` and referrers. They are not prerequisites for
enumerating or reading the snapshot and are not automatically copied
with ordinary containment.

## 4. Containment and Range Shards

The following structure shows one path to an embedded Version document.
The surrounding rules also cover empty collections, aliases that store no
Version subtree, and manifests with a placeholder instead of document bytes.

```text
Registry index
  metadata -> Registry metadata manifest -> config
  collections -> directory index [possibly range-sharded]
    collection -> Group collection index [possibly range-sharded]
      entity -> Group index
        metadata -> Group metadata manifest -> config
        collections -> directory index [possibly range-sharded]
          collection -> Resource collection index [possibly range-sharded]
            entity -> Resource index
              metadata -> Resource metadata manifest -> config
              meta -> Meta metadata manifest -> config
              collections -> directory index
                collection -> versions index [possibly range-sharded]
                  entity -> Version manifest
                    config -> Version metadata config
                    document -> exact bytes
```

Each arrow represents a standard OCI `manifests[]`, `config` or `layers[]`
descriptor edge. Storing a digest in a custom JSON field does not create
such an edge. A manifest MUST NOT hide child manifests inside its data
layers.

A Registry or Group index MUST contain, in order, exactly one `metadata`
descriptor and one `collections` descriptor. A Resource index MUST
contain, in order, `metadata`, `meta`, and `collections`. Thus entity
indexes remain constant-sized even when the model defines many child
collection types. Configs store all metadata for these entities.

A directory has kind `collections`. Its leaf entries use role
`collection` and are keyed by full collection paths. Registry directories
contain exactly the Group collections in the model. Group directories
contain exactly the Resource collections in the resolved model, including
imports and empty collections.

A normal Resource directory contains exactly its `versions` collection.
An `xref` Resource has an empty directory because its target's Versions
are not stored again under the source identity.

A collection has kind `collection`. Its leaf entries use role `entity`.
All are immediate children of that collection's typed path. For example,
`/dirs/main/files` contains Resource indexes, while
`/dirs/main/files/report/versions` contains Version manifests. There MUST
be exactly one entry per entity. Paths retain type names as well as IDs.
Neither ID-only keys nor case-folded keys are sufficient.

### 4.1. Bounds and ordering

Every index MUST contain at most 256 `manifests` descriptors and occupy
at most 1,048,576 bytes in its exact encoded JSON representation. Both
limits apply independently to routing indexes and the layout entry-point
index. The descriptor count includes metadata and control descriptors
and entity entries. The byte limit applies to the exact UTF-8 representation
used for the digest, including whitespace, annotations and any final newline.
A character count or reserialized estimate cannot replace that measurement.

A producer MUST split a routing index before exceeding either limit.
It MAY also shard smaller indexes. If an individual entry or fixed entity
index cannot fit, the producer reports `limit_exceeded`. It MUST NOT
omit data to fit. The 256-descriptor limit does not cap collection size.
Additional routing levels support arbitrarily large finite collections.
A resolver MAY impose separately reported depth, total-byte or object-count
policy limits.

Routing keys are complete Core XIDs or collection paths in the canonical
encoding below. Once encoded, the resolver compares them case-sensitively and
lexicographically over UTF-8 bytes, without further decoding, Unicode
normalization, or locale collation. [Core's ID grammar][core-id] makes
these keys ASCII. Consequently, `A` precedes `a` and `v10` precedes `v2`.
Labels do not determine routing keys.

Before this byte comparison, the serialized keys MUST use the following
canonical URI-component encoding. To derive the routing key, the resolver
MUST validate percent escapes and decode each component exactly once as
strict UTF-8, then validate the decoded Core type, identifier and hierarchy.

The canonical encoding uses literal ASCII unreserved characters and
percent-encodes every other allowed component character using uppercase
hexadecimal. Under the current Core ID grammar, `:` is therefore `%3A` and
`@` is `%40`. Type names and the fixed `meta` and `versions` components are
emitted literally. Case-sensitive entity identity MUST be preserved. No
case folding, a second decoding pass, or Unicode normalization is permitted.

This encoding is REQUIRED for every `io.xregistry.oci.xid` on an internal
descriptor, index or manifest, and every finite `lower` or `upper` boundary.
The resolver MUST report `invalid_package` for a consumed noncanonical
annotation. It MUST NOT probe alternative serialized spellings or rewrite
the verified object.

The resolver MUST validate and canonicalize the caller's XID once before
routing and retain the requested identity separately from the selected
config's serialization. Selectors with the same decoded XID components
then follow the same one-interval-per-level lookup.

The config's `entity.xid` and a Meta config's `entity.xref` MAY use other
valid spellings of their respective decoded XIDs. This comparison is
specific to this profile. [RFC 3986 §2.2][uri-reserved] does not equate
reserved characters such as `:` and `@` with their percent-encoded forms.
The resolver MUST check that the config's
`entity.xid` and the descriptor's `io.xregistry.oci.xid` have the same
case-sensitive components after decoding. The resolver uses the canonical
descriptor spelling for routing. A Meta's `xref` identifies the target
Resource, not the Meta's own descriptor. The resolver MUST preserve the
original config bytes that determine its digest.

JSON map keys and document-local pointers use decoded IDs. Producers MUST
reject duplicate decoded sibling identities, including Core's case-insensitive
sibling collisions. Domain URLs, document base/origin and domain-document
bytes are not subject to this routing-key encoding.

A layout containing noncanonical graph annotations requires explicit migration
or regeneration, with new digests propagated to its root. A producer MUST NOT
relabel it as conforming. The original layout can be retained as migration
evidence. The encoding does not prescribe a canonical JSON serialization or a
unique placement of shard boundaries.

For example, the following routing comparison is independent of JSON
serialization:

| Input or stored value | Result |
| --- | --- |
| Caller selects `/dirs/main/files/a:b` | Route with canonical key `/dirs/main/files/a%3Ab`. |
| A consumed `io.xregistry.oci.xid` contains `/dirs/main/files/a:b` | `invalid_package`, not an in-place rewrite of the hashed object. |
| Config `entity.xid` is `/dirs/main/files/a:b` | The spellings identify the same decoded XID components under this profile. The resolver routes by `/dirs/main/files/a%3Ab` and preserves the config bytes. |

### 4.2. Exact range representation

Every directory, collection and shard MUST carry these annotations:

| Annotation | Meaning |
| --- | --- |
| `io.xregistry.oci.mode` | `leaf` or `branch` |
| `io.xregistry.oci.lower` | Inclusive lower key. `""` means negative infinity |
| `io.xregistry.oci.upper` | Exclusive upper key. `""` means positive infinity |

The top directory or collection has range `["", "")`, meaning the whole
key space in this notation, not an empty interval. Other nonempty bounds
MUST themselves be valid keys in the routing scope. A finite lower bound
MUST be strictly less than a finite upper bound.

A **leaf** has only the appropriate `collection` or `entity` descriptors,
strictly sorted by XID. Each key MUST be at least the lower bound and
strictly below the upper bound. Duplicates are invalid even when their
descriptors are identical. An empty collection or directory MUST be an
unsharded leaf with zero descriptors and the whole-space range.

A **branch** has at least two `shard` descriptors. Every shard descriptor
MUST have `lower` and `upper` annotations equal to those on its target
index. Target kind and XID MUST equal the parent's.

The first lower bound MUST equal the parent's lower bound. The last upper bound
MUST equal the parent's upper bound. Every intervening upper bound MUST equal
the next lower bound, and MUST be finite. The descriptors MUST be ordered
by these bounds.

All shards MUST contain at least one eventual entry.
Branch and leaf entry roles MUST NOT be mixed.

For example, these two adjacent intervals route key `/dirs/m` to the
second shard. The intervals below omit the `io.xregistry.oci.` prefix from
annotation keys:

```json
[
  {"lower": "", "upper": "/dirs/m"},
  {"lower": "/dirs/m", "upper": ""}
]
```

A boundary MAY fall between existing entity IDs. Gaps in the set of entity IDs
are ordinary. Gaps or overlaps in routing intervals are invalid. A producer
can choose each split boundary as the first key in the right-hand shard.
Split choice is not globally canonical.

The resolver follows exactly one containing interval at each level and
selects the exact key in a leaf. It reports `not_found` for an absent
requested member. It MUST report `invalid_package` if the model,
containment graph or a default reference requires the missing entry.
Examples include an omitted modeled collection, even an empty one, and a
missing Version named by its Resource's Meta `defaultversionid`. The
resolver also reports `invalid_package` for missing shards, conflicting
bounds, duplicate keys or overlapping entries.

A full validator MUST verify the complete partition and closure, rather than
only one successful lookup path. A selective resolver validates the path it
consumes and cannot establish that unvisited shards are well formed or
that their objects exist and are consistent. Reporting conformance or absence
across all serialized representations requires full validation. A selective
`not_found` result covers only the canonical routed lookup.

## 5. Metadata and Documents

### 5.1. Portable entity configs

Each metadata or Version manifest has one config conforming to
[the record schema](schemas/oci-record.schema.json). This is a portable
decomposition of Core metadata, not an independent Core API response.
For example, this Resource config identifies file `report` in Group `main`:

```json
{
  "formatversion": 1,
  "kind": "resource",
  "entity": {
    "fileid": "report",
    "xid": "/dirs/main/files/report"
  }
}
```

The `kind` MUST agree with the containing manifest and structural path.
`entity` MUST preserve Core attributes and model-defined extensions,
including nested extension values, timestamps, epochs, label maps, IDs,
Version ancestry and explicitly selected defaults.

The following storage decomposition is REQUIRED:

- Each config's `entity` contains `xid` and the applicable ID:
  `registryid` for a Registry, the modeled `<GROUP>id` for a Group and
  `<RESOURCE>id` for a Resource, Meta or Version. A Version's `entity`
  also contains `versionid`, `ancestorid` and `isdefault`. The `entity`
  objects for Registries, Groups and Versions include `epoch`, `createdat`
  and `modifiedat`.
- An ordinary Meta config's `entity` contains `epoch`, `createdat`,
  `modifiedat`, `readonly`, `defaultversionid` and `defaultversionsticky`.
  Its `defaultversionid` identifies an existing Version of the owning
  Resource. Each Version's `isdefault` agrees with that selection.
- A Resource record contains its own ID and XID, not a duplicate of the
  default Version attributes. Its Meta and Versions are separate leaves.
- Computed `self`, `shortself`, `metaurl`, `defaultversionurl`, and
  collection `url`/`count` fields are absent from records. Nested Core
  collections and `meta` are absent, since their containment is expressed
  by descriptors. These rules do not delete similarly named properties
  inside extension objects.
- Stored configs omit `formatvalidated` and `compatibilityvalidated`.
  [Section 5.5](#55-core-document-view-results-and-local-references) defines
  the returned metadata separately. For Resource types with
  `hasdocument: true`, domain documents are detached. The producer
  MUST NOT duplicate their bytes in `entity.<RESOURCE>` or
  `entity.<RESOURCE>base64`.

  For Resource types with `hasdocument: false`, model-admitted attributes
  with these spellings, or
  `<RESOURCE>url`, are ordinary metadata. Resolvers MUST preserve and
  validate them according to their model definitions. Resolvers MUST NOT drop
  them or interpret them as document content or locators.

The config schema defines storage constraints alongside the Core model.
It does not define a separate, hand-maintained full Resource schema.
The producer and resolver also check the attributes Core requires,
model-specific singular names, model constraints and consistency with
descriptors. JSON Schema alone does not establish them.

### 5.2. Model preservation

The Registry config MUST also contain `snapshot` with value
`linked` or `offline-complete`, and `modelresolved`. The config's `entity`
object MUST include `specversion`, `registryid`, `model`, `modelsource`
and `capabilities`.

`entity.capabilities` MUST describe access to this read-only snapshot.
The producer MUST NOT advertise the source server's write operations or
unsupported HTTP flags as native OCI features. Other Registry metadata
preserves the captured identity and state. Capability mapping does not
change entity XIDs.

The Registry config's `entity.capabilities` uses the shared
[resolution-owner rules](../federation/spec.md#signaling-who-performs-resolution).
A combined view declares `federation.resolution: "producer"` so consumers
read it directly instead of repeating catalog resolution. Consumers default
to `consumer` resolution only when the enabled capabilities omit
`federation`. The shared rules govern malformed or unsupported values for a
present capability. Resolution ownership describes the supplied view,
independently of the root digest and linked/offline-complete class.

`entity.model` contains the full resolved Core model, including Core
attributes. `entity.modelsource` preserves the original model-source value.
The separate `modelresolved` value captures the source after
[Core `$include`/`$includes` processing](../../core/model.md#includes-in-the-xregistry-model-data)
but **before** expansion of `ximportresources` or addition of implicit Core
aspects. This value uses the existing Core model-source language and MUST
retain Resource type-sharing provenance.

`modelresolved` MUST NOT contain unresolved include directives. The full
model MUST reflect the same resolved definitions and imports. A consumer
can therefore interpret the snapshot without fetching a mutable remote
model, while the original source remains available for inspection.

Under Model's include rules the server evaluates includes when updating
the Registry model. For this profile the producer MUST use the expansion
that established the captured model. It MUST preserve the original directives in
`entity.modelsource` and MUST NOT re-fetch mutable includes to reconstruct
that expansion. If the producer cannot recover the expansion, it MUST NOT
claim a conforming capture. An original include URI is provenance, not a
consumption-time instruction.

Two independently defined Resource types are not equivalent merely because
their expanded schemas are structurally equal. The resolver uses the retained
[`ximportresources` graph](../../core/model.md#reuse-of-resource-definitions)
when checking Core `xref` type identity.

### 5.3. Version documents and placeholders

A Version config MUST have a `document` object containing `mode`:

| Mode | Meaning and Version manifest layer |
| --- | --- |
| `embedded` | One `document` layer with exact bytes, possibly zero bytes |
| `external` | One `empty` layer. `entity.<RESOURCE>url` names uncaptured content; `document` preserves known base and integrity information |
| `metadata-only` | One `empty` layer. Resource model has `hasdocument: false` |

For `external`, `entity.<RESOURCE>url` MUST be an absolute, credential-free
locator for the uncaptured document. The producer MUST resolve a relative
source locator against its original retrieval base, not an OCI repository,
XID or config blob path.

Under [Federation's snapshot rules][snapshots],
the producer MUST preserve known reference bases and content integrity
descriptors. For `external`, `document.base` records the known absolute
base for references inside the document, not its retrieval locator.
The OPTIONAL pair `document.size` and `document.digest` records the
nonnegative byte count and `sha256:` digest (64 lowercase hexadecimal
digits) of the external bytes. Omission means the information was
unavailable. An omitted pair does not indicate a zero-byte document.
When retrieving external bytes with this pair, the resolver MUST verify
both values and report `integrity_error` for a mismatch.

A captured copy of an externally stored document uses `embedded`. Its
original locator MAY be retained as `document.origin`.

Embedded content MAY also retain an absolute `document.base` for resolving
relative references inside the domain document. A resolver MUST preserve
this base when returning the bytes. It MUST NOT substitute the OCI
repository or config path.

Both `document.base` and `document.origin`, when present, MUST be
credential-free absolute URIs. Only `embedded` permits `document.origin`.
Only `external` permits `document.size` and `document.digest`. For
`embedded`, the resolver obtains the pinned bytes from the snapshot.

`metadata-only` MUST agree with `hasdocument: false`. Such Versions
MUST NOT carry a domain document, locator, base, origin or integrity pair.
Model-admitted metadata attributes named `<RESOURCE>`, `<RESOURCE>base64`
or `<RESOURCE>url` do not constitute document content or a locator.
Resolvers MUST NOT decode, fetch, drop or reject them merely because of
their names.

All other modes require `hasdocument` to be true. Among document-capable
Versions, only `external` has the Core `<RESOURCE>url` document locator.

An `external` Version does not have a domain-document layer. Under
[Model's `hasdocument` rule](../../core/model.md#groupsstringresourcesstringhasdocument),
each Version of a document-capable Resource has a document, which can be
empty. In this profile, the resolver reports `invalid_package` for a
missing `embedded` blob.

The OCI layer uses the same opaque document media type for every domain
format. This prevents a document containing OCI JSON from being interpreted
as a nested manifest. The bytes receive no tar wrapper, compression,
newline conversion or JSON reformatting. The Version's
[`contenttype`](../../core/spec.md#contenttype-attribute), when present,
preserves the domain response media type and its parameters. If the Version
omits `contenttype`, the resolver uses `application/octet-stream` for the
response without adding the attribute to the metadata.

All metadata manifests and non-embedded Version manifests MUST have one
`empty` layer. Its media type is `application/vnd.oci.empty.v1+json`,
its content is exactly the two bytes `{}`, its size is 2, and its digest
is `sha256:44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a`.
This profile uses the [OCI guidance for an unused descriptor][oci-empty].
The placeholder is not a domain document.

An actual empty domain document has size 0 and digest
`sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855`.
Resolvers MUST NOT replace one with the other.

### 5.4. Snapshot completeness

Both snapshot classes MUST contain the complete internal descriptor
closure: all structural indexes, metadata manifests, configs, embedded
documents and placeholders. The [OCI layout allowance for missing
blobs][oci-layout-blobs] does not relax this profile.

A `linked` snapshot MAY have `external` documents. An `offline-complete`
snapshot MUST NOT: every document declared to exist in its captured
scope has embedded bytes. `metadata-only` explicitly declares no domain
document and does not invalidate offline completeness. Declaring a snapshot
offline-complete does not guarantee that a domain document is available for
every document request.

These are the shared
[snapshot completeness classes](../federation/spec.md#snapshots-and-completeness).
Neither class establishes that a selective read verified the entire graph.

Completeness covers the single selected Registry snapshot. It does not
recursively capture external federation advertisements, descriptive
relationships, documentation URLs, original model-source include URLs or
arbitrary links inside domain documents. Mentioning another Registry in
metadata does not bring it into scope.

### 5.5. Core document-view results and local references

A config record stores metadata but is not itself an API entity. The
resolver MUST assemble the requested metadata subtree under
[Core's Doc Flag rules][core-doc-view], including omission and navigation.
It inlines Meta and Version metadata and excludes domain-document bytes.
Under [Core's collection rules][core-collections],
collection URLs and counts are OPTIONAL. When present, `versionsurl`
identifies the inlined `versions` map and `versionscount` gives its size.
The [response-local `self`](../../core/spec.md#self-attribute) value `#`
identifies the root of the returned document. These omissions do not
change stored config bytes. The resolver returns the transport endpoint
and snapshot pin separately.

For standalone Meta retrieval, the owning Resource is the root of the
returned metadata document. The JSON Pointer `/meta` selects the Meta
entity. Its `self` and the Resource's `metaurl` use the
[URI fragment](https://www.rfc-editor.org/rfc/rfc6901#section-6) `#/meta`.
The Resource's `self` is `#`.
An ordinary Resource includes its Version metadata; an alias does not.
For an ordinary Resource, this supplies a real in-document target for
`defaultversionurl` without inventing an OCI API URL.

For collection enumeration, the resolver returns the complete Core ID-keyed
map and indicates completion outside the map under
[Federation Read Operations](../federation/spec.md#read-operations).
A unique label selection returns the selected member instead.

An implementation offering a different partial view MUST provide actual
retrievable, Core-conforming absolute URLs for non-inlined navigation, or
report `unsupported_operation`. A resolver MUST NOT present an arbitrary
implementation-defined `oci:` URI as a conforming `self` URL.

For an [`xref` Resource](../../core/spec.md#cross-referencing-resources),
the Resource and Meta configs store only their source ID and XID, plus
`entity.xref` on Meta. The resolver returns the source identities and
Meta's `xref` without target metadata or Versions, even if the target
does not exist or is itself an alias.
For a document-view request for an alias's Version or Versions collection,
the resolver MUST report `unsupported_operation` and retain Core
[`cannot_doc_xref`](../../core/spec.md#cannot_doc_xref).

The `document` operation is distinct from the Core `doc` metadata flag.
For a metadata-only Resource or Version the resolver MUST report
`unsupported_operation` before alias resolution. For a document-bearing
alias the resolver MAY support one local `xref` hop. If it does not
support that operation, it reports `unsupported_operation`.

For a supported alias document read, the resolver MUST verify the target
under [Core's cross-reference rules][core-xref].
It reports `invalid_package` for a remote `xref` or mismatched Resource
model types. It MUST NOT follow a second alias. It reports `not_found`
if the target does not exist or is itself an alias. Otherwise it uses the
target Meta's `defaultversionid` or the explicitly requested Version ID.
It MUST retain the requested XID separately from the supplying Version's
XID. Policy, retrieval, integrity and missing internal blob failures
follow [Section 8](#8-errors-and-security).

For a Resource type with `hasdocument: true`, Core `<RESOURCE>url` is a
document locator, never a metadata alias. A model-admitted same-spelled
attribute on a `hasdocument: false` type remains ordinary metadata and
creates neither a locator nor an alias.

## 6. Native Read Operations

The following operations implement the shared abstract read contract through
OCI Distribution. Their names do not define additional HTTP routes.
A native resolver MUST apply root pinning, range traversal, shared selection,
Core view semantics, and the integrity and error rules when reading metadata
or documents.

| Requested data | Resolution |
| --- | --- |
| Registry metadata | Root index's `metadata` descriptor to the Registry manifest, then its `config` descriptor to the Registry config, followed by the requested metadata subtree |
| `model`, target `/` | Registry config's `entity.model`, `entity.modelsource` and top-level `modelresolved`, returned as `model`, `modelsource` and `resolvedmodelsource`, respectively |
| `capabilities`, target `/` | Registry config's `entity.capabilities` |
| Group or Resource metadata | Typed directory/collection path, then metadata leaves |
| Meta | Resource `meta` leaf, assembled with its Resource context |
| Collection enumeration | All leaves of that typed collection, with completion indicated outside the member map |
| Unique label selection | The matching member |
| Explicit Version metadata | One Version manifest and its config, subject to [alias restrictions](#55-core-document-view-results-and-local-references) |
| Default document | Supplying Resource's Meta `defaultversionid`, then that Version |
| Explicit Version document | The requested Version ID on the supplying Resource, subject to [alias and metadata-only rules](#55-core-document-view-results-and-local-references) |

The resolver uses [Distribution Pulling manifests][oci-pull-manifest] for
indexes and manifests (`GET /v2/<repository>/manifests/<digest>`). It uses
[Pulling blobs][oci-pull-blob] for config, document and placeholder blobs
(`GET /v2/<repository>/blobs/<digest>`). The resolver MUST NOT use the
blob endpoint for an index merely because a local layout stores all
objects below `blobs`. Nor is the document layer's XID a Distribution URL.

[Distribution v1.1.1][oci-pull-manifest] recommends sending `Accept` and
checking the returned manifest media type. This profile requires both.
For manifest requests, including root selection, the resolver MUST
advertise both standard index and image-manifest media types in `Accept`.
For a supported object, the resolver MUST report `invalid_package` if the
response `Content-Type` without HTTP parameters, the JSON `mediaType`
and the selecting descriptor's `mediaType`, when available, disagree.
`HEAD` MAY be used for existence checks but does not replace byte
verification. The resolver reports `unsupported_version` if a REQUIRED
artifact uses a kind or format version it does not support. If the target
has a supported kind that disagrees with its descriptor or containment
role, the resolver reports `invalid_package`. Neither case returns an
empty collection.

Before routing, the resolver obtains the model, checks supported versions,
obtains or derives enabled capabilities and checks any expected Registry
identity under [Federation Read Operations][reads].
It can reuse bootstrap data from that context. For a direct Version lookup,
it reads the routing path, the selected Version manifest and its config,
and the Resource Meta needed to check default consistency. It reads the
payload only for a document operation and MUST NOT require unrelated
Version documents or the whole Registry's metadata.

Full closure validation is a separate, potentially exhaustive operation.

For [label selection](../federation/spec.md#selectors) within a named
collection, the resolver looks up the exact key and compares the literal
value under Core's string equality rules, without normalization or wildcard
interpretation. It does not assume a language key. An absent label does
not match an empty string.

A Resource's selection metadata uses the default Version's labels, with
Core one-hop `xref` rules, before document-view serialization removes
that projection. A Group or Version uses its own labels.

The resolver MUST examine every necessary shard before reporting zero
matches or a unique match. It reports `not_found` for zero matches and
`ambiguous` for multiple matches, including matches in different shards.
An optimization MUST NOT alter this result or hide missing content.
The resolver need not fetch Version documents to select by label.

For `embedded`, the document result is the verified bytes and preserved
domain content type and any explicit document base. The resolver reports
`unsupported_operation` for `metadata-only` and `invalid_package` for a
missing internal document blob.

The resolver needs separate caller authorization to retrieve an `external`
document. The root pins its locator and any
[integrity pair](#53-version-documents-and-placeholders),
not arbitrary bytes retrieved later. The resolver reports `policy_denied`
for denied access and `unavailable` when the selected method cannot obtain
the content, including for an offline-only read.

### Example: Retrieve One Version

For an embedded document at `/dirs/main/files/sample/versions/v1`, the
resolver follows only the indexes on that typed path. This sequence
summarizes the native Distribution
requests. The resolver verifies each descriptor before interpreting its
referenced bytes. Reading metadata alone stops before the document-layer
request.

```mermaid
sequenceDiagram
    participant C as Resolver
    participant O as OCI Distribution service
    C->>O: GET /v2/team/catalog/manifests/release-1
    O-->>C: Registry root index
    C->>C: Compute and retain root digest
    C->>O: Read Registry metadata manifest and config blob
    O-->>C: Model and Registry metadata
    loop Directory, collection and range indexes on the selected path
        C->>O: GET /v2/team/catalog/manifests/digest
        O-->>C: Index and child descriptors
        C->>C: Verify bytes and select the matching path or range
    end
    C->>O: Read Resource Meta if needed for Version selection
    O-->>C: Resource Meta attributes, including defaultversionid
    C->>O: GET /v2/team/catalog/manifests/version-digest
    O-->>C: Version manifest with config and document descriptors
    C->>O: GET /v2/team/catalog/blobs/config-digest
    O-->>C: Version metadata
    opt Document requested
        C->>O: GET /v2/team/catalog/blobs/document-digest
        O-->>C: Exact document bytes
    end
```

Figure 2 (informative): selective reads follow the index hierarchy and
fetch the selected document layer only when bytes were requested.

`digest`, `version-digest`, `config-digest` and `document-digest` are
placeholders for the complete digests obtained from descriptors, not literal
request values. The initial tag is not read again during this operation.
Other Versions' document layers are not needed.

For the same selected Version, the operations retrieve different data:

| Operation | Retrieved content |
| --- | --- |
| Version metadata | Routing path, permitted bootstrap metadata, selected manifest and config, without a document layer. |
| Version document | The same selected Version context plus its verified document layer. |
| Full validation | Every referenced descendant, including unrelated Version documents. |

For example, an offline-complete layout embeds the bytes of both `v1`
and `v2`. A linked layout can embed the default Version `v1` and
provide an external locator for `v2`. Reading `v2`'s bytes from the
linked layout requires a separately authorized fetch; an offline-only
resolver reports `unavailable`.

## 7. Production and Publication

A producer MUST construct a graph that conforms to Sections 3 through 5.
The producer's advertisements and layout entries, when present, MUST
satisfy [Section 2](#2-advertisement-and-root-selection).

A producer MUST capture a coherent Registry state, including its model,
capabilities, defaults, and Version metadata. If changes to the source
prevent a coherent capture, the producer MUST report `inconsistent_snapshot`
and MUST NOT publish that capture as a complete snapshot.

The following steps describe one way to construct and publish a graph.
Steps 1 through 4 constrain the result, not the order of construction.
For Distribution publication, the producer MUST make referenced blobs
and child manifests and indexes available before publishing the root.
It MUST NOT create or move a tag to the root until the complete closure
is available. Steps 5 and 6 illustrate that order for Distribution only:

1. The producer encodes and digests exact config and document bytes, plus
   placeholders.
2. The producer constructs Version and metadata manifests with those blob
   descriptors.
3. The producer constructs collection shards, directories and entity
   indexes bottom-up. It checks the descriptor count and final encoded
   byte length separately.
4. The producer validates model correspondence, ordering, range
   partitions, defaults, document states and complete descriptor closure.
5. The producer [uploads blobs][oci-push-blob], then [publishes child
   manifests and indexes][oci-push-manifest] before the root.
6. The producer creates or moves a tag only after the root's closure is
   available.

A producer SHOULD use [Distribution existence checks][oci-exists] and
[blob mounts][oci-mount] to reuse content where supported. Reusing an unchanged
subtree's digest avoids rewriting its descendants. Each newly published
root denotes a complete graph. Reading it MUST NOT require an old snapshot,
parent root, delta chain or replay log.

JSON serialization and shard grouping determine the bytes and therefore
affect digests. A producer MAY make its own output reproducible, but the
profile defines no globally canonical semantic digest. A digest verifies
exact bytes without establishing common authority or semantic equality.

A compatible artifact copier MUST preserve the selected root and all
standard containment descendants. It MUST support nested indexes,
typed artifact configs, opaque layers and zero-byte document blobs.
Normal containment copy does not require a referrers operation.

An OCI copy can change the destination's layout index without changing the
pinned Registry graph. If the copied entry omits the REQUIRED `artifactType`,
it is ineligible for tag or unqualified selection. A resolver can select
and verify the root by digest under the
[root selection rules](#22-image-layout-selection). A full validator
checks complete closure under [§4](#4-containment-and-range-shards).

## 8. Errors and Security

The resolver MUST report the following
[Federation outcomes](../federation/spec.md#errors):

| Condition | Outcome |
| --- | --- |
| No eligible root, absent unadvertised direct digest, absent ordinary requested member or no label match | `not_found` |
| For a supported document-bearing alias read, the one-hop target does not exist or is itself an alias | `not_found` |
| Document request for a metadata-only Resource or Version, or unsupported one-hop read | `unsupported_operation` before alias resolution |
| More than one eligible tag entry, unqualified root digest, or label match | `ambiguous` |
| Unsupported advertised binding | `unsupported_binding` |
| Unsupported REQUIRED artifact kind or format version | `unsupported_version` |
| Unsupported operation, view or parameter | `unsupported_operation` |
| Retrieved bytes disagree with the expected digest or size | `integrity_error` |
| Selected layout descriptor references a missing root, or a REQUIRED collection, default Version, index, manifest, config, embedded document or placeholder is missing | `invalid_package` |
| Conflicting descriptors for one unqualified root digest, malformed graph JSON, media-type mismatch for supported content, or unknown version-1 `io.xregistry.oci.` key | `invalid_package` |
| Malformed advertisement, invalid role, range, model, `xref` or internal entity identity | `invalid_package` |
| Incoherent capture or immutable state replaced during access | `inconsistent_snapshot` |
| Exceeded format or configured traversal limits | `limit_exceeded` |
| Disallowed access, unsafe URI or filesystem escape | `policy_denied` |
| Network or storage access fails without a more specific outcome | `unavailable` |
| The selected method cannot retrieve external content and no more specific error applies | `unavailable` |

For an expected `registryuri`, the resolver applies
[Federation Registry Identity](../federation/spec.md#registry-identity).
It reports `invalid_package` for a malformed root identity and
`integrity_error` if an otherwise successful root read omits the expected
identity or reports a different valid identity. If the root read fails,
the resolver reports that failure.

The resolver MUST report `invalid_package` for duplicate JSON keys,
invalid UTF-8 or non-JSON numbers in graph metadata.

The resolver MUST detect cycles and impose finite resource budgets. If a
budget prevents completion, the resolver MUST report `limit_exceeded`
rather than return a truncated result as complete.
Verifying the selected path does not establish that unvisited shards are
well formed.

Resolvers accessing a remote OCI repository MUST use authenticated HTTPS
and repository-scoped credentials under caller policy. OCI metadata
MUST NOT contain credentials. The resolver checks redirect destinations,
external document URLs and filesystem roots independently against policy.
Opening a local layout does not authorize an external request.
A resolver making a separately authorized HTTP request MUST use only
credentials scoped to its destination.

A layout resolver MUST prevent path traversal and symlink or reparse-point
escape. A blob name is derived from a validated digest, never from an ID.

Untrusted document blobs are data, not executable code. Resolvers
MUST NOT execute hooks or start containers. They MUST NOT extract archives or
interpret domain links merely to traverse this profile.

Integrity checks do not authorize a producer. Trust decisions and OPTIONAL
signature checks are separate from format validation. Integrity and policy
errors do not authorize fallback. After selecting an advertisement, the
resolver MUST NOT try another in the same operation under the
[Federation binding-selection rules](../federation/spec.md#discovery-and-binding-selection).

## 9. References

- [OCI image index v1.1.1][oci-index]
- [OCI image manifest and artifact usage v1.1.1][oci-manifest]
- [OCI descriptors v1.1.1][oci-descriptor]
- [OCI annotations v1.1.1][oci-annotations]
- [OCI image layout v1.1.1][oci-layout]
- [OCI Distribution v1.1.1][oci-distribution]
- [OCI schemas v1.1.1][oci-schemas]
- [Core specification](../../core/spec.md) and
  [model language](../../core/model.md), repository revision of this draft
- [JSON Pointer, RFC 6901][rfc6901]

[rfc2119]: https://www.rfc-editor.org/rfc/rfc2119
[rfc6901]: https://www.rfc-editor.org/rfc/rfc6901
[oci-index]: https://github.com/opencontainers/image-spec/blob/v1.1.1/image-index.md
[oci-index-properties]: https://github.com/opencontainers/image-spec/blob/v1.1.1/image-index.md#image-index-property-descriptions
[oci-manifest]: https://github.com/opencontainers/image-spec/blob/v1.1.1/manifest.md
[oci-manifest-properties]: https://github.com/opencontainers/image-spec/blob/v1.1.1/manifest.md#image-manifest-property-descriptions
[oci-descriptor]: https://github.com/opencontainers/image-spec/blob/v1.1.1/descriptor.md
[oci-descriptor-properties]: https://github.com/opencontainers/image-spec/blob/v1.1.1/descriptor.md#properties
[oci-annotations]: https://github.com/opencontainers/image-spec/blob/v1.1.1/annotations.md
[oci-annotation-rules]: https://github.com/opencontainers/image-spec/blob/v1.1.1/annotations.md#rules
[oci-layout]: https://github.com/opencontainers/image-spec/blob/v1.1.1/image-layout.md
[oci-layout-blobs]: https://github.com/opencontainers/image-spec/blob/v1.1.1/image-layout.md#blobs
[oci-empty]: https://github.com/opencontainers/image-spec/blob/v1.1.1/manifest.md#guidance-for-an-empty-descriptor
[oci-distribution]: https://github.com/opencontainers/distribution-spec/blob/v1.1.1/spec.md
[oci-pull-manifest]: https://github.com/opencontainers/distribution-spec/blob/v1.1.1/spec.md#pulling-manifests
[oci-pull-blob]: https://github.com/opencontainers/distribution-spec/blob/v1.1.1/spec.md#pulling-blobs
[oci-push-blob]: https://github.com/opencontainers/distribution-spec/blob/v1.1.1/spec.md#pushing-blobs
[oci-push-manifest]: https://github.com/opencontainers/distribution-spec/blob/v1.1.1/spec.md#pushing-manifests
[oci-mount]: https://github.com/opencontainers/distribution-spec/blob/v1.1.1/spec.md#mounting-a-blob-from-another-repository
[oci-exists]: https://github.com/opencontainers/distribution-spec/blob/v1.1.1/spec.md#checking-if-content-exists-in-the-registry
[core-doc-view]: ../../core/spec.md#doc-flag
[core-collections]: ../../core/spec.md#collections-in-document-view
[core-xref]: ../../core/spec.md#cross-referencing-resources
[selection]: ../models/registry/spec.md#62-advertisement-selection
[snapshots]: ../federation/spec.md#snapshots-and-completeness
[reads]: ../federation/spec.md#read-operations
[core-id]: ../../core/spec.md#singularid-id-attribute
[uri-reserved]: https://www.rfc-editor.org/rfc/rfc3986#section-2.2
[oci-schemas]: https://github.com/opencontainers/image-spec/tree/v1.1.1/schema
