# OpenUSD Artifact Registry Service - Version 1.0-rc4

<!-- words: OpenUSD usd usda usdc usdz usdi AOUSD MaterialX mtlx OpenVDB -->
<!-- words: Alembic Omniverse prim prims sublayer sublayers subLayers -->
<!-- words: payload payloads referenced resolver resolvers usdasset retargeting -->
<!-- words: usdassets usdassetid usdasseturl usdassetbase64 usdassetsurl -->
<!-- words: usdassetscount usdassetbase usdassetgroup usdassetgroups -->
<!-- words: usdassetgroupid usdassetgroupsurl usdassetgroupscount -->
<!-- words: usdschemaplugingroup usdschemaplugingroups -->
<!-- words: usdschemaplugingroupid usdschemaplugingroupsurl -->
<!-- words: usdschemaplugingroupscount assetidentifier assetkind dependson -->
<!-- words: digestalg rootlayer plugInfo generatedSchema materialx codeless -->
<!-- words: plugin plugins schemas hasdocument formatvalidated -->
<!-- words: compatibilityvalidated formatvalidatedreason -->
<!-- words: compatibilityvalidatedreason fabrikam contoso pumps robotics -->
<!-- words: plant turbine addressspace assetcontainergroups disambiguator -->
<!-- words: federatable interoperate opc schemaplugin schemaplugingroups ua -->
<!-- words: subpaths unversioned userinfo documenturl namespace utils -->
<!-- words: assetpath cpp defaultresolver layerutils nondefault opcua pxr -->
<!-- words: pixaranimationstudios prefetch retargets rst sdf usdfaq -->

## Abstract

This specification extends the xRegistry document format and API
[specification][xRegistry Core] with an OpenUSD Artifact Registry. The
registry stores, manages, discovers, and federates [OpenUSD][OpenUSD]
(Universal Scene Description) artifacts. These include layers, packages,
textures, MaterialX documents, volumes, and schema plugins used to compose and
render a scene. OpenUSD calls the composed scene a *stage*.

## Table of Contents

- [OpenUSD Artifact Registry Service - Version 1.0-rc4](#openusd-artifact-registry-service---version-10-rc4)
  - [Abstract](#abstract)
  - [Table of Contents](#table-of-contents)
  - [1. Overview](#1-overview)
    - [1.1. Artifacts and Asset Containers](#11-artifacts-and-asset-containers)
    - [1.2. Relationship to Other xRegistry Specs](#12-relationship-to-other-xregistry-specs)
    - [1.3. Versioning](#13-versioning)
    - [1.4. Document Store](#14-document-store)
  - [2. Notations and Terminology](#2-notations-and-terminology)
    - [2.1. Notational Conventions](#21-notational-conventions)
    - [2.2. Terminology](#22-terminology)
      - [2.2.1. USD Asset](#221-usd-asset)
      - [2.2.2. Asset Identifier](#222-asset-identifier)
      - [2.2.3. Schema Plugin](#223-schema-plugin)
      - [2.2.4. Consumer and Producer](#224-consumer-and-producer)
    - [2.3. Asset Container Group](#23-asset-container-group)
    - [2.4. Schema Plugin Group](#24-schema-plugin-group)
  - [3. OpenUSD Registry Model](#3-openusd-registry-model)
  - [4. OpenUSD Registry](#4-openusd-registry)
    - [4.1. Asset Container Groups](#41-asset-container-groups)
    - [4.2. USD Asset Resources](#42-usd-asset-resources)
    - [4.3. Schema Plugin Groups](#43-schema-plugin-groups)
    - [4.4. Schema Plugin Resources](#44-schema-plugin-resources)
    - [4.5. Formats](#45-formats)
      - [4.5.1. USD Layer](#451-usd-layer)
      - [4.5.2. USD Package](#452-usd-package)
      - [4.5.3. MaterialX Document](#453-materialx-document)
      - [4.5.4. USD Plugin Manifest](#454-usd-plugin-manifest)
      - [4.5.5. USD Generated Schema](#455-usd-generated-schema)
      - [4.5.6. Opaque](#456-opaque)
  - [5. Relationships and Cross-References](#5-relationships-and-cross-references)
    - [5.1. Asset Identifiers and `xid`s](#51-asset-identifiers-and-xids)
      - [5.1.1. The Symbolic Identifier Construction](#511-the-symbolic-identifier-construction)
    - [5.2. The Dependency Closure](#52-the-dependency-closure)
    - [5.3. Federation](#53-federation)
    - [5.4. Asset Resolution](#54-asset-resolution)
    - [5.5. OpenUSD Registry to Schema Registry](#55-openusd-registry-to-schema-registry)
    - [5.6. OpenUSD Registry to Endpoint Registry](#56-openusd-registry-to-endpoint-registry)
  - [6. Security](#6-security)

## 1. Overview

An OpenUSD Artifact Registry is a repository for the artifacts that make up an
[OpenUSD][OpenUSD] scene:

- Layers (`.usda`, `.usdc`, `.usd`),
- Packages (`.usdz`),
- The textures, MaterialX documents, and volumes those layers reference,
- The schema plugins that define vendor-specific types of scene elements,
  called *prims* in OpenUSD.

USD does not prescribe where assets are stored. A layer refers to another
asset by its [asset identifier](#222-asset-identifier). For example, a USDA
layer can refer to `./pump.usda` as `@./pump.usda@`. An asset resolver
locates the artifact. Deployments can store its bytes in a file share,
an object store, a version-control checkout, or a vendor asset service.

This specification defines a common description of asset dependencies,
integrity, and revisions across those locations. A Consumer can discover the
artifacts that make up a scene, verify that their bytes match what the Producer
intended, and identify each revision and its predecessors. A Registry can
also identify another Registry that hosts an artifact, such as a texture it
does not host itself.

The Registry exposes artifacts through document URIs. A resolver plugin
can resolve authored names in the selected container context without
changing the scene. See
[Section 5.4](#54-asset-resolution).

### 1.1. Artifacts and Asset Containers

A USD artifact is a single retrievable document, such as a layer, package,
texture, MaterialX document, or plugin manifest.

A stage is opened against one root layer. That layer references other layers
through composition arcs: sublayers, references, and payloads. Those layers
in turn reference textures and materials. The transitive set of artifacts is
the dependency closure. If a member is missing, a Consumer cannot compose the
scene correctly: USD can fail to open the layer or compose the scene without
some of the authored scene data.

An asset container groups a root layer with everything reachable from it in a
named collection. It is the unit a Producer curates, a Consumer retrieves, and
an authorization policy protects.

### 1.2. Relationship to Other xRegistry Specs

An OpenUSD Artifact Registry is complementary to the xRegistry
[Schema][xRegistry Schema] and [Endpoint][xRegistry Endpoint] registries:

- A schema plugin's generated schema declares USD prim types. Where those
  types are also described in an xRegistry Schema Registry, the two MAY be
  cross-referenced. See [Section 5.5](#55-openusd-registry-to-schema-registry).
- A scene whose attributes are driven by live data has that data delivered by
  some endpoint, which MAY be managed by an xRegistry Endpoint Registry. See
  [Section 5.6](#56-openusd-registry-to-endpoint-registry).

These cross-references are informative. An implementation MAY validate them,
but this specification does not require every reference to resolve. This
specification defines no separate mapping to the [Message][xRegistry Message]
registry.

A deployment can expose this model through the
[OPC Unified Architecture (OPC UA) binding][OPC UA location]. This draft
defines the [artifact identifiers](#51-asset-identifiers-and-xids).
The binding maps Registry paths to the AddressSpace and defines how a
Consumer [retrieves document bytes][OPC UA documents]. An OpenUSD Artifact
Registry does not require an OPC UA projection.

### 1.3. Versioning

A USD layer does not supply an intrinsic revision number. A server assigning
a `versionid` SHOULD use the default [Core algorithm][xRegistry version-ids].
Core's [`versionmode` rules][xRegistry versionmode] determine which Version
is newest. Core also governs [`ancestorid` lineage][xRegistry ancestorid].

An asset identifier identifies a Resource rather than a Version. All Versions
of one `usdasset` share one `assetidentifier` and one `usdassetid`; their
`versionid` values distinguish revisions. When a Producer publishes a new
Version, an authored `@...@` reference continues to identify the same
Resource. Version selection follows the Core rules described below.

A `usdassetid` MUST NOT be derived from the artifact's bytes. Such an id would
change with each revision and create a separate Resource for each Version of
one logical artifact.

The `digest` ([Section 4.2](#42-usd-asset-resources)) records a Version's
content hash. The candidate Resource ID and its only collision fallback
derive from the Version-invariant `assetidentifier`, not the artifact bytes.
[Section 5.1.1](#511-the-symbolic-identifier-construction) defines both IDs.

The assigned id reflects the sibling reservations at first publication and
remains stable thereafter
([Section 5.1.1](#511-the-symbolic-identifier-construction)).

For a read that selects a Version without identifying an exact Version, the
server or binding resolver MUST select the Resource's
[Core default Version][xRegistry default version]. Selection does not
guarantee that the binding can retrieve the document. An `xid` that
addresses a specific Version MUST NOT be used as an asset identifier.

If the Resource's Meta declares a
[`compatibility` policy][xRegistry compatibility], all Versions of that
Resource MUST conform to it. A Producer publishing an incompatible change
MUST use a new Resource. This draft does not define a separate compatibility
test when Meta omits `compatibility`. When Core requires the Registry to
validate a declared policy, the Registry rejects a violating write with
[`compatibility_violation`][xRegistry compatibility violation]; it does not
create a replacement Resource. The new Resource MUST satisfy the
identifier assignment rules: it cannot bind the same `assetidentifier` in
the same Group while the existing binding remains.

For example, a Producer can keep `pump.usda` in a Group and publish an
incompatible layer as a separate Resource with the authored identifier
`pump-v2.usda`. A Consumer whose layer still refers to `@pump.usda@` selects
the original Resource. A layer that adopts the successor refers to
`@pump-v2.usda@`. The new layer can introduce dependencies absent from the
previous layer's closure.

### 1.4. Document Store

The OpenUSD Artifact Registry is a document store. The `usdasset` Resource
type omits [`hasdocument`][xRegistry hasdocument] and inherits Core's default
of `true`. Core distinguishes the Resource's metadata from its domain-specific
document in
[Resource Metadata vs Resource Document][xRegistry resource metadata and
document].

In API view, a successful [HTTP GET of a Version][HTTP Version GET]
without `$details` returns the artifact bytes or redirects to the
Version's `usdasseturl` when set. A [`self`][xRegistry self] URL ending
in `$details` identifies metadata. For an external document, the API-view
[`documenturl`][xRegistry documenturl] is the Version's
[`usdasseturl`][xRegistry external document] URI. That URI need not use
HTTP.

The HTTP document response uses Core's
[`Content-Type` rules][xRegistry HTTP contenttype] and carries Version
metadata in HTTP headers. [Section 4.5](#45-formats) gives media type
recommendations for USD layers and packages. Clients can also retrieve
metadata using the `$details` suffix.

For each normalized identifier, a Registry-aware plugin checks at most two
candidate Resource locations under
[Section 5.1.1](#511-the-symbolic-identifier-construction). It retrieves
the document only after establishing the artifact's identity.
[Section 5.2](#52-the-dependency-closure) distinguishes a package identifier
from a separately published member's identifier.

## 2. Notations and Terminology

### 2.1. Notational Conventions

The key words "MUST", "MUST NOT", "REQUIRED", "SHALL", "SHALL NOT", "SHOULD",
"SHOULD NOT", "RECOMMENDED", "MAY", and "OPTIONAL" in this document are to be
interpreted as described in [RFC 2119](https://www.rfc-editor.org/rfc/rfc2119).

Clients can omit OPTIONAL attributes.
[Core's attribute and extension rules][xRegistry attributes] govern when
the server stores supplied attributes or rejects the write.

In the pseudo JSON format snippets `?` means the preceding attribute is
OPTIONAL, `*` means the preceding attribute MAY appear zero or more times,
and `+` means the preceding attribute MUST appear at least once. Text after
`#` on a line is a comment.
Whitespace characters in the JSON snippets are used for readability and are
not normative.

### 2.2. Terminology

This specification defines the following terms:

#### 2.2.1. USD Asset

This specification uses USD asset (or `usdasset` Resource) for a logical
grouping of one or more USD Asset Versions. Each Version holds a concrete
document representing an iteration of the same logical artifact: a layer,
package, texture, MaterialX document, volume, plugin manifest, or generated
schema.

[Section 1.3](#13-versioning) describes how the Resource's
`meta.compatibility` policy applies to its Versions.

#### 2.2.2. Asset Identifier

An authored asset identifier is the [authored asset-path value][asset path]
in a layer. In [USDA text][USDA asset syntax], `@...@` and `@@@...@@@`
delimit asset values. Neither the delimiters nor their escape syntax are
part of the value. The same concept applies to a Crate layer, which does
not use USDA text syntax.

The Version's `assetidentifier` holds the Group-relative normalized
identifier, not the assigned `usdassetid`. The Producer and Consumer use
the authoring layer's location in the Group's logical layout as the
anchor for file-relative paths. Neither the layer's retrieval URL nor
its cache location defines that layout.

For a search path, the Producer and Consumer MUST use the configured
OpenUSD resolver context to determine the identifier before Registry
lookup. [OpenUSD's anchoring rules][OpenUSD layer anchor] and the
[default resolver's search behavior][OpenUSD search paths] distinguish
such paths from explicitly file-relative paths. If the context cannot
establish the identifier, the Consumer stops. It does not assume a
layer-relative location or enumerate the Group to resolve the search path.

Normalization removes a leading `./` and preserves subpaths and package
selectors. For example, `@./pump.usda@` yields `pump.usda` from a layer
at the Group root and `east/pump.usda` from `east/assembly.usda`. From
that same layer, `@pump.usda@` can instead name `pump.usda` if the
configured search context selects the Group root.

#### 2.2.3. Schema Plugin

A schema plugin is a set of files that declares USD prim types to a Consumer
at runtime. This specification covers codeless schema plugins, which contain
no compiled code. To register a codeless schema plugin, a Consumer needs both
the plugin manifest and the generated schema. After retrieving and registering
both documents, the Consumer can browse and author the vendor's declared prim
types rather than treating them as untyped prims.

#### 2.2.4. Consumer and Producer

A Consumer is the party that retrieves artifacts from an OpenUSD Artifact
Registry and composes or renders them. A Producer is the party that
publishes artifacts to that registry.

Capitalized role names in this specification denote these defined roles.

### 2.3. Asset Container Group

An Asset Container Group is a container for the USD assets that make up one
composable unit: a root layer together with the sublayers, references,
payloads, textures, MaterialX documents, and volumes reachable from it.

Composition determines membership of an Asset Container Group, rather than an
arbitrary application-defined grouping. See
[Section 5.2](#52-the-dependency-closure).

### 2.4. Schema Plugin Group

A Schema Plugin Group is a container for the files of exactly one codeless
USD schema plugin. The Group's `name` preserves the plugin name. A Consumer
that has that name can look up the Group by the candidate and, where
applicable, its sole fallback under `usdschemaplugingroups`. See
[Section 5.1.1](#511-the-symbolic-identifier-construction).

## 3. OpenUSD Registry Model

The [model.json](model.json) file contains the authoritative xRegistry
extension model for the OpenUSD Artifact Registry.

The following abbreviated pseudo-JSON shows the API view of ordinary
Resources. Comments and ellipses mark omitted attributes and collections.
The [Core Inline flag][xRegistry inline] controls whether `versions`
appears. In [document view][xRegistry doc], the Resource does not project
default-Version attributes. Core also omits `documenturl` and the Version
validation results and reasons in that view.

```yaml
{
  "specversion": "<STRING>",                       # xRegistry core attributes
  "registryid": "<STRING>",
  "self": "<URL>",
  "xid": "<XID>",
  "epoch": <UINTEGER>,
  "name": "<STRING>", ?
  "description": "<STRING>", ?
  "documentation": "<URL>", ?
  "labels": {
    "<STRING>": "<STRING>" *
  }, ?
  "createdat": "<TIMESTAMP>",
  "modifiedat": "<TIMESTAMP>",

  "model": { ... }, ?

  "usdassetgroupsurl": "<URL>",                    # AssetContainerGroups collection
  "usdassetgroupscount": <UINTEGER>,
  "usdassetgroups": {
    "KEY": {                                       # usdassetgroupid
      "usdassetgroupid": "<STRING>",               # xRegistry core attributes
      "self": "<URL>",
      "xid": "<XID>",
      "epoch": <UINTEGER>,
      "name": "<STRING>",
      "description": "<STRING>", ?
      "documentation": "<URL>", ?
      "labels": { "<STRING>": "<STRING>" * }, ?
      "createdat": "<TIMESTAMP>",
      "modifiedat": "<TIMESTAMP>",
      "deprecated": { ... }, ?

      "rootlayer": "<STRING>", ?                   # OpenUSD extension attribute

      "usdassetsurl": "<URL>",                     # UsdAssets collection
      "usdassetscount": <UINTEGER>,
      "usdassets": {
        "KEY": {                                   # usdassetid
          "usdassetid": "<STRING>",                # xRegistry core attributes
          "versionid": "<STRING>",
          "self": "<URL>",
          "xid": "<XID>",

          #  Start of default Version's attributes
          "epoch": <UINTEGER>,
          "name": "<STRING>",
          "description": "<STRING>", ?
          "documentation": "<URL>", ?
          "labels": { "<STRING>": "<STRING>" * }, ?
          "createdat": "<TIMESTAMP>",
          "modifiedat": "<TIMESTAMP>",
          "ancestorid": "<STRING>",
          "isdefault": true,
          "contenttype": "<STRING>", ?             # e.g. model/vnd.usda
          "format": "<STRING>",                    # see section 4.5
          "formatvalidated": <BOOLEAN>,
          "formatvalidatedreason": "<STRING>", ?   # if formatvalidated is false
          "compatibilityvalidated": <BOOLEAN>, ?   # if Meta declares compatibility
          "compatibilityvalidatedreason": "<STRING>", ? # if compatibilityvalidated is false

          "assetidentifier": "<STRING>",           # OpenUSD extension attributes
          "assetkind": "<STRING>",
          "dependson": [ "<STRING>" * ], ?
          "digest": "<STRING>", ?
          "digestalg": "<STRING>", ?

          "usdasseturl": "<URI>", ?
          "usdasset": <ANY>, ?                     # the artifact document
          "usdassetbase64": "<STRING>", ?
          "documenturl": "<URI>",
          #  End of default Version's attributes

          "metaurl": "<URL>",
          "meta": { ... }, ?

          "versionsurl": "<URL>",
          "versionscount": <UINTEGER>,
          "versions": { ... } ?
        } *
      } ?
    } *
  }, ?

  "usdschemaplugingroupsurl": "<URL>",             # SchemaPluginGroups collection
  "usdschemaplugingroupscount": <UINTEGER>,
  "usdschemaplugingroups": {
    "KEY": {                                       # usdschemaplugingroupid
      "usdschemaplugingroupid": "<STRING>",
      # ... xRegistry Group-level attributes ...

      "usdassetsurl": "<URL>",                     # UsdAssets collection
      "usdassetscount": <UINTEGER>,
      "usdassets": {
        "KEY": {                                   # usdassetid
          "usdassetid": "<STRING>",
          "versionid": "<STRING>",
          # ... xRegistry Resource and default-Version attributes ...

          "format": "<STRING>",                    # USD-PlugInfo/1.0 or
                                                   # USD-GeneratedSchema/1.0
          "assetidentifier": "<STRING>",
          "assetkind": "<STRING>",                 # SchemaPlugin or GeneratedSchema
          "usdasseturl": "<URI>", ?
          "usdasset": <ANY>, ?
          "usdassetbase64": "<STRING>", ?
          "documenturl": "<URI>",

          "versions": { ... } ?
        } *
      } ?
    } *
  } ?
}
```

## 4. OpenUSD Registry

The OpenUSD Artifact Registry organizes USD artifact documents and their
Version metadata into Asset Container Groups and Schema Plugin Groups.

Implementations of this specification MAY include additional extension
attributes, including the `*` attribute of type `any`.

Groups, Resources, and Versions inherit their Core attributes from the
[xRegistry specification][xRegistry Core].

### 4.1. Asset Container Groups

An Asset Container Group is a collection of USD assets that together compose
one scene unit. Its Group (`<GROUP>`) name is `usdassetgroup` (singular), and
its collection name is `usdassetgroups`.

Every USD asset (the `usdasset` Resource) MUST reside inside either an Asset
Container Group or a Schema Plugin Group.

The `usdassetgroupid` addresses the Group. It MUST contain the original asset
container identifier if that is a legal Core ID, or its assigned symbolic
identifier otherwise
([Section 5.1.1](#511-the-symbolic-identifier-construction)).
This specification defines no additional domain attribute for the container
identifier. An implementation MUST NOT treat the Group ID as a prefix of
its members' `assetidentifier` values: member identifiers are already
normalized relative to the Group.

Already legal Core container IDs remain verbatim. An implementation MUST reject
a case-insensitive collision for such an ID, and MUST NOT repair it by
switching it to a symbolic ID.
The sibling assignment rules apply where symbolic construction is needed.

The Producer MUST set the Group's Core [`name`][xRegistry name] attribute to
the asset container identifier verbatim. This preserves the identifier's
exact spelling after id normalization in Registry listings, including in
generic third-party tools that display only the id and name.

An Asset Container Group has one extension attribute:

- **`rootlayer`** — OPTIONAL, type `string`. When present, the Group's
  `rootlayer` MUST equal the `assetidentifier` on the single current
  `RootLayer` Version identified under
  [Section 4.2](#42-usd-asset-resources). It lets a Consumer find the entry
  point without inspecting every Resource. If the Group omits `rootlayer`,
  the Consumer can find the entry point from the `assetkind` of the
  Resources' Core default Versions. The Consumer MUST report a present
  `rootlayer` that does not identify that entry point as a resolution failure,
  not treat it as omitted.

For example, `rootlayer` names `Plant.usda` in the following Group. The
Consumer can look up that identifier without scanning the three assets.

```yaml
{
  "specversion": "1.0-rc4",
  # other xRegistry top-level attributes excluded for brevity

  "usdassetgroupsurl": "https://example.com/usdassetgroups",
  "usdassetgroupscount": 1,
  "usdassetgroups": {
    "fabrikam.plant-01": {
      "usdassetgroupid": "fabrikam.plant-01",
      "rootlayer": "Plant.usda",
      # other xRegistry Group-level attributes excluded for brevity

      "usdassetsurl": "https://example.com/usdassetgroups/fabrikam.plant-01/usdassets",
      "usdassetscount": 3
    }
  }
}
```

### 4.2. USD Asset Resources

A USD asset Resource groups one or more `versions`, each holding one concrete
artifact document. Within Asset Container Groups, its Resource (`<RESOURCE>`)
name is `usdasset` and its collection name is `usdassets`. Each `usdasset`
represents one logical artifact.

The Resource's `usdassetid` MUST be the symbolic identifier assigned to
the normalized `assetidentifier` shared by its Versions. The Consumer
checks the selected default Version's `assetidentifier` under
[Section 5.1.1](#511-the-symbolic-identifier-construction).

The Producer MUST set the Version's Core [`name`][xRegistry name] attribute
to that Version's `assetidentifier` verbatim. When a listing includes the
default Version's `name`, it shows the asset identifier without needing to
interpret the symbolic ID.

A `usdasset` Version has the following extension attributes:

- **`assetidentifier`** — REQUIRED, type `string`. In an Asset Container
  Group, the Producer MUST use the Group-relative authored identifier as
  defined in [Section 2.2.2](#222-asset-identifier). For a referenced artifact,
  this is the normalized identifier from the authored reference. For the
  root layer, the Producer supplies its authored identifier in the Group's
  logical layout even if no layer references it. The same normalization and
  symbolic ID assignment apply. Schema Plugin Groups use the fixed
  identifiers in [Section 4.4](#44-schema-plugin-resources).

- **`assetkind`** — REQUIRED, type `string`, one of `RootLayer`, `SubLayer`,
  `Reference`, `Payload`, `Texture`, `Package`, `MaterialX`, `Volume`,
  `SchemaPlugin`, `GeneratedSchema`, or `Manifest`. It records the artifact's
  role in the composition closure, which is independent of its document
  format: a `SubLayer` and a `Reference` can both be USD layers.

  Among the Core default Versions of the Group's `usdasset` Resources,
  an Asset Container Group MUST have exactly one Version whose `assetkind`
  is `RootLayer`. A historical nondefault Version does not count towards
  current root membership.

- **`dependson`** — OPTIONAL, type `array` of `string`. The identifiers of
  this Version's direct dependencies, in authored reference order. Each
  entry uses the `assetidentifier` shared by the supplying Resource's
  Versions. An entry for an embedded member without a separate Resource
  identifies the containing package.
  See [Section 5.2](#52-the-dependency-closure).

- **`digest`** — OPTIONAL, type `string`. The lower-case hexadecimal digest of
  this Version's exact document bytes. When the Version uses `usdasseturl`,
  its digest covers the bytes at that URL. When both a package and its members
  are present, a member Version's `digest` covers the extracted member bytes,
  not the package.

- **`digestalg`** — OPTIONAL, type `string`, one of `Sha256`, `Sha384`, or
  `Sha512`. A Producer that supplies `digest` MUST also supply `digestalg`.
  A Consumer that receives a `digest` without `digestalg` MUST interpret the
  digest as `Sha256`. This read rule is not a model default. Verification
  applies only when a digest is declared.

If the selected Version declares `digest`, the Consumer MUST verify the
retrieved bytes against it before using the artifact. A Consumer MUST NOT
use bytes that fail this check. A digest establishes integrity, not
authenticity: it establishes that the bytes match the Registry's description,
not that the Registry is entitled to describe them.

The Version's Core [`contenttype`][xRegistry contenttype] identifies the
document's media type — for example `model/vnd.usda`,
`model/vnd.usdc`, `model/vnd.usdz+zip`, `image/png`. This specification
defines no separate media-type attribute.

[Section 1.3](#13-versioning) governs Version assignment, compatibility,
and default selection.

### 4.3. Schema Plugin Groups

A Schema Plugin Group holds the files of one codeless schema plugin. Its Group
name is `usdschemaplugingroup` (singular), and its collection name is
`usdschemaplugingroups`. It has no specific extension attributes.

The Producer MUST set the Group's [`name`][xRegistry name] to the plugin
declaration's nonempty `Name` under [Section 4.5.4](#454-usd-plugin-manifest).
Every retained manifest Version in that Group MUST declare that same name.
The Producer MUST use a new Group for a renamed plugin. The Group's
`usdschemaplugingroupid` MUST be the symbolic ID assigned to that name
under [Section 5.1.1](#511-the-symbolic-identifier-construction). An
implementation MUST reject a Group whose ID does not match that assignment.

A Schema Plugin Group SHOULD contain exactly two `usdasset` Resources.
The `assetkind` of one default Version is `SchemaPlugin` and that of the
other is `GeneratedSchema`. The Consumer needs both documents to register
the schema.

### 4.4. Schema Plugin Resources

The Resource inside Schema Plugin Groups is also named `usdasset`, with
collection name `usdassets`. It is the same Resource type as in
[Section 4.2](#42-usd-asset-resources). Plugin manifests and generated schemas
use that type's attributes and its retrieval, versioning and verification
rules.

For each document, the Producer MUST set the following Version attributes:

| Document | `assetidentifier` | `assetkind` | `format` |
| --- | --- | --- | --- |
| Plugin manifest | `plugInfo.json` | `SchemaPlugin` | `USD-PlugInfo/1.0` |
| Generated schema | `generatedSchema.usda` | `GeneratedSchema` | `USD-GeneratedSchema/1.0` |

In a Schema Plugin Group, the Producer takes `assetidentifier` directly
from the table and chooses the document's storage path independently.
The Producer derives the Resource's `usdassetid` under
[Section 5.1](#51-asset-identifiers-and-xids) and sets the Version's `name`
under [Section 4.2](#42-usd-asset-resources).

`rootlayer` is not defined for Schema Plugin Groups. The Producer MUST NOT
assign `assetkind: "RootLayer"` to any Version in such a Group, including
a nondefault Version.

### 4.5. Formats

An OpenUSD Artifact Registry MUST recognize the following values of the
Version's [Core `format` attribute][xRegistry format].
Implementations MAY define extension format
identifiers for other artifact classes, but MUST NOT use the identifiers below
for any document that is not conformant with the corresponding specification.

`format` describes the document, while `assetkind` describes the artifact's
role. For example, a `SubLayer`, a `Reference`, and a `Payload` can all use
the same `OpenUSD/1.0` layer format. A `Reference` might instead point to a
package or a MaterialX document.

The [model](model.json) requires `format`, enables format and compatibility
validation, and disables [strict validation][Core strict validation].
In API view, the Registry reports the Version's
[`formatvalidated`][Core format result] status. When the Resource's Meta
declares `compatibility`, the Registry also reports
[`compatibilityvalidated`][Core compatibility result]. Core defines when
each status requires a reason. A `false` status means the Registry did
not perform the check, not that the Version failed it.

#### 4.5.1. USD Layer

- Format identifier: `OpenUSD/1.0`
- Document: a conforming [OpenUSD layer][OpenUSD layer formats] using USDA
  text or Crate binary. The generic `.usd` extension can name either.
- This draft recommends media types by extension. `contenttype` SHOULD be
  `model/vnd.usda` for `.usda`, `model/vnd.usdc` for `.usdc`, or
  `model/vnd.usd` for the generic `.usd` form.

#### 4.5.2. USD Package

- Format identifier: `USDZ/1.0`
- Document: a `.usdz` package conformant with the
  [USDZ specification][USDZ].
- `contenttype` SHOULD be `model/vnd.usdz+zip`.
- [Section 5.2](#52-the-dependency-closure) defines how the Consumer
  resolves package-relative identifiers such as `pkg.usdz[textures/albedo.png]`.

#### 4.5.3. MaterialX Document

- Format identifier: `MaterialX/1.39`
- Document: a MaterialX document (`.mtlx`) conformant with
  [MaterialX 1.39][MaterialX].
- Core's [`contenttype` rules][xRegistry contenttype] apply. This draft
  does not recommend a media type for MaterialX.

#### 4.5.4. USD Plugin Manifest

- Format identifier: `USD-PlugInfo/1.0`
- Document: a USD [`plugInfo.json` plugin manifest][OpenUSD plugins].
- For this Registry profile, the manifest MUST declare exactly one codeless
  plugin with a nonempty `Name`. The declaration is either a top-level
  object without `Plugins` or `Includes`, or the sole member of `Plugins`.
  The manifest MUST NOT request registration through nonempty `Includes`.
  OpenUSD governs the manifest grammar; these restrictions apply to a Schema
  Plugin Group.
- The declaration's `Name` supplies the Group's plugin name under
  [Section 4.3](#43-schema-plugin-groups).

#### 4.5.5. USD Generated Schema

- Format identifier: `USD-GeneratedSchema/1.0`
- Document: a USD `generatedSchema.usda` carrying
  [codeless schema definitions][OpenUSD schemas].
- Although a generated schema is syntactically a USD layer, a Producer MUST
  publish it with this format identifier rather than `OpenUSD/1.0`, because it
  is registered rather than composed.

#### 4.5.6. Opaque

- Format identifier: `Opaque/1.0`
- Document: any artifact whose internal structure this specification does not
  describe — textures, volume caches, geometry caches, sidecar manifests.
- `contenttype` distinguishes these artifacts. The Registry recognizes
  `Opaque/1.0` but MUST NOT attempt to validate its contents. In API view
  it reports `formatvalidated: false` and explains the unchecked format
  in `formatvalidatedreason`. When compatibility validation applies, the
  Registry also reports `compatibilityvalidated: false` and its reason.

## 5. Relationships and Cross-References

### 5.1. Asset Identifiers and `xid`s

Core defines [`xid`](../../../core/spec.md#xid-attribute) and the
[entity ID rules](../../../core/spec.md#singularid-id-attribute).

A USD [asset identifier](#222-asset-identifier) and an `xid` follow
different grammars. For example, the asset-path value `./pump.usda` in
`@./pump.usda@` is not an `xid`. The slash in `textures/albedo.png` is
not a legal character in a Core entity ID.

The Producer derives a candidate Registry identifier from the authoritative
`assetidentifier` using a bounded, one-way construction and assigns a stable
identifier within the containing Group:

> In an Asset Container Group, the Producer MUST set each Version's
> `assetidentifier` to the Group-relative normalized asset identifier. A
> Schema Plugin Group uses the fixed values in
> [Section 4.4](#44-schema-plugin-resources) instead. In either Group,
> `usdassetid` MUST be the **assigned symbolic identifier** of that
> `assetidentifier` (Section 5.1.1). Core forms
> the `xid` under the containing Group. In an Asset Container Group the path is
> `/usdassetgroups/<usdassetgroupid>/usdassets/<usdassetid>`; in a Schema
> Plugin Group it is
> `/usdschemaplugingroups/<usdschemaplugingroupid>/usdassets/<usdassetid>`.
> The Version's REQUIRED `assetidentifier` is authoritative. An
> implementation MUST NOT recover an asset identifier by attempting to
> invert the construction.

#### 5.1.1. The Symbolic Identifier Construction

A symbolic candidate is a dot-separated token derived from a source string.
Its alphabet, `A-Z a-z 0-9 _ . -`, is a strict subset of the characters
xRegistry permits in an ID. A deployment that uses IDs in shell arguments
or file names still applies the escaping and path rules of its environment.
See the [file-system representation][xRegistry primer].

1. The construction splits the source into an *authority* and a *path*.
   For an absolute URI with an authority, it uses the host, any port, and
   URI path segments split on `/`. It ignores the scheme, userinfo, query
   and fragment. For a URN, the authority is empty and the construction
   splits the URN on `:`. Otherwise, the authority is empty and the
   construction splits the source on `/`.
2. The host's `.`-separated labels are reversed (`contoso.org` becomes `org`,
   `contoso`). A port, when present, is appended as a further label.
3. The construction percent-decodes each path segment and discards empty
   segments.
4. It replaces each run of characters outside `A-Z a-z 0-9 _ . -` in a
   label with one `-`, collapses runs of `-` and runs of `.`, and strips
   leading and trailing `-` and `.`. It discards empty labels and
   preserves letter case.
5. It joins the surviving labels with `.`. If no label survives, the
   identifier is `_`.
6. If the result exceeds 128 characters, the construction drops trailing
   labels, but not the first, until the base fits in 119 characters. If
   the first label alone exceeds 119 characters, the construction keeps
   its first 119 characters and strips trailing `-` or `.`. It appends the
   disambiguator of step 7.
7. The disambiguator is `.` followed by the first eight lower-case hexadecimal
   characters of the SHA-256 of the UTF-8 encoding of the **exact source
   string**. The disambiguator is a function of the identifier, not of any
   document, so it does not change when a new Version is written.

**Candidate and sole fallback.** `C` is the candidate above, including a
suffix only when step 6 needs shortening. Results of at most 128 characters
MUST remain unchanged as `C`. A Producer MUST NOT unconditionally suffix them.

`F` is the sole collision fallback. It uses the same normalized source
labels from steps 1-5, reduced by the step-6 dropping/truncation rules to at
most 119 characters before adding the suffix.

The suffix space is reserved whenever a suffix is needed, including
collision-only results of 120 through 128 characters.

An implementation MUST NOT split a normalized label again at its
literal dots. An already shortened candidate has no additional fallback:
`F` equals `C`, not `C` with another suffix.

For a Resource, the source is the normalized `assetidentifier` shared by
its Versions. The hash input is not a decoded path, extracted package
member, canonicalized URI, document, or candidate ID. For a symbolically
named Group, the source is its exact mandatory `name`.
[Section 4.1](#41-asset-container-groups) governs legal Core container IDs.

**Stable assignment.** The policy is deterministic for a fixed sibling state,
not for a source string alone. Sibling state includes published bindings and
explicit reservations for other sources in the same collection and transaction.
Core ID collisions are compared case-insensitively. Source strings are compared
exactly, without case folding or another decoding step.

1. A Producer MUST retain an existing binding for the same exact source,
   even if the sibling that caused the collision is later deleted. It MUST NOT
   rename an existing entity to make room, and MUST NOT rebind an existing ID
   to another source.

   An existing source-to-ID binding remains stable across Versions and
   restarts.
   A retained symbolic binding MUST use that source's exact `C`
   or `F`. A Producer MUST reject inconsistent bindings rather than repair them
   by renaming.

   When a Producer retargets a one-hop alias, the new target's Versions
   MUST have the same exact `assetidentifier` as the prior target's Versions.
2. For a source without an existing binding, the Producer reserves `C`
   if it does not collide. Otherwise the Producer reserves `F` if it is
   distinct and does not collide. The Producer supplies explicit
   reservations for the publication. The publishing implementation MUST check
   the final reservations and prior bindings atomically and MUST reject
   duplicate exact-source bindings in the same collection. JSON member
   enumeration order is not a tie-breaker. Publication order can determine
   which source first owns `C`, but MUST NOT reshuffle already published IDs.
3. A Producer MUST reject the assignment if the sole fallback also collides.
   It MUST NOT append another suffix, overwrite a sibling, or choose a random
   discriminator. Eight hexadecimal characters are a finite discriminator,
   not a uniqueness guarantee. A concurrent reservation conflict requires a
   new consistent sibling state, not an overwrite.

These rules constrain the publication result. They do not define a
reservation exchange or a new binding error code.

For example, each row below starts with the stated sibling bindings:

| Source | Existing `id -> exact source` | Candidate `C` | Assigned ID or outcome |
|---|---|---|---|
| `a/b` | none | `a.b` | `a.b` |
| `a.b` | `a.b -> a/b` | `a.b` | `a.b.2e7336dc` |
| `a/b` | `a.b -> a.b` | `a.b` | `a.b.c14cddc0` |
| `pump` | `Pump -> Pump` | `pump` | `pump.0b203c46` |
| `a.b` | `a.b.2e7336dc -> a.b` | `a.b` | `a.b.2e7336dc` (retained) |
| `a.b` | `a.b -> a/b; a.b.2e7336dc -> a.b.2e7336dc` | `a.b` | reject |

The last row is a secondary collision with another source's ordinary candidate.
It requires no hash collision. For a collision-only source consisting of 120
copies of `a`, `F` is 119 copies of `a` followed by `.2f3d3354`, not a
129-character ID. For 128 copies it is 119 copies followed by `.6836cf13`,
not a 137-character ID. Without a collision those 120- and 128-character
candidates remain unchanged.

Actual hash-prefix collisions also exist. The exact sources
`https://example.test/asset?i=184995` and
`https://example.test/asset?i=191756` both have `C` equal to
`test.example.asset` and `F` equal to `test.example.asset.df41192b`. If `C`
belongs to another source and the first source already owns `F`, the second
assignment MUST fail.

**Bounded forward resolution.** For each normalized identifier, the
Consumer MUST probe at most two distinct candidate Resource locations in
one selected Group and consistent Registry context. The bound counts
candidates, not the reads needed to establish a candidate's identity.
[Section 5.2](#52-the-dependency-closure) gives the lookup order for
package members.

1. The Consumer derives the Group-relative identifier from the authored
   identifier and its layer context under [Section 2.2.2](#222-asset-identifier)
   and computes `C`. It can compute `F` at the same time. It reads the
   Resource metadata at `C` using the selected binding, for example HTTP
   `$details`. It does not infer a retrieval location from the source string.
2. For a present Resource the Consumer MUST verify that `usdassetid`
   matches the addressed ID exactly, including case. For an alias, this
   is the alias's ID. The Consumer MUST compare the selected default
   Version's nonempty, normalized `assetidentifier` exactly with the
   requested identifier. Only a match establishes identity.

   In API view, the Consumer can use the default Version's attributes on
   the Resource. In [document view][xRegistry doc], the Consumer uses
   Meta's [`defaultversionid`][Core default ID] and the corresponding
   Version. Core excludes the target's attributes from an alias in
   document view. In that case the Consumer needs authorized access to
   the [one-hop target][Core cross-reference] to check its default Version.
   If the Consumer cannot verify the addressed ID or obtain a valid
   `assetidentifier` for the default Version, it stops with a resolution
   failure. A minimal alias alone establishes neither absence nor an
   invalid representation.
3. The Consumer MUST NOT probe `F` unless it differs from `C` and the
   Consumer has confirmed that `C` is absent or that well-formed identity
   metadata at `C` describes a different source. In either case the
   Consumer checks a distinct `F` once, using the same identity checks.
   A retained fallback can outlive its original competitor.
   For example, a sibling with ID `Pump` collides with candidate `pump` at
   assignment, but does not match a case-sensitive lookup of `pump`. The
   Consumer can probe `F` after confirming that `pump` is absent, not
   after receiving `Pump` in response to a read of `pump`.
4. If all permitted probes establish absence or a different source, the
   requested Resource is absent. An already shortened source has just
   one distinct location. A Consumer MUST NOT try a third suffix or report
   a match from an incomplete search. It MUST NOT
   treat authorization, transport, malformed metadata, incomplete reads, or
   exhausted limits as absence.

**Figure 1 — Bounded symbolic-identifier lookup.** This diagram is an
informative summary of the preceding algorithm. Established absence can lead
to the sole fallback. Acquisition or validation errors do not.

```mermaid
flowchart TD
  Start["Normalize in selected Group;<br/>compute candidate C"] --> Read["Read metadata at current candidate"]
  Read --> Result{"Read result"}
  Result -- "authorization, transport or limit error" --> Error["Resolution error"]
  Result -- "absent" --> Next{"F distinct and not yet tried?"}
  Result -- "metadata" --> Check["Check addressed ID and default Version's assetidentifier"]
  Check -- "exact identity match" --> Identity["Identity established"]
  Check -- "well-formed different identity" --> Next
  Check -- "invalid metadata or identity unavailable" --> Error
  Next -- "yes: probe F once" --> Read
  Next -- "no" --> Missing["Requested Resource absent"]
  Identity --> Retrieve["Retrieve document;<br/>verify declared digest, if present"]
```

Consumers MUST apply finite limits to source bytes, total metadata bytes,
and parsing work over the lookup, including both candidate locations when
used. Consumers MUST support cancellation. Neither a cancelled lookup nor
one that exceeds a limit establishes absence.

When metadata acquisition is needed, it MUST be explicitly authorized for the
selected Registry context. Computing a candidate does not implicitly acquire
metadata or an artifact.

Artifact retrieval follows successful identity resolution and the applicable
authorization and integrity rules. For a symbolically named Group, the
analogous bounded lookup compares the Group's exact `name`. A legal Core
container ID has only its verbatim location.

The construction is lossy, so only the forward direction is defined:

| Direction | Operation |
|---|---|
| Normalized identifier → Registry location | Probe `C` and, if permitted, `F` under `/usdassetgroups/<usdassetgroupid>/usdassets/`. Check the addressed ID and the default Version's `assetidentifier`. |
| `usdassetid` → asset identifier | Read the selected Version's `assetidentifier`. |

For example, in `fabrikam.plant-01` the layer and search context use the
Group root. Each candidate is free and none of the sources has an existing
binding. In the last row only the member is published, not its package.

| Authored | Version `assetidentifier` | Resource `usdassetid` | Version `name` |
|---|---|---|---|
| `@./pump.usda@` | `pump.usda` | `pump.usda` | `pump.usda` |
| `@textures/albedo.png@` | `textures/albedo.png` | `textures.albedo.png` | `textures/albedo.png` |
| `@pkg.usdz[tex/a.png]@` | `pkg.usdz[tex/a.png]` | `pkg.usdz-tex.a.png` | `pkg.usdz[tex/a.png]` |

Conflating the identifier with the ID would break relative resolution. For
example, a local cache that preserves the authored layout lets `@./pump.usda@`
resolve from the sibling layer; naming the file by `usdassetid` instead does
not preserve that layout in general. This approach assumes that each cached
identifier can be mapped to a supported relative path confined to the cache.
An absolute URI or a package-relative selector is not a literal cache path;
the applicable resolver or USDZ package rules interpret it.

### 5.2. The Dependency Closure

An Asset Container Group contains the single current root defined in
[Section 4.2](#42-usd-asset-resources). The Group SHOULD also describe
every artifact transitively reachable from that root, including sublayers,
references, payloads, textures, MaterialX documents, and volumes. A Consumer
can retrieve their bytes from another location when necessary.

Where `dependson` is present it MUST be consistent with that closure: every
identifier it lists MUST resolve, by `assetidentifier`, to a `usdasset` in the
same Group. The entries describe one Version's direct references and do not
pin the target Versions. Unversioned document reads still use Core's default
Version for each selected Resource; this does not establish a consistent
snapshot across those Resources.

A package satisfies the closure for the members it contains. If a Producer
supplies `dependson` for an embedded member without a separate Resource,
it MUST list the package identifier. For example, `@pkg.usdz[tex/a.png]@`
contributes `pkg.usdz` when only the package is published. The authored
reference retains the member selector. A separately published member
without its package is an ordinary dependency.

For a [package-relative identifier][USDZ selectors], the Consumer MUST
apply the following procedure:

1. The Consumer retains the entire member selector and looks up the
   outermost package identifier under
   [Section 5.1.1](#511-the-symbolic-identifier-construction).
2. If the package Resource matches, it takes precedence over any separately
   published member. The Consumer retrieves the selected Version's bytes,
   verifies any declared digest under [Section 4.2](#42-usd-asset-resources),
   then applies the selector under [USDZ][USDZ]. For example, in
   `set.usdz[area.usdz[tex/a.png]]` the Consumer opens `area.usdz` inside
   `set.usdz` and reads `tex/a.png` inside `area.usdz`. Failure to retrieve
   or verify the package or locate the member ends resolution.
3. Only confirmed absence of the package Resource permits a lookup of the
   full normalized member identifier as a separate Resource. That lookup
   has its own two-candidate bound. If the member is also absent, the
   reference is unresolved.

Thus, resolving one member reference requires at most four candidate
Resource locations, regardless of selector nesting. Neither a failed
read nor an unresolved alias permits a separate member lookup.

Some composition arcs are not discoverable by inspecting the artifacts. A
Producer can compose a scene by authoring references at runtime, in which case
no stored layer contains the corresponding `@...@` string. Where `dependson`
records those references, it is authoritative for them. Scanning the stored
documents alone cannot establish closure for references authored at runtime.

### 5.3. Federation

A Registry need not host every artifact it describes. A Producer can set
a Version's [`usdasseturl`][xRegistry external document] to an external
document URI. The Registry does not import the remote Resource's metadata
or Versions.

A Resource's Meta entity can carry [`xref`][xRegistry xref] for a local
alias under Core's cross-reference rules. For source selection across
Registries, see [Federation discovery][Federation selection],
[Registry identity][Federation identity], and [read operations][Federation reads].

The identifier rules of [Section 5.1](#51-asset-identifiers-and-xids) let a
plant-level registry describe a turbine supplied by a vendor and delegate
the bytes to the vendor's own registry. It does so without copying the vendor's
content, and without either party re-authoring the scene. The authored
`@turbine.usda@` resolves to the same `assetidentifier` in both registries, and
only the hosting changes.

Consequently:

- An `assetidentifier` MUST be stable across federated registries. A federating
  registry MUST NOT rewrite the identifiers of artifacts it delegates, because
  a rewritten identifier no longer matches the normalized reference.
- A `dependson` entry is satisfied by a matching Resource in the same Group
  that describes the delegated artifact. The closure rule in
  [Section 5.2](#52-the-dependency-closure) does not require that Resource to
  host the bytes. Access to the Group does not itself authorize retrieval from
  the external host.
- The delegating Registry supplies a Version's `digest` only if it has
  verified the bytes at that Version's `usdasseturl`. If the bytes later
  change, the Consumer applies the
  [digest check in Section 4.2](#42-usd-asset-resources).

After selecting the Resource and Version, the Consumer follows the Version's
`usdasseturl`, subject to authorization, to retrieve the delegated bytes.
Selecting a Registry as a federation source instead uses the federation
[read rules][Federation reads]. Neither operation follows a chain of local
`xref`s. A Consumer MAY stop once the requested artifact resolves.

### 5.4. Asset Resolution

The Registry is an addressable asset resolver backend under Sections
[5.1](#51-asset-identifiers-and-xids) through [5.3](#53-federation).

The Consumer's resolver plugin normalizes an authored identifier in its
container context under [Section 2.2.2](#222-asset-identifier). It looks
up the package first for a [member reference](#52-the-dependency-closure).
For each lookup, the plugin probes `C` and, only on confirmed absence or
a well-formed different source at `C`, a distinct `F`. It checks the
addressed ID and the default Version's `assetidentifier` under
[Section 5.1.1](#511-the-symbolic-identifier-construction) before retrieving
the [selected Version's bytes](#14-document-store). The plugin does not
need to enumerate siblings or invert an ID.

A Consumer composing a scene from a Registry SHOULD perform the following
activities. The Consumer MAY prefetch artifacts before it finishes checking
the dependency closure.

- The Consumer identifies the current root under
  [Sections 4.1](#41-asset-container-groups) and [4.2](#42-usd-asset-resources).
- The Consumer checks dependencies in the stored documents and
  `dependson` metadata. It verifies closure completeness when those
  inputs cover all references used in composition. Scanning stored
  documents alone does not verify references authored at runtime.
- The Consumer retrieves each artifact. If the selected Version declares
  `digest`, the Consumer MUST verify the retrieved bytes against it
  before using the artifact.
- If composing from a local cache, the Consumer preserves the authored
  layout using paths the cache can safely represent. For other
  identifiers, it uses the applicable resolver rather than treating the
  identifier as a path.
- The Consumer opens the root layer.

### 5.5. OpenUSD Registry to Schema Registry

This section is informative.

A generated schema declares USD prim types. Where the same types are also
described in an xRegistry [Schema Registry][xRegistry Schema], they can be
cross-referenced through deployment-defined metadata, such as a `links`
entry or another extension attribute on the `usdasset`. For example, the
types might be derived from a data model published there. This specification
does not define a `links` attribute or an interoperable lookup for it.

This specification does not require such a correspondence to exist. A codeless
schema plugin is self-sufficient: a Consumer registers it and reads the scene.

### 5.6. OpenUSD Registry to Endpoint Registry

This section is informative.

A USD scene is often static geometry whose attributes are driven by live data
at runtime. Where that data is delivered by an endpoint managed by an xRegistry
[Endpoint Registry][xRegistry Endpoint], a deployment can correlate the two
to help a Consumer find the data that drives the scene. This specification
defines no correlation or discovery mechanism.

## 6. Security

Deployments define authorization levels and choose authentication and API
protection mechanisms suited to their application domain and environment.
Examples include OAuth 2.0, OpenID Connect, and API keys.

Users can be granted access to particular `usdassetgroup` and
`usdschemaplugingroup` Groups and their artifacts. For an Asset Container
Group, this covers the artifacts needed to compose one scene unit.

Operators face three domain-specific risks:

- **Artifacts are intellectual property.** A USD layer is engineering data:
  geometry, tolerances, materials, and plant topology. Read access can disclose
  that data even when write access is restricted.
- **A digest is integrity, not authenticity.** Verifying a `digest` proves the
  bytes match what the registry described. It does not establish who authored
  the artifact. Deployments needing provenance SHOULD carry a signature
  alongside, out of band of this specification.
- **Composition can follow external references.** A Consumer that opens a
  retrieved root layer will follow its composition arcs, and a maliciously
  authored layer can direct a resolver at unintended locations. A Consumer
  SHOULD confine resolution to the Registry, its declared document URLs, and
  its configured federation sources, rather than allowing arbitrary
  resolution from authored strings.

---

OpenUSD references in this draft use release v26.11.1.

[OpenUSD]: https://github.com/PixarAnimationStudios/OpenUSD/tree/96c1989167d2aaab5bd34627f32a321a6b79866b
[asset path]: https://github.com/PixarAnimationStudios/OpenUSD/blob/96c1989167d2aaab5bd34627f32a321a6b79866b/pxr/usd/sdf/assetPath.h#L173-L206
[USDA asset syntax]: https://github.com/PixarAnimationStudios/OpenUSD/blob/96c1989167d2aaab5bd34627f32a321a6b79866b/docs/glossary.rst#L233-L239
[OpenUSD search paths]: https://github.com/PixarAnimationStudios/OpenUSD/blob/96c1989167d2aaab5bd34627f32a321a6b79866b/pxr/usd/ar/defaultResolver.cpp#L35-L50
[USDZ selectors]: https://github.com/PixarAnimationStudios/OpenUSD/blob/96c1989167d2aaab5bd34627f32a321a6b79866b/docs/spec_usdz.rst#L279-L288
[OpenUSD layer anchor]: https://github.com/PixarAnimationStudios/OpenUSD/blob/96c1989167d2aaab5bd34627f32a321a6b79866b/pxr/usd/sdf/layerUtils.h#L23-L36
[OpenUSD layer formats]: https://github.com/PixarAnimationStudios/OpenUSD/blob/96c1989167d2aaab5bd34627f32a321a6b79866b/docs/usdfaq.rst#L84-L113
[OpenUSD plugins]: https://github.com/PixarAnimationStudios/OpenUSD/blob/96c1989167d2aaab5bd34627f32a321a6b79866b/pxr/base/plug/registry.h#L86-L148
[OpenUSD schemas]: https://github.com/PixarAnimationStudios/OpenUSD/blob/96c1989167d2aaab5bd34627f32a321a6b79866b/docs/tut_generating_new_schema.rst#L473-L489
[USDZ]: https://github.com/PixarAnimationStudios/OpenUSD/blob/96c1989167d2aaab5bd34627f32a321a6b79866b/docs/spec_usdz.rst
[MaterialX]: https://materialx.org/Specification.html
[xRegistry Core]: https://xregistry.io/xreg/xregistryspecs/core-v1/docs/spec.html
[xRegistry attributes]: ../../../core/spec.md#notational-conventions
[xRegistry name]: ../../../core/spec.md#name-attribute
[xRegistry ancestorid]: ../../../core/spec.md#ancestorid-attribute
[xRegistry versionmode]: ../../../core/model.md#groupsstringresourcesstringversionmode
[xRegistry format]: ../../../core/spec.md#format-attribute
[xRegistry documenturl]: ../../../core/spec.md#documenturl-attribute
[xRegistry external document]: ../../../core/spec.md#resourceurl-attribute
[xRegistry doc]: ../../../core/spec.md#doc-flag
[xRegistry inline]: ../../../core/spec.md#inline-flag
[Core default ID]: ../../../core/spec.md#defaultversionid-attribute
[Core cross-reference]: ../../../core/spec.md#cross-referencing-resources
[Core strict validation]: ../../../core/model.md#groupsstringresourcesstringstrictvalidation
[Core format result]: ../../../core/spec.md#formatvalidated-attribute
[Core compatibility result]: ../../../core/spec.md#compatibilityvalidated-attribute
[HTTP Version GET]: ../../../core/http.md#get-groupsgidresourcesridversionsvid
[OPC UA location]: ../../bindings/opcua.md#42-resolving-xregistry-xids-to-opc-ua-nodes
[OPC UA documents]: ../../bindings/opcua.md#510-resource-metadata-and-resource-documents
[xRegistry contenttype]: ../../../core/spec.md#contenttype-attribute
[xRegistry HTTP contenttype]: ../../../core/http.md#contenttype-attribute
[xRegistry primer]: https://xregistry.io/xreg/xregistryspecs/core-v1/docs/primer.html
[xRegistry Endpoint]: https://xregistry.io/xreg/xregistryspecs/endpoint-v1/docs/spec.html
[xRegistry Message]: https://xregistry.io/xreg/xregistryspecs/message-v1/docs/spec.html
[xRegistry Schema]: https://xregistry.io/xreg/xregistryspecs/schema-v1/docs/spec.html
[xRegistry self]: https://xregistry.io/xreg/xregistryspecs/core-v1/docs/spec.html#self-attribute
[xRegistry compatibility]: https://xregistry.io/xreg/xregistryspecs/core-v1/docs/spec.html#compatibility-attribute
[xRegistry compatibility violation]: ../../../core/spec.md#compatibility_violation
[xRegistry version-ids]: https://xregistry.io/xreg/xregistryspecs/core-v1/docs/spec.html#version-ids
[xRegistry hasdocument]: ../../../core/model.md#groupsstringresourcesstringhasdocument
[xRegistry default version]: ../../../core/spec.md#default-version-of-a-resource
[xRegistry resource metadata and document]: ../../../core/spec.md#resource-metadata-vs-resource-document
[xRegistry xref]: https://xregistry.io/xreg/xregistryspecs/core-v1/docs/spec.html#xref-attribute
[Federation]: ../../federation/spec.md
[Federation selection]: ../../federation/spec.md#discovery-and-binding-selection
[Federation identity]: ../../federation/spec.md#identity-and-references
[Federation reads]: ../../federation/spec.md#read-operations
