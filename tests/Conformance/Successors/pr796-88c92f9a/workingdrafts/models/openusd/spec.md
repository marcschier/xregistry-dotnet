# OpenUSD Artifact Registry Service - Version 1.0-rc4

<!-- words: OpenUSD usd usda usdc usdz usdi AOUSD MaterialX mtlx OpenVDB -->
<!-- words: Alembic Omniverse prim prims sublayer sublayers subLayers -->
<!-- words: payload payloads referenced resolver resolvers usdasset -->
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
<!-- words: userinfo affordance documenturl ancestorid -->
<!-- words: pxr rst sdf subpaths assetpath layerutils csv hh -->
<!-- words: ximportresources versionmode strictvalidation -->
<!-- words: validatecompatibility validateformat -->
<!-- words: academysoftwarefoundation pixaranimationstudios -->

## Abstract

This specification defines an OpenUSD Artifact Registry extension to the
xRegistry document format and API [specification][xRegistry Core]. An OpenUSD
Artifact Registry allows for the storage, management, discovery and federation
of [OpenUSD][OpenUSD] (Universal Scene Description) artifacts — the layers,
packages, textures, MaterialX documents, volumes and schema plugins that a
Consumer needs to compose and render a USD stage.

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
    - [5.7. Descriptor Provisioning](#57-descriptor-provisioning)
  - [6. Security](#6-security)

## 1. Overview

An OpenUSD Artifact Registry provides a repository for managing the artifacts
that make up an [OpenUSD][OpenUSD] scene: **layers** (`.usda`, `.usdc`,
`.usd`), **packages** (`.usdz`), the **textures**, **MaterialX** documents and
**volumes** those layers reference, and the **schema plugins** that teach a
Consumer about vendor-defined prim types.

USD itself deliberately says nothing about where assets live. A layer refers
to another asset by an **asset identifier** (for example, `@./pump.usda@`
in a text layer) and delegates the job of turning that value into
retrievable bytes to an **asset resolver**. Every deployment therefore invents
its own answer: a file share, an object store, a version-control checkout, a
vendor asset service. Those answers do not interoperate, and none of them
carries the metadata a Consumer needs to know *whether it has
everything*, *whether the bytes are intact*, or *which revision it is looking
at*.

An OpenUSD Artifact Registry describes which artifacts make up a scene,
lets Consumers verify retrieved bytes and find revisions and their lineage,
and can point to artifacts hosted by another Registry. A Consumer can
retrieve an artifact by its document URL without knowing xRegistry.
An asset resolver can map authored paths to those URLs without changing
the scene.

### 1.1. Artifacts and Asset Containers

A **USD artifact** is a single retrievable document: one layer, one package,
one texture, one MaterialX document, one plugin manifest.

Artifacts are not useful in isolation. A stage is opened against a single
**root layer**, and that root layer pulls in others through composition arcs
(sublayers, references, payloads) which in turn reference textures and
materials. The transitive set is the **dependency closure**, and a Consumer
that is missing any member of it cannot compose the scene correctly: USD will
either fail to open the layer or, worse, compose a scene with silently missing
opinions.

This specification therefore groups artifacts by **asset container**: a named
collection holding a root layer together with everything reachable from it.
The asset container is the unit a Publisher curates, a Consumer retrieves, and
an authorization policy protects.

### 1.2. Relationship to Other xRegistry Specs

An OpenUSD Artifact Registry is complementary to the xRegistry
[Schema][xRegistry Schema], [Endpoint][xRegistry Endpoint] and
[Message][xRegistry Message] registries:

- A schema plugin's generated schema declares USD prim types. Where those
  types are also described in an xRegistry Schema Registry, the two MAY be
  cross-referenced; see [Section 5.5](#55-openusd-registry-to-schema-registry).
- A scene whose attributes are driven by live data has that data delivered by
  some endpoint, which MAY be managed by an xRegistry Endpoint Registry; see
  [Section 5.6](#56-openusd-registry-to-endpoint-registry).

These cross-references are informative: an implementation MAY validate them,
but this specification does not require that all referents resolve.

An OPC UA binding for this model is outside the scope of this specification.

### 1.3. Versioning

A USD layer does not supply the Version's `versionid`. Core's
[Version IDs][xRegistry version-ids] govern assignment. The Version's
[`ancestorid`][xRegistry ancestorid] records lineage.

The **asset identifier binds to the Resource, not to the Version.** All
Versions of one `usdasset` Resource carry the same `assetidentifier` and
the Resource's `usdassetid`. Each Version has its own `versionid`. The
artifact bytes and the Version's `digest`, if present, can change without
changing references to that asset.

For the same reason a `usdassetid` MUST NOT be derived from the artifact's
bytes. A Resource is the umbrella over its Versions, so an id computed from a
document would change on every revision and split one logical artifact into a
new Resource each time. [Section 5.1](#51-asset-identifiers-and-xids)
defines the relationship between the asset identifier, the Resource ID
and the `xid`.

A Resource URL without a Version ID selects the Resource's
[default Version][xRegistry default Version], which need not be the newest.
[Section 4.2](#42-usd-asset-resources) describes Version selection and
when a change requires a new Resource.

### 1.4. Document Store

Core's [`hasdocument` aspect][xRegistry hasdocument] is `true` for
`usdasset` Resources. In API view the selected Version's
[`self`][xRegistry self] identifies its metadata and
[`documenturl`][xRegistry documenturl] identifies its artifact document.
For a locally stored document over [HTTP][xRegistry document views],
`documenturl` is the Version's URL without `$details`. For an external
document, `documenturl` is the Version's `usdasseturl` URI, which can
be a URN. In [Core document view][xRegistry doc], `self` is a pointer
within the response and `documenturl` is absent.

A USD asset resolver can use the artifact document URL without a change to
the authored scene. When the Registry serves a stored `.usdz` document, it
returns the package bytes, not an extracted member.

## 2. Notations and Terminology

### 2.1. Notational Conventions

The key words "MUST", "MUST NOT", "REQUIRED", "SHALL", "SHALL NOT", "SHOULD",
"SHOULD NOT", "RECOMMENDED", "MAY", and "OPTIONAL" in this document are to be
interpreted as described in [RFC 2119](https://tools.ietf.org/html/rfc2119).

If a write supplies an extension that the model does not permit at that
level, the Registry generates [`unknown_attribute`][xRegistry unknown attribute]
under [Core's extension rules][xRegistry extensions]. Core's
[Notational Conventions][xRegistry notation] govern permitted extensions
whose semantics the server does not know and known features that are
disabled or unsupported. [Section 4.5](#45-formats) covers validation
of the Version's format and compatibility.

In the pseudo JSON format snippets `?` means the preceding attribute is
OPTIONAL, `*` means the preceding attribute MAY appear zero or more times,
and `+` means the preceding attribute MUST appear at least once. The presence
of the `#` character means the remaining portion of the line is a comment.
Whitespace characters in the JSON snippets are used for readability and are
not normative.

### 2.2. Terminology

This specification defines the following terms:

#### 2.2.1. USD Asset

A **USD Asset Resource** (`usdasset`) holds the Versions of one logical
artifact. A **USD Asset Version** holds the metadata for one concrete
artifact document, such as a layer, package or plugin manifest. The
Publisher makes assets available. The Consumer retrieves assets or
composes a scene. In [Section 5.7](#57-descriptor-provisioning), the
Descriptor Publisher publishes Descriptors and the Producer emits
CloudEvents. One participant can perform several roles.

#### 2.2.2. Asset Identifier

An authored asset identifier is the [authored asset path][OpenUSD asset path]
of an OpenUSD reference. The [text syntax][OpenUSD asset] uses `@` or
`@@@` delimiters. Neither the delimiters nor text escaping are part of
the value.

OpenUSD's [layer anchoring][OpenUSD layer anchor] can depend on whether
a search path resolves. This mapping instead uses the Group's logical
layout. The Publisher assigning an `assetidentifier` and the Consumer
looking up a reference MUST derive the same identifier before any
Registry lookup. The following rules apply outside a package:

- For a path starting with `./` or `../`, the base is the directory of
  the referring layer in the Group, not its retrieval URL or cache location.
- For a bare search path outside a package, the base is the Group root.
- For either relative form, the result is the path from the Group root
  after removing `.` segments and resolving `..` against the preceding
  segment. A path that escapes the Group or yields an empty identifier is
  invalid. The Publisher MUST NOT publish it and the Consumer MUST stop
  lookup without probing the Registry.
- An absolute path or URI is an exact identifier in the selected Group,
  not an instruction to open that path or URI.

For a [package-relative path][USDZ paths], these rules apply to the
outer package path. The member selector, including any nested selectors,
remains part of the identifier.

For a reference authored inside a package, the Publisher and Consumer
resolve `./` and `../` relative to the referring layer within that
package. A missing member at an anchored path does not permit a search
outside the package. For a bare search path, both check the package
contents relative to the referring layer, then to the package's Default
Layer. The first existing member supplies the package-relative identifier.
Only if neither member exists does the Group-root rule apply. An unavailable
package does not establish that a member is absent.

For example, `@./pump.usda@` identifies `pump.usda` from a layer at the
Group root, `east/pump.usda` from `east/assembly.usda`, and
`west/pump.usda` from `west/assembly.usda`. In contrast, `@pump.usda@`
in `east/assembly.usda` identifies `pump.usda` at the Group root.

#### 2.2.3. Schema Plugin

A **schema plugin** is a set of files that declares USD prim types to a
Consumer at runtime. This specification is concerned with **codeless** schema
plugins, which require exactly two documents (a plugin manifest and a
generated schema) and no compiled code. A Consumer that retrieves and
registers both can browse and author a vendor's prim types with full fidelity
instead of degrading them to untyped prims.

### 2.3. Asset Container Group

An **Asset Container Group** is a container for the USD assets that make up one
composable unit: a root layer together with the sublayers, references,
payloads, textures, MaterialX documents and volumes reachable from it.

Unlike the Groups of some other xRegistry domains, an Asset Container Group is
**not** an arbitrary application-defined bucket. Its membership is determined by
composition: see [Section 5.2](#52-the-dependency-closure).

### 2.4. Schema Plugin Group

A **Schema Plugin Group** is a container for the files of exactly one codeless
USD schema plugin. The Group's `name` contains the plugin name verbatim.
The Registry assigns `usdschemaplugingroupid` from that name under
[Section 5.1.1](#511-the-symbolic-identifier-construction).

## 3. OpenUSD Registry Model

The authoritative xRegistry extension model of the OpenUSD Artifact Registry
resides in the [model.json](model.json) file.

For easy reference, the JSON serialization of an OpenUSD Artifact Registry
adheres to this form:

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
          "contenttype": "<STRING>", ?             # e.g. model/vnd.usda
          "format": "<STRING>",                    # see section 4.5
          "formatvalidated": <BOOLEAN>, ?
          "formatvalidatedreason": "<STRING>", ?
          "compatibilityvalidated": <BOOLEAN>, ?
          "compatibilityvalidatedreason": "<STRING>", ?

          "assetidentifier": "<STRING>",           # OpenUSD extension attributes
          "assetkind": "<STRING>",
          "dependson": [ "<STRING>" * ], ?
          "digest": "<STRING>", ?
          "digestalg": "<STRING>", ?

          "usdasseturl": "<URL>", ?
          "usdasset": <ANY>, ?                     # the artifact document
          "usdassetbase64": "<STRING>", ?
          "documenturl": "<URL>",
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
          "usdasseturl": "<URL>", ?
          "usdasset": <ANY>, ?
          "usdassetbase64": "<STRING>", ?
          "documenturl": "<URL>",

          "versions": { ... } ?
        } *
      } ?
    } *
  } ?
}
```

## 4. OpenUSD Registry

The OpenUSD Artifact Registry stores artifact documents and their Version
metadata.

Implementations of this specification MAY include additional extension
attributes, including the `*` attribute of type `any`.

Groups, Resources and Versions use the [Core attributes][xRegistry
attributes]. The following sections define the OpenUSD extensions.

### 4.1. Asset Container Groups

The Group (`<GROUP>`) name for asset containers is `usdassetgroup` (singular).
The plural, used as the collection name, is `usdassetgroups`.

An Asset Container Group is a collection of USD assets that together compose
one scene unit. Every USD asset (i.e. the `usdasset` Resource) MUST reside
inside either an Asset Container Group or a Schema Plugin Group.

For a legal [Core ID][xRegistry ID], the Registry MUST use the original
container identifier verbatim as `usdassetgroupid`. The Registry MUST
reject a case-insensitive collision for that ID. For any other container
identifier, the Registry MUST use the symbolic assignment in
[Section 5.1.1](#511-the-symbolic-identifier-construction).
An implementation MUST NOT treat the Group ID as a prefix for a member's
`assetidentifier`.

The Registry MUST set the Asset Container Group's
[`name`][xRegistry name] to the original container identifier verbatim.

An Asset Container Group has one extension attribute:

- `rootlayer` — OPTIONAL, type `string`. The `assetidentifier` of the
  root layer in the Group. [Section 4.2](#42-usd-asset-resources) defines
  the publication checks and [Section 5.4](#54-asset-resolution) defines
  how the Consumer selects the root.

In this example, one of the three Resources has a default Version with
`assetkind: RootLayer` and `assetidentifier: Plant.usda`. The Group's
`rootlayer` matches that identifier. The `usdassets` map is omitted.

```yaml
{
  "specversion": "1.0",
  # other xRegistry top-level attributes excluded for brevity

  "usdassetgroupsurl": "https://example.com/usdassetgroups",
  "usdassetgroupscount": 1,
  "usdassetgroups": {
    "fabrikam.plant-01": {
      "usdassetgroupid": "fabrikam.plant-01",
      "name": "fabrikam.plant-01",
      "rootlayer": "Plant.usda",
      # other xRegistry Group-level attributes excluded for brevity

      "usdassetsurl": "https://example.com/usdassetgroups/fabrikam.plant-01/usdassets",
      "usdassetscount": 3
    }
  }
}
```

### 4.2. USD Asset Resources

The Resource (`<RESOURCE>`) inside of Asset Container Groups is named
`usdasset`. The plural, used as the collection name, is `usdassets`. Any single
`usdasset` is a container for one or more `versions`, each of which holds one
concrete artifact document.

The Registry MUST assign the Resource's `usdassetid` from the exact
`assetidentifier` shared by its Versions under
[Section 5.1](#51-asset-identifiers-and-xids). The Registry MUST set
each Version's [`name`][xRegistry name] to that `assetidentifier`
verbatim. In API view the [Resource][xRegistry Resource] exposes the
default Version's `name` and `assetidentifier`.

A USD Asset Version has the following extension attributes:

- `assetidentifier` — REQUIRED, type `string`. For a referenced artifact,
  the Publisher MUST derive this value from the authored asset path under
  [Section 2.2.2](#222-asset-identifier). For an artifact without an
  authored reference, such as a root layer or schema plugin file, the
  Publisher MUST supply the artifact's nonempty logical path in the Group.

- **`assetkind`** — REQUIRED, type `string`, one of `RootLayer`, `SubLayer`,
  `Reference`, `Payload`, `Texture`, `Package`, `MaterialX`, `Volume`,
  `SchemaPlugin`, `GeneratedSchema` or `Manifest`. It records the artifact's
  **role in the composition closure**, which is orthogonal to its document
  format: a `SubLayer` and a `Reference` are both USD layers.

    Before publishing an Asset Container Group for composition, the
    Publisher MUST verify that exactly one member Resource's default
    Version has `assetkind: RootLayer`. If the Group supplies `rootlayer`,
    the Publisher MUST also verify that the Group's `rootlayer` equals
    that default Version's `assetidentifier` exactly. If either check
    fails, the Publisher MUST NOT publish the Group for composition.
    A staged Group can be incomplete.

- `dependson` — OPTIONAL, type `array` of `string`. The Group-relative
  paths and absolute identifiers of the Version's direct dependencies
  in the same Group, in authored order.
  Each entry is an `assetidentifier` under
  [Section 2.2.2](#222-asset-identifier), not a Core `xid`. See
  [Section 5.2](#52-the-dependency-closure).

- `digest` — OPTIONAL, type `string`. The lower-case hexadecimal digest
  of the Version's exact document bytes. For a package it covers the
  package bytes. For a member published as a separate Resource it covers
  the extracted member bytes.

- `digestalg` — OPTIONAL, type `string`, one of `Sha256`, `Sha384` or
  `Sha512`. A Publisher that supplies a Version's `digest` MUST supply
  `digestalg`. If the selected Version has a `digest` and does not have a
  `digestalg` value under Core's [attribute rules][xRegistry values],
  the Consumer MUST use `Sha256` for verification. This applies to both
  omission and `null`. It is a Consumer rule, not a model default.
  If the Consumer receives an invalid `digestalg`, it MUST report invalid
  metadata and stop before verification. It MUST NOT use the artifact or
  substitute `Sha256`.

If a Version supplies a `digest`, the Consumer MUST compute the digest
over the retrieved bytes using the specified or defaulted algorithm and
compare it with the Version's `digest`. If the values differ, the Consumer
MUST NOT use the artifact. Without a `digest`, the Consumer does not
perform digest verification.

The Registry rejects a write with a value outside the
[strict enumeration][xRegistry strict] for `digestalg` or `assetkind`
under Core's [`invalid_attribute` rule][xRegistry invalid attribute].

The media type of the document is carried by the core
[`contenttype`][xRegistry contenttype] attribute on the Version when
present, for example `model/vnd.usda`,
`model/vnd.usdc`, `model/vnd.usdz+zip`, `image/png`. This specification
defines no separate media-type attribute.

When assigning a `versionid`, the Registry SHOULD use
[Core's default ID algorithm][xRegistry version-ids]. Under
[Core's default Version rules][xRegistry default Version], the Registry
MUST select the newest Version under [`versionmode`][xRegistry versionmode]
unless a client has made a Version sticky.

If the Resource's Meta entity specifies a
[`compatibility`][xRegistry compatibility] policy, the Resource's Versions
MUST conform to that policy. Core's
[`compatibilities` capability][xRegistry compatibilities] lists supported
combinations of `format` and `compatibility`. For each such combination,
the deployment MUST identify the format-specific rule and the data the
Registry compares.

If a change violates the policy, the Publisher MUST publish the changed
artifact as a new Resource. Within the same Group this requires a different
`assetidentifier`. [Section 4.5](#45-formats) defines the write outcomes.

### 4.3. Schema Plugin Groups

The Group name for schema plugins is `usdschemaplugingroup` (singular), with
collection name `usdschemaplugingroups`. The Schema Plugin Group does not have
any specific extension attributes.

For this mapping, the plugin name is the nonempty string at
`Plugins[0].Name` in the manifest Resource's default Version. This choice
is specific to the Registry, not a restriction on all
[OpenUSD manifests][OpenUSD plugins]. The Registry MUST set the Group's
[`name`][xRegistry name] to the plugin name verbatim and assign
`usdschemaplugingroupid` from that name under
[Section 5.1.1](#511-the-symbolic-identifier-construction).

A Schema Plugin Group SHOULD contain exactly two `usdasset` Resources: one
whose default Version has `assetkind: SchemaPlugin` and one whose default
Version has `assetkind: GeneratedSchema`.

Before publication for registration the Publisher MUST verify all of the
following. Before registration the Consumer MUST make the same checks:

- Exactly one Resource's default Version has `assetkind: SchemaPlugin`
  and exactly one has `assetkind: GeneratedSchema`.
- Both documents are available.
- The manifest supplies the plugin name, the Group's `name` matches it
  exactly and the Group ID is the ID assigned for that name.

If any check fails, the Publisher MUST NOT publish the Group for
registration and the Consumer MUST NOT register the schema. The Consumer
MUST NOT register the schema if either document is invalid. The Registry
does not apply the publication checks to ordinary writes to a staged Group.
[Section 4.5](#45-formats) still applies to those writes.

### 4.4. Schema Plugin Resources

The Resource inside of Schema Plugin Groups is also named `usdasset`, with
collection name `usdassets`. It is the **same Resource type** as in
[Section 4.2](#42-usd-asset-resources), with the same attributes and the same
identifier rules, because a plugin manifest and a generated schema are USD
artifacts like any other — they are retrieved the same way, versioned the same
way, and verified the same way. For Core `xref` processing, however, the
two Group types declare separate Resource model types in
[model.json](model.json). See [Section 5.3](#53-federation).
The following constraints on `assetkind` and `format` apply to every
Version in a Schema Plugin Group, not just the default Versions.

The `assetkind` of the plugin manifest MUST be `SchemaPlugin` and its `format`
MUST be `USD-PlugInfo/1.0`. The `assetkind` of the generated schema MUST be
`GeneratedSchema` and its `format` MUST be `USD-GeneratedSchema/1.0`.

`rootlayer` is not defined for Schema Plugin Groups, and a Schema Plugin Group
MUST NOT contain a `usdasset` whose `assetkind` is `RootLayer`: a schema plugin
is not composed, it is registered.

### 4.5. Formats

This specification refines the
[core specification's `format`](https://xregistry.io/xreg/xregistryspecs/core-v1/docs/spec.html#format-attribute)
for use in an OpenUSD Artifact Registry by defining the format identifiers such
a Registry MUST recognize. Implementations MAY define extension format
identifiers for other artifact classes, but MUST NOT use the identifiers below
for any document that is not conformant with the corresponding specification.

Both Resource models require `format` and enable
[format validation][xRegistry validateformat] and
[compatibility validation][xRegistry validatecompatibility] with
[`strictvalidation: false`][xRegistry strictvalidation].
When a write changes `meta.compatibility`, the Registry MUST recheck
all applicable Versions, including those the write does not modify.
If the Registry detects a violation, it MUST reject and undo the entire
write, including any policy change. Under
[Core Error Processing][xRegistry errors], the following errors are
RECOMMENDED:

- [`format_violation`][xRegistry format violation] for the Version that
  violates its format.
- [`compatibility_violation`][xRegistry compatibility violation] for the
  Resource whose Versions violate its compatibility policy.

For these models, the Registry includes
[`formatvalidated`][xRegistry formatvalidated] in each Version's API-view
metadata because `format` is REQUIRED and validation is enabled. This
mapping applies the presence conditions of Core's
[`compatibilityvalidated`][xRegistry compatibilityvalidated] attribute
before assigning a compatibility result.

| Check | Condition | Result |
| --- | --- | --- |
| Format | The Registry supports and successfully validates the document's format. | `formatvalidated: true`, without `formatvalidatedreason`. |
| Format | The format is unsupported, the Version references external bytes through `usdasseturl`, or the format is [opaque](#456-opaque). | `formatvalidated: false` with a nonempty `formatvalidatedreason`. |
| Compatibility | The Resource's Meta entity does not specify `compatibility`. | The Registry skips the check and omits `compatibilityvalidated` and `compatibilityvalidatedreason`. |
| Compatibility | A policy applies but the Registry did not check the format or does not support the strategy for that format. | `compatibilityvalidated: false` with a nonempty `compatibilityvalidatedreason`. |
| Compatibility | The Registry successfully validates the Version against the policy. | `compatibilityvalidated: true`, without `compatibilityvalidatedreason`. |

An unsupported strategy does not change the format result. A `false`
value means the Registry did not perform the check, not that the check
failed. [Core document view][xRegistry doc] omits all four fields.

`format` describes the **document**; `assetkind` describes the artifact's
**role**. The two are orthogonal and both are meaningful: a `SubLayer`, a
`Reference` and a `Payload` are all `OpenUSD/1.0` documents, while a single
`Reference` might be a layer, a package or a MaterialX document.

#### 4.5.1. USD Layer

- Format identifier: `OpenUSD/1.0`
- Document: a USD layer in any of the crate (`.usdc`), ASCII (`.usda`) or
  generic (`.usd`) file forms. A `.usd` file uses either crate or text
  encoding, as described in [OpenUSD 26.11.1, Crate File Format][OpenUSD
  file format]. The following media types are recommendations of this
  Registry specification, not a list of [IANA registrations][IANA model].
- `contenttype` SHOULD be `model/vnd.usda`, `model/vnd.usdc` or
  `model/vnd.usd` as appropriate.

#### 4.5.2. USD Package

- Format identifier: `USDZ/1.0`
- Document: a `.usdz` package conformant with the
  [OpenUSD 26.11.1 USDZ specification][USDZ].
- `contenttype` SHOULD be `model/vnd.usdz+zip`.
- A package-relative identifier such as `pkg.usdz[textures/albedo.png]` is an
  `assetidentifier` like any other; see
  [Section 5.2](#52-the-dependency-closure) for how packages interact with the
  closure.

#### 4.5.3. MaterialX Document

- Format identifier: `MaterialX/1.39`
- Document: a MaterialX document (`.mtlx`) conformant with
  [MaterialX 1.39][MaterialX].

#### 4.5.4. USD Plugin Manifest

- Format identifier: `USD-PlugInfo/1.0`
- Document: an OpenUSD [`plugInfo.json`][OpenUSD plugins] plugin manifest.
  [Section 4.3](#43-schema-plugin-groups) defines how the Publisher and
  Consumer check the manifest Resource's default Version against the Group.

#### 4.5.5. USD Generated Schema

- Format identifier: `USD-GeneratedSchema/1.0`
- Document: a USD `generatedSchema.usda` carrying
  [codeless schema definitions][OpenUSD schemas].
- Although a generated schema is syntactically a USD layer, it MUST be
  published with this format identifier rather than `OpenUSD/1.0`, because it
  is registered rather than composed.

#### 4.5.6. Opaque

- Format identifier: `Opaque/1.0`
- Document: any artifact whose internal structure this specification does not
  describe — textures, volume caches, geometry caches, sidecar manifests.
- The Version's `contenttype` identifies the media type. The Registry
  MUST NOT check opaque document bytes for format conformance. In API
  view it MUST report `formatvalidated: false` and explain in
  `formatvalidatedreason` that it does not validate opaque formats.
  The [compatibility results in Section 4.5](#45-formats) apply.

## 5. Relationships and Cross-References

### 5.1. Asset Identifiers and `xid`s

Core's [`xid` attribute][xRegistry xid] locates an entity relative to the
Registry root. Core's [ID rules][xRegistry ID] constrain the syntax, length
and sibling uniqueness of each ID in that path. A Group-relative asset
identifier such as `textures/albedo.png` is not a legal Core ID.

The Registry assigns `usdassetid` from the `assetidentifier` shared by
the Resource's Versions under
[Section 5.1.1](#511-the-symbolic-identifier-construction).
The Resource's `xid` has the form `/<GROUPS>/<GID>/usdassets/<RID>`.
`<GROUPS>` is `usdassetgroups` or `usdschemaplugingroups`, `<GID>` is the
owning Group's ID and `<RID>` is `usdassetid`. The Consumer MUST NOT use
a Version's `xid` as an asset identifier or try to recover
`assetidentifier` by reversing the symbolic ID construction.

#### 5.1.1. The Symbolic Identifier Construction

A symbolic assignment uses a candidate `C` and at most one distinct
fallback `F`. For a Resource, their source is the exact normalized
`assetidentifier` from [Section 2.2.2](#222-asset-identifier). For a Group
that uses symbolic assignment, the source is its exact mandatory `name`.

The Publisher, Registry and Consumer MUST produce the labels that result
from the following steps. The implementation need not execute them in
this order if the result is the same.

1. For a [URI with a scheme and an authority][URI components], take the host,
   port if present and URI path split on `/`. Discard the scheme, user
   information, query and fragment. For a URN, split the source on `:`.
   Otherwise, split the source on `/`. Neither of the latter cases has
   authority labels.
2. Reverse the host's `.`-separated labels (`example.org` becomes `org`,
   `example`), then append the port if present.
3. After splitting, decode [percent-encoded octets][percent encoding]
   once in each segment. For this construction, including non-URI names,
   interpret the segment as UTF-8 bytes, replace each valid `%HH` triplet
   with its octet and leave all other bytes unchanged. A literal `%` or
   malformed triplet does not cause a decoding error. Treat each non-ASCII
   octet as outside the set in step 4. Discard empty segments and append
   the remaining segments to the authority labels.
4. Normalize each label: replace every run of characters outside
   `A-Z a-z 0-9 _ . -` with a single `-`; collapse runs of `-` and runs of `.`;
   strip leading and trailing `-` and `.`; discard a label that becomes empty.
   Preserve letter case.
5. Join the surviving labels with `.`. If none survives, use `_` as the
   sole label.

The suffix is `.` followed by the first eight lower-case hexadecimal
characters of the SHA-256 hash of the UTF-8 bytes of the exact source
string, before the steps above. Decoding affects only the labels.

The shortened form uses the longest nonempty prefix of whole labels
whose joined length is at most 119 characters, followed by the suffix.
Literal dots within a label do not split it. If the first label alone
exceeds 119 characters, the prefix is its first 119 characters with
trailing `-` and `.` removed.

If the unshortened result of step 5 is at most 128 characters, `C` MUST
be that result unchanged. Otherwise `C` is the shortened form. `F` is
always the shortened form, including when `C` has 120 to 128 characters.
When `C` equals `F`, there is only one location.

**Stable assignment.** The Publisher and Registry compare sibling IDs
case-insensitively and source strings exactly, without case folding or
further decoding. Sibling state includes published bindings in the same
collection and explicit reservations in the transaction. The following
rules specify the result of assignment:

1. The Registry MUST retain the binding of a published source to its
   exact `C` or `F` across Versions, restarts and deletion of either the
   bound entity or a sibling. Republishing the same source uses that ID.
   The Registry MUST reject inconsistent bindings and MUST NOT rename
   an existing entity to make room or reassign a published ID to another
   source.
2. For a new source, the Publisher MUST reserve `C` if it does not collide
   and otherwise reserve `F` if distinct and free. The Registry MUST check
   the final reservations and existing bindings atomically and MUST reject
   duplicate bindings for an exact source in the same collection.
   Publication order can determine who first owns `C`. The Registry
   MUST NOT use JSON member order to assign or rearrange published IDs.
3. If `C` collides and `F` is identical or occupied, the Registry MUST
   reject the assignment. It MUST NOT overwrite a sibling, append another
   suffix or choose another ID. After a concurrent reservation conflict,
   the Publisher MUST obtain a new consistent sibling state before retrying.

When the Publisher changes the target of a Core [alias](#53-federation),
the Registry MUST compare the `assetidentifier` of the new target's
default Version with the alias's retained source string. The Registry
MUST reject the change if it cannot establish an exact match. This
restriction on changing targets is specific to this mapping. Core does
not require the Registry to detect dangling references.

These rules define the result of publication, not a reservation protocol or
a new error code. For example, each row starts with the specified bindings:

| Exact source | Existing `id -> source` bindings | `C` | Assignment |
|---|---|---|---|
| `a/b` | None | `a.b` | `a.b` |
| `a.b` | `a.b -> a/b` | `a.b` | `a.b.2e7336dc` |
| `a%2Fb` | `a-b -> a-b` | `a-b` | `a-b.771723a6` |
| `pump` | `Pump -> Pump` | `pump` | `pump.0b203c46` |
| `a.b` | `a.b -> a/b` (deleted); `a.b.2e7336dc -> a.b` | `a.b` | Retain `a.b.2e7336dc` |
| `a.b` | `a.b -> a/b`; `a.b.2e7336dc -> a.b.2e7336dc` | `a.b` | Reject |

The last row shows that a fallback can collide with another source's
ordinary candidate. For a source of 120 copies of `a`, `C` contains all
120 characters; `F` contains 119 copies followed by `.2f3d3354`.

**Bounded lookup.** The Consumer first derives the identifier under
[Section 2.2.2](#222-asset-identifier). For each identifier, the Consumer
MUST perform the following checks in order in the selected Group and
the same Registry context:

1. Compute `C` and `F`. Obtain authorization for the metadata read at `C`
   and request the Resource's metadata, for example using HTTP `$details`.
2. If the Registry returns metadata, check that `usdassetid` matches the
   addressed ID exactly, including case, and that the default Version's
   `assetidentifier` is present, nonempty and normalized. For an alias,
   check the alias's ID, not the target's ID. Compare the decoded
   `assetidentifier` with the input exactly, without further decoding or
   case folding. A match selects that Resource and ends the lookup.
3. If the read establishes absence at `C` or valid metadata identifies
   another asset, check `F` if distinct. Obtain authorization for the
   read at `F`, request the metadata and apply the same checks as at `C`.
4. If every permitted location is confirmed absent or identifies another
   asset, the result for this identifier is no match.

Absence is confirmed only if the binding and the caller's access policy
establish that the exact ID does not exist. An [HTTP `404 Not Found`][HTTP
not found] alone does not establish absence if the server can conceal
denied access. `Pump` collides with `pump` at assignment but does not
match a lookup of `pump`. Metadata returning `Pump` for that lookup is
invalid, not evidence of absence.

The Consumer MUST stop resolution on denied access, uncertain absence,
a transport or other read error, or malformed or incomplete metadata.
An alias without the target's `assetidentifier` is incomplete for this
lookup, even when Core permits that response. None of these outcomes
permits a fallback read or a no-match result.

The Consumer MUST NOT search the Group or probe other IDs for the same
identifier. [Section 5.2](#52-the-dependency-closure) defines when a
package-relative reference permits a separate lookup of its enclosing
package. The Consumer MUST support cancellation and apply finite limits
to source bytes, total metadata bytes and parsing work across the entire
resolution, including all fallback and enclosing-package lookups.
Cancellation or exhaustion of a limit stops resolution without
establishing absence.

An implementation MAY use an internal index if it preserves the observable
order of the checks, authorization, results and errors. An authored
reference does not trigger Group discovery. When looking up a Group by
its original name, the Consumer MUST check the addressed Group ID and
the Group's exact `name` in place of `usdassetid` and `assetidentifier`.
For a legal Core container ID, the Consumer checks both values at the
verbatim ID only.

| Direction | Operation |
|---|---|
| Authored reference → Resource | The Consumer checks `C` and, when step 3 applies, distinct `F` in the selected Group's `usdassets` collection. Only a no-match result permits the enclosing-package lookup in Section 5.2. |
| `usdassetid` → asset identifier | The Consumer reads `assetidentifier` from the selected Version's metadata, using the default Version if none was selected. |

For example, consider paths authored from the root of `fabrikam.plant-01`,
with no existing bindings and all candidates free. The last row gives the
ID for a path anchored to `models/main.usda` instead of the container root.

| Authored | `assetidentifier` | `usdassetid` | `name` |
|---|---|---|---|
| `@./pump.usda@` | `pump.usda` | `pump.usda` | `pump.usda` |
| `@textures/albedo.png@` | `textures/albedo.png` | `textures.albedo.png` | `textures/albedo.png` |
| `@pkg.usdz[tex/a.png]@` | `pkg.usdz[tex/a.png]` | `pkg.usdz-tex.a.png` | `pkg.usdz[tex/a.png]` |
| `@./pump.usda@` in `models/main.usda` | `models/pump.usda` | `models.pump.usda` | `models/pump.usda` |

Conflating the identifier with the id would break relative resolution. A
Consumer that caches artifacts locally places each one at the relative path
given by its `assetidentifier` when the identifier denotes a Group-relative
file. This preserves sibling references such as `@./pump.usda@`. Absolute
identifiers and package selectors are not relative cache paths.

### 5.2. The Dependency Closure

The Publisher SHOULD publish an Asset Container Group whose default
Versions make available the root layer and every artifact transitively
reachable from it. This includes sublayers, references, payloads, textures,
MaterialX documents and volumes.

Before publication for composition, the Publisher MUST verify that each
`dependson` entry on each member Resource's default Version identifies
an artifact reachable in the same Group. If any entry cannot be verified,
the Publisher MUST NOT publish the Group for composition. This restriction
does not apply to staging writes.

An empty `dependson` array declares zero direct dependencies. An omitted
`dependson` does not specify the dependencies. The Consumer MUST NOT
report a complete closure unless it can establish the direct dependencies
of every reachable artifact and account for each dependency in the Group.
The Consumer can use the selected Versions' declarations and dependencies
identified in the documents. If runtime references are not discoverable
from the documents, the Consumer needs their `dependson` declarations.
Membership alone does not establish completeness.

For a package-relative reference, the Consumer MUST first look up the
complete identifier under
[Section 5.1.1](#511-the-symbolic-identifier-construction). Only a
no-match result permits the Consumer to look up the enclosing package
under the same rules. For example, if the Consumer does not find a
matching Resource for `pkg.usdz[tex/a.png]` at either permitted ID,
it can look up `pkg.usdz` and use `tex/a.png` from that package. For
nested selectors this rule applies recursively, one enclosing package
at a time, within the original lookup limits.

Before using a member from a package, the Consumer MUST verify any
`digest` on the selected package Version over the package bytes. If
the Consumer retrieves a separately published member instead, the
member Version's `digest`, if present, applies to the member bytes.

Two rules keep the closure decidable:

- A package is identified here by the Version's `format: USDZ/1.0`,
  independently of `assetkind`. The Consumer MUST accept an available
  member of the package without requiring a separate Resource for it.
  The Publisher can also expose a member for individual retrieval.
- **A member published without its package** is an ordinary artifact and is
  subject to the ordinary closure rule.

Some composition arcs are not discoverable by inspecting the artifacts. A
Publisher can compose a scene by authoring references at runtime, in which case
no stored layer contains the corresponding `@...@` string. `dependson` is
authoritative in such cases, and an implementation that derives the closure by
scanning documents alone will under-report it.

### 5.3. Federation

A Publisher can reference an artifact without copying its bytes in either
of the following ways:

- The source Resource's Meta [`xref`][xRegistry xref] is the case-sensitive
  `xid` of a target Resource of the same model type in the same Registry.
  Under [Core's cross-reference rules][xRegistry cross references],
  sharing a type across Group types requires `ximportresources`. The two
  `usdassets` declarations in this model do not share a type. The alias
  cannot override a target Version's `digest` or `assetidentifier`.
- For external bytes, the Publisher supplies the Version's
  [`usdasseturl`][xRegistry external]. The Registry sets the Version's
  API-view `documenturl` to that URI.

For example, a plant Registry can delegate the turbine document to a
vendor's Registry. Under [Section 5.1](#51-asset-identifiers-and-xids)
the authored `@turbine.usda@`
resolves to the same `assetidentifier` in both registries, and only the hosting
changes.

Consequently:

- An `assetidentifier` MUST be stable across federated registries. A federating
  registry MUST NOT rewrite the identifiers of artifacts it delegates, because
  a rewritten identifier no longer matches what the referencing layer authored.
- A `dependson` entry that resolves to a delegated artifact is satisfied. The
  closure rule of [Section 5.2](#52-the-dependency-closure) is about
  *describability*, not about *hosting*.
- Before advertising a `digest` for a Version with `usdasseturl`, the
  Publisher MUST compare the digest of the bytes retrieved at that URI,
  computed using the Version's `digestalg`, with the proposed `digest`.
  If retrieval fails or the values differ, the Publisher MUST NOT
  advertise that `digest`.

A Consumer MAY stop consulting resolvers after it resolves an artifact.
If the Consumer cannot retrieve the document bytes, it has not resolved
the artifact for composition, even if it retrieved the Version metadata.

### 5.4. Asset Resolution

For each authored reference the Consumer uses the bounded lookup in
[Section 5.1.1](#511-the-symbolic-identifier-construction). The Consumer
retrieves the selected Version's document only after establishing the
Resource's identity and obtaining authorization. A retrieval or integrity
failure does not permit another lookup at `F` or an enclosing package.

For composition, the following rules apply to the default Versions of the
Asset Container Group's member Resources. Root selection precedes
composition. The other steps specify results, not a fixed retrieval order.

1. The Consumer MUST verify that exactly one default Version has
   `assetkind: RootLayer`. If not, the Consumer MUST report that there
   is no unique root and stop root selection. If the Group does not
   supply `rootlayer` or its value equals the root Version's
   `assetidentifier` exactly, the Consumer uses that root. For a different
   `rootlayer` value, the Consumer MUST report an invalid root reference
   and MUST NOT substitute another root.
2. The Consumer MUST check the [dependency closure](#52-the-dependency-closure),
   including each supplied `dependson` entry and available package members.
   The Consumer does not report a complete closure if a dependency is
   missing.
3. The Consumer SHOULD retrieve each artifact using the selected Version's
   [API-view `documenturl`](#14-document-store). The Consumer MUST verify
   any `digest` under [Section 4.2](#42-usd-asset-resources) before using
   the bytes.
4. When caching Group-relative files for composition, the Consumer SHOULD
   preserve the relative layout given by their `assetidentifier` values.
5. The Consumer SHOULD open the root layer using the resolved dependencies.

### 5.5. OpenUSD Registry to Schema Registry

This section is informative.

A generated schema declares USD prim types. Where the same types are also
described in an xRegistry [Schema Registry][xRegistry Schema] — for example
because they were derived from a data model published there — the two MAY be
cross-referenced by a deployment-defined extension attribute on the
`usdasset` Version, where the Registry model permits that attribute.

This specification does not require such a correspondence to exist. A codeless
schema plugin is self-sufficient: a Consumer registers it and reads the scene.

### 5.6. OpenUSD Registry to Endpoint Registry

This section is informative.

A USD scene is often static geometry whose attributes are driven by live data
at runtime. Where that data is delivered by an endpoint managed by an xRegistry
[Endpoint Registry][xRegistry Endpoint], an implementation MAY correlate the two
so that a Consumer retrieving a scene can also discover how to animate it. This
specification defines no correlation mechanism.

### 5.7. Descriptor Provisioning

The proposed [CloudEvents OpenUSD extension] defines the Descriptor
document's `usdasset` map. Each local name identifies an asset reference
object. This map is distinct from the USD Asset Version's `usdasset`
attribute, which carries the inline artifact document.

Under the proposal, Producers and Consumers can agree on asset names for
an event stream. A Producer supplying a reference under such an agreement
MUST use the agreed name. The proposal does not select a default asset.
The [Descriptor Publisher][Descriptor terms] need not be the Producer.

The Descriptor Publisher MUST set each entry's `url` to an absolute,
fragment-free HTTP(S) URL of the artifact document. For an asset from
this Registry, the Descriptor Publisher MUST use the selected Version's
[API-view `documenturl`](#14-document-store). If that URI does not meet
the URL requirements, the Descriptor Publisher MUST NOT publish that
reference. For example, neither an external URN nor the Version's
`$details` URL is a suitable value. A Resource URL can select a different
default Version later.

The event stream rules determine which linked representations are
REQUIRED for interpretation. A REQUIRED `url` member does not make every
asset in the map a REQUIRED input. Under the [Descriptor publication
rules][Descriptor publication] and [validation rules][Descriptor checks],
the Descriptor Publisher MUST make the REQUIRED linked representations
available and verify them before publication for use. If verification
fails, the Descriptor Publisher MUST NOT publish the Descriptor for use.
The Descriptor Publisher MUST keep those representations stable and
available for the intended processing and replay period. These rules
apply [across Registries][Descriptor links].

Consumers MUST apply their authorization and retrieval policies to linked
assets and dependencies. [Descriptor security][Descriptor security] governs
access to linked representations. The [Descriptor validation
rules][Descriptor checks] apply to REQUIRED linked representations.

Descriptor and asset versioning are independent. Selecting a fixed asset
Version does not select Versions of its dependencies. If the Consumer
cannot resolve any one of the dependency representations used to compose
the original stage, the Consumer MUST NOT report exact replay.

## 6. Security

Like the [xRegistry Core][xRegistry Core] specification, this specification
does not explicitly address authentication or authorization levels of users,
nor how to securely protect the APIs.

Implementations are expected to use authentication and authorization
mechanisms appropriate to the application domain and deployment environment.
They MAY use OAuth 2.0, OpenID Connect, API keys, or other suitable mechanisms.

For authorization, the `usdassetgroup` and `usdschemaplugingroup` concepts
provide a natural boundary, where users can be granted access to specific
Groups and therefore to the artifacts they contain. Authorization to read
an Asset Container Group does not establish that it contains a complete
dependency closure or grant access to external documents.

Operators SHOULD be aware of three domain-specific considerations:

- **Artifacts are intellectual property.** A USD layer is engineering data:
  geometry, tolerances, materials and plant topology. Read authorization
  matters at least as much as write authorization, which is the opposite of the
  emphasis in some registry domains.
- **A digest is integrity, not authenticity.** A digest match checks the
  bytes against the selected Version's `digest`. It does not establish
  who authored the artifact. Deployments needing provenance SHOULD carry a
  signature outside this specification's protocol.
- **Retrieval is composition.** A Consumer that opens a retrieved root layer
  will follow its composition arcs, and a maliciously authored layer can direct
  a resolver at unintended locations. A Consumer SHOULD confine resolution to
  the registry and its declared federation links rather than allowing arbitrary
  resolution from authored strings.

---

[OpenUSD]: https://github.com/PixarAnimationStudios/OpenUSD/blob/v26.11.1/docs/intro.rst
[OpenUSD asset]: https://github.com/PixarAnimationStudios/OpenUSD/blob/v26.11.1/docs/glossary.rst#asset
[OpenUSD asset path]: https://github.com/PixarAnimationStudios/OpenUSD/blob/v26.11.1/pxr/usd/sdf/assetPath.h#L170-L177
[OpenUSD file format]: https://github.com/PixarAnimationStudios/OpenUSD/blob/v26.11.1/docs/glossary.rst#crate-file-format
[OpenUSD layer anchor]: https://github.com/PixarAnimationStudios/OpenUSD/blob/v26.11.1/pxr/usd/sdf/layerUtils.h#L23-L35
[OpenUSD plugins]: https://github.com/PixarAnimationStudios/OpenUSD/blob/v26.11.1/pxr/base/plug/registry.h#L111-L148
[OpenUSD schemas]: https://github.com/PixarAnimationStudios/OpenUSD/blob/v26.11.1/docs/tut_generating_new_schema.rst#L473-L479
[USDZ]: https://github.com/PixarAnimationStudios/OpenUSD/blob/v26.11.1/docs/spec_usdz.rst
[USDZ paths]: https://github.com/PixarAnimationStudios/OpenUSD/blob/v26.11.1/docs/spec_usdz.rst#L248-L288
[MaterialX]: https://github.com/AcademySoftwareFoundation/MaterialX/blob/v1.39.4/documents/Specification/MaterialX.Specification.md
[IANA model]: https://www.iana.org/assignments/media-types/model.csv
[URI components]: https://www.rfc-editor.org/rfc/rfc3986#section-3
[percent encoding]: https://www.rfc-editor.org/rfc/rfc3986#section-2.1
[HTTP not found]: https://www.rfc-editor.org/rfc/rfc9110#section-15.5.5
[xRegistry Core]: ../../../core/spec.md
[xRegistry Endpoint]: https://xregistry.io/xreg/xregistryspecs/endpoint-v1/docs/spec.html
[xRegistry Message]: https://xregistry.io/xreg/xregistryspecs/message-v1/docs/spec.html
[xRegistry Schema]: https://xregistry.io/xreg/xregistryspecs/schema-v1/docs/spec.html
[xRegistry attributes]: ../../../core/spec.md#attributes-and-extensions
[xRegistry values]: ../../../core/spec.md#attributes
[xRegistry notation]: ../../../core/spec.md#notational-conventions
[xRegistry extensions]: ../../../core/spec.md#extensions
[xRegistry Resource]: ../../../core/spec.md#resource-entity
[xRegistry strict]: ../../../core/model.md#attributesstringstrict
[xRegistry errors]: ../../../core/spec.md#error-processing
[xRegistry invalid attribute]: ../../../core/spec.md#invalid_attribute
[xRegistry ID]: ../../../core/spec.md#singularid-id-attribute
[xRegistry xid]: ../../../core/spec.md#xid-attribute
[xRegistry name]: ../../../core/spec.md#name-attribute
[xRegistry self]: ../../../core/spec.md#self-attribute
[xRegistry ancestorid]: ../../../core/spec.md#ancestorid-attribute
[xRegistry contenttype]: ../../../core/spec.md#contenttype-attribute
[xRegistry documenturl]: ../../../core/spec.md#documenturl-attribute
[xRegistry external]: ../../../core/spec.md#resourceurl-attribute
[xRegistry doc]: ../../../core/spec.md#doc-flag
[xRegistry document views]: ../../../core/http.md#resource-metadata-vs-resource-document
[xRegistry compatibility]: ../../../core/spec.md#compatibility-attribute
[xRegistry compatibilities]: ../../../core/spec.md#compatibilities-capability
[xRegistry versionmode]: ../../../core/model.md#groupsstringresourcesstringversionmode
[xRegistry version-ids]: ../../../core/spec.md#version-ids
[xRegistry default Version]: ../../../core/spec.md#default-version-of-a-resource
[xRegistry hasdocument]: ../../../core/model.md#groupsstringresourcesstringhasdocument
[xRegistry validateformat]: ../../../core/model.md#groupsstringresourcesstringvalidateformat
[xRegistry validatecompatibility]: ../../../core/model.md#groupsstringresourcesstringvalidatecompatibility
[xRegistry strictvalidation]: ../../../core/model.md#groupsstringresourcesstringstrictvalidation
[xRegistry formatvalidated]: ../../../core/spec.md#formatvalidated-attribute
[xRegistry compatibilityvalidated]: ../../../core/spec.md#compatibilityvalidated-attribute
[xRegistry format violation]: ../../../core/spec.md#format_violation
[xRegistry compatibility violation]: ../../../core/spec.md#compatibility_violation
[xRegistry unknown attribute]: ../../../core/spec.md#unknown_attribute
[xRegistry xref]: ../../../core/spec.md#xref-attribute
[xRegistry cross references]: ../../../core/spec.md#cross-referencing-resources
[CloudEvents OpenUSD extension]: https://github.com/cloudevents/spec/blob/81a8b5152624766aef56264dcdc5a570ca55c333/cloudevents/extensions/openusd.md#asset-selection
[Descriptor terms]: ../descriptor/spec.md#2-notations-and-terminology
[Descriptor publication]: ../descriptor/spec.md#53-publication-and-identity-stability
[Descriptor links]: ../descriptor/spec.md#54-publishing-descriptors-and-linked-resources
[Descriptor checks]: ../descriptor/spec.md#7-validation-and-failure-handling
[Descriptor security]: ../descriptor/spec.md#8-security
