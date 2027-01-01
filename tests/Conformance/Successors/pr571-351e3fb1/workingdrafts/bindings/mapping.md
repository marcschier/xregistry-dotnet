# xRegistry Directory Mapping Format

<!-- words: modelbase resolvedmodelsource sha256 symlinks reparse xids -->
<!-- words: modelsource hasdocument defaultversionid defaultversionsticky -->
<!-- words: documenttree -->
<!-- words: ancestorid isdefault formatversion href readonly ximportresources -->
<!-- words: casefold subtrees filesystem filenames bytecode smudge -->
<!-- words: federationerror namespace namespaces py reserialized reserialize -->
<!-- words: standalone workingdrafts -->
<!-- words: gitattributes checkout -->
<!-- words: formatvalidated compatibilityvalidated -->
<!-- words: filesystems readme -->
<!-- words: assetid documentid walkthrough -->
<!-- words: hrefs documenturl -->

## Abstract

This specification defines a read-only xRegistry mapping for the
[Git](git.md) and [File](file.md) federation bindings. A producer adds
`registry.json` to an existing directory without reorganizing its files.
The mapping embeds metadata inline or references separate metadata files.
Versions reference existing document files through paths inside the selected
root. These storage paths are separate from entity identifiers.

**Status:** Unreleased working draft, format version `1`. This document is
not part of a released xRegistry specification.

## Table of Contents

- [Scope and Conventions](#scope-and-conventions)
- [Motivation and Use](#motivation-and-use)
- [Worked Example: Map One Existing File](#worked-example-map-one-existing-file)
- [Root and Storage Paths](#root-and-storage-paths)
- [Record and Index Documents](#record-and-index-documents)
- [Model and Capabilities](#model-and-capabilities)
- [Documents](#documents)
- [Reads and Core Document View](#reads-and-core-document-view)
- [Completeness and Integrity](#completeness-and-integrity)
- [Security](#security)
- [References](#references)

## Scope and Conventions

The key words "MUST", "MUST NOT", "REQUIRED", "SHALL", "SHALL NOT", "SHOULD",
"SHOULD NOT", "RECOMMENDED", "MAY", and "OPTIONAL" in this document are to be
interpreted as described in [RFC 2119](https://www.rfc-editor.org/rfc/rfc2119).

[Core](../../core/spec.md), [Model](../../core/model.md) and
[Federation](../federation/spec.md) define entity semantics, selection and
errors. Core and Model refer to the repository revision of this draft.
The Core wire version is `1.0-rc4`. Servers, write-through
interfaces, global identifiers, and synchronization protocols are outside
the scope of this format. Neither producing nor reading the format requires
an API-view facade. The normative schemas define storage
representations rather than a separate domain model:

- [Entity record schema](schemas/document-record.schema.json).
- [Collection index schema](schemas/document-index.schema.json).

Both schemas use JSON Schema Draft 2020-12. Their URNs identify this draft's
schemas. They are not network retrieval endpoints. Producers MUST emit
records and indexes that satisfy the schemas and the semantic, byte and
closure rules. Consumers MUST implement the
[common read semantics](../federation/spec.md#read-operations) and the
selected binding's safety rules. They MUST apply this format's schema and
semantic checks to each [record and index](#completeness-and-integrity)
they consume.
Schema validity alone does not establish Core model compliance or graph
completeness.

## Motivation and Use

The Git and File bindings use this format to read a captured Registry from
one directory tree. A producer can distribute the tree in a Git commit,
an offline bundle or a local filesystem. A consumer or federating API server
then reads the selected metadata and document bytes from that tree.

Core already defines [single-document](../../core/spec.md#single-document-view)
and [multiple-document](../../core/spec.md#multiple-document-view) views.
An ordinary Core JSON export is appropriate when one document is sufficient.
A [no-code HTTP server](../../core/http.md#no-code-servers) can serve files
whose paths implement the HTTP binding. Neither requires this format.

This format adds complete typed collection indexes and references that
record exact byte sizes and digests. A consumer uses them to select and verify
content without requiring changes to existing filenames or directory
structure. The stored records are metadata fragments. The consumer assembles
them into the Core document view defined in the Reads and Core Document View
section; it does not return them as Core API responses.

For example, a project can already contain `source/specs/widget.json`,
`engineering/assets/image.dat`, its application code, and a README. Adding
the mapping can produce:

```text
project/
  registry.json
  source/
    main.py
    specs/
      widget.json
  engineering/
    assets/
      image.dat
  README.md
```

`registry.json` identifies the Registry and its modeled collections. In this
example, `registry.json` embeds the collection indexes and entity records
inline, associating `/documents/main/assets/item` with its Meta and Versions. A
Version record can reference the existing document through a local
descriptor with `href` set to `source/specs/widget.json`. The path is
relative to the selected root, regardless of which file holds the Version
record. The descriptor's `size` and `sha256` describe the file's exact
bytes. Neither `widget.json` nor `image.dat` needs to move or change.

A producer can store any record or index in a separate metadata file
beside the described files or in another directory.
Unreferenced files, such as `source/main.py` and the README, neither become
Resources automatically nor participate in the Registry's
[declared content closure](#completeness-and-integrity).

The [example](#worked-example-map-one-existing-file) shows
every file needed to map one existing document and the resulting reads.
Git chooses the directory through `parameters.path` and pins its commit.
File selects that same directory through a file URI. The shared
[hosting and resolution model](../federation/spec.md#design-hosting-models)
determines whether the consumer or an API server performs these reads.

## Worked Example: Map One Existing File

<!-- mapping-walkthrough:start -->

This example maps one existing file to Resource
`/documents/main/assets/widget`, with default Version `v1`.
The selected root is the `project` directory. No file outside that
directory is read.

The example files use UTF-8, LF line endings, and one final newline.
The size and digest values describe the exact bytes shown, including JSON
whitespace.

The `registry.json` listing omits the full `model` and includes the compact
`modelsource`. A consumer applies [the model rules](#model-and-capabilities)
to that source.

### 1. Existing Document

`source/specs/widget.json` already contains:

```json
{"type":"string"}
```

It is 18 bytes, including the final newline. Its SHA-256 is
`85803e087e684bdab3e5d6c2dd1af627da83382db625be9a42aea3d4d06539be`.
Both the inline and mixed layouts below reference these bytes unchanged.

### 2. Inline Mapping

The following `registry.json` embeds every collection index and
entity record as an inline reference, so the mapping adds one file to the
project. The file is 6131 bytes with SHA-256
`cf679704edd89c2364b3163c063d9d8f6a5361e0cf54acf2ae0bd90987fa3ccb`.

```mermaid
flowchart TD
    subgraph Root["Selected project root, hrefs are root-relative"]
        subgraph Mapping["registry.json, one file with nested inline objects"]
            Registry["Registry record"] --> Groups["documents collection index"]
            Groups --> Main["Group main"]
            Main --> Assets["assets collection index"]
            Assets --> Widget["Resource widget"]
            Widget --> Meta["Meta"]
            Widget --> Versions["versions collection index"]
            Versions --> Version["Version v1"]
            Meta -. "defaultversionid: v1 selects" .-> Version
        end
        Version --> Bytes["source/specs/widget.json: existing domain bytes"]
    end
```

Figure 1 (informative): reference edges in the two-file example. Each solid
edge inside `registry.json` is an inline reference. The edge to
`source/specs/widget.json` is the Version's document descriptor, which
carries `href`, `size` and `sha256`. The dashed edge shows selection by
`defaultversionid`, not an inline reference or storage descriptor.
Unreferenced project files are outside this graph. The
[read rules](#reads-and-core-document-view) assemble metadata from these
records without treating storage paths or nesting as entity navigation.

**`registry.json`**

```json
{
  "format": "xregistry-document-tree",
  "formatversion": "1",
  "kind": "registry",
  "entity": {
    "xid": "/",
    "registryid": "workshop",
    "specversion": "1.0-rc4",
    "epoch": 1,
    "createdat": "2026-01-01T00:00:00Z",
    "modifiedat": "2026-01-01T00:00:00Z",
    "modelsource": {
      "groups": {
        "documents": {
          "singular": "document",
          "resources": {
            "assets": {
              "singular": "asset"
            }
          }
        }
      }
    },
    "capabilities": {
      "available": {
        "capabilities": {
          "mutable": false
        },
        "entities": {
          "mutable": false
        },
        "model": {
          "mutable": false
        },
        "modelsource": {
          "mutable": false
        }
      },
      "flags": [
        "doc",
        "inline"
      ],
      "pagination": false
    }
  },
  "snapshot": {
    "scope": "/",
    "completeness": "offline-complete"
  },
  "collections": [
    {
      "kind": "collection",
      "xid": "/documents",
      "inline": {
        "format": "xregistry-document-tree",
        "formatversion": "1",
        "kind": "collection",
        "xid": "/documents",
        "count": 1,
        "entries": [
          {
            "kind": "group",
            "xid": "/documents/main",
            "inline": {
              "format": "xregistry-document-tree",
              "formatversion": "1",
              "kind": "group",
              "entity": {
                "xid": "/documents/main",
                "documentid": "main",
                "epoch": 1,
                "createdat": "2026-01-01T00:00:00Z",
                "modifiedat": "2026-01-01T00:00:00Z"
              },
              "collections": [
                {
                  "kind": "collection",
                  "xid": "/documents/main/assets",
                  "inline": {
                    "format": "xregistry-document-tree",
                    "formatversion": "1",
                    "kind": "collection",
                    "xid": "/documents/main/assets",
                    "count": 1,
                    "entries": [
                      {
                        "kind": "resource",
                        "xid": "/documents/main/assets/widget",
                        "inline": {
                          "format": "xregistry-document-tree",
                          "formatversion": "1",
                          "kind": "resource",
                          "entity": {
                            "xid": "/documents/main/assets/widget",
                            "assetid": "widget"
                          },
                          "meta": {
                            "kind": "meta",
                            "xid": "/documents/main/assets/widget/meta",
                            "inline": {
                              "format": "xregistry-document-tree",
                              "formatversion": "1",
                              "kind": "meta",
                              "entity": {
                                "xid": "/documents/main/assets/widget/meta",
                                "assetid": "widget",
                                "epoch": 1,
                                "createdat": "2026-01-01T00:00:00Z",
                                "modifiedat": "2026-01-01T00:00:00Z",
                                "readonly": true,
                                "defaultversionid": "v1",
                                "defaultversionsticky": true
                              }
                            }
                          },
                          "collections": [
                            {
                              "kind": "collection",
                              "xid": "/documents/main/assets/widget/versions",
                              "inline": {
                                "format": "xregistry-document-tree",
                                "formatversion": "1",
                                "kind": "collection",
                                "xid": "/documents/main/assets/widget/versions",
                                "count": 1,
                                "entries": [
                                  {
                                    "kind": "version",
                                    "xid": "/documents/main/assets/widget/versions/v1",
                                    "inline": {
                                      "format": "xregistry-document-tree",
                                      "formatversion": "1",
                                      "kind": "version",
                                      "entity": {
                                        "xid": "/documents/main/assets/widget/versions/v1",
                                        "assetid": "widget",
                                        "versionid": "v1",
                                        "epoch": 1,
                                        "createdat": "2026-01-01T00:00:00Z",
                                        "modifiedat": "2026-01-01T00:00:00Z",
                                        "ancestorid": "v1",
                                        "isdefault": true,
                                        "contenttype": "application/schema+json"
                                      },
                                      "document": {
                                        "kind": "local",
                                        "href": "source/specs/widget.json",
                                        "size": 18,
                                        "sha256": "85803e087e684bdab3e5d6c2dd1af627da83382db625be9a42aea3d4d06539be"
                                      }
                                    }
                                  }
                                ]
                              }
                            }
                          ]
                        }
                      }
                    ]
                  }
                }
              ]
            }
          }
        ]
      }
    }
  ]
}
```

The root declares the model and embeds the `documents` collection. Nested
within that collection are Group `main`, its `assets` collection, Resource
`widget`, and the Resource's Meta and Versions. Each inline reference
retains its `kind` and `xid` and contains the complete record or index in
`inline`, including that object's own `format` and `formatversion`. The
Meta selects `v1` as the default, and the Version record references the
unchanged file.

### 3. Metadata and Document Reads

The abstract operation `entity` with target
`/documents/main/assets/widget/versions/v1` assembles the following
document-view metadata envelope from storage. The pointer selects the
entity in this response, not a file on disk:

```json
{
  "kind": "version",
  "entity": {
    "xid": "/documents/main/assets/widget/versions/v1",
    "assetid": "widget",
    "versionid": "v1",
    "epoch": 1,
    "createdat": "2026-01-01T00:00:00Z",
    "modifiedat": "2026-01-01T00:00:00Z",
    "ancestorid": "v1",
    "isdefault": true,
    "contenttype": "application/schema+json",
    "self": "#/entity"
  }
}
```

The `document` operation on that Version returns the original 18-byte
body, with the media type recorded by `contenttype`:

```json
{"type":"string"}
```

A `document` request to `/documents/main/assets/widget` returns the same
bytes because the Resource's Meta selects `v1`. These operations are not
additional HTTP routes. A server exposing this mapping uses its
consumer-facing binding to deliver the corresponding response.

The [offline-complete](#completeness-and-integrity) graph in this example
consists of `registry.json` and the declared document. Other project files
are outside the graph. If the consumer reads complete, stable bytes after
`widget.json` changes without a mapping update, it reports `integrity_error`
for the size or digest mismatch. If the File resolver observes a change
during the read, it reports `inconsistent_snapshot` under the
[File consistency rules](file.md#containment-and-concurrent-changes).

### 4. Mixed Layout

In the mixed layout, the sole entry in the Resource record's `collections`
array references the `versions` index by `href` instead of embedding it
in `registry.json`:

```json
{
  "kind": "collection",
  "xid": "/documents/main/assets/widget/versions",
  "href": "registry-metadata/versions.json",
  "size": 992,
  "sha256": "bf7cbc89663f43fad90dbc8b6695b8de658c1adf79d5335afded0fce19bae1d4"
}
```

`registry-metadata/versions.json` then contains the complete index, with
the Version record still inline. It is 992 bytes with SHA-256
`bf7cbc89663f43fad90dbc8b6695b8de658c1adf79d5335afded0fce19bae1d4`:

```json
{
  "format": "xregistry-document-tree",
  "formatversion": "1",
  "kind": "collection",
  "xid": "/documents/main/assets/widget/versions",
  "count": 1,
  "entries": [
    {
      "kind": "version",
      "xid": "/documents/main/assets/widget/versions/v1",
      "inline": {
        "format": "xregistry-document-tree",
        "formatversion": "1",
        "kind": "version",
        "entity": {
          "xid": "/documents/main/assets/widget/versions/v1",
          "assetid": "widget",
          "versionid": "v1",
          "epoch": 1,
          "createdat": "2026-01-01T00:00:00Z",
          "modifiedat": "2026-01-01T00:00:00Z",
          "ancestorid": "v1",
          "isdefault": true,
          "contenttype": "application/schema+json"
        },
        "document": {
          "kind": "local",
          "href": "source/specs/widget.json",
          "size": 18,
          "sha256": "85803e087e684bdab3e5d6c2dd1af627da83382db625be9a42aea3d4d06539be"
        }
      }
    }
  ]
}
```

The changed `registry.json` is 4302 bytes with SHA-256
`002d2a3bd4abbe0e2822e829925346bc4380a4c7380848a9bc2494c74026bfea`.
The separate index does not change the returned metadata or document bytes.
During a selective read, a consumer opens `registry-metadata/versions.json`
when the request needs that collection. A full-graph audit can open the
file independently. The mixed layout shown has two metadata files:
`registry.json` and `registry-metadata/versions.json`. A fully split layout
would put each record and index in its own file, for eight metadata files
including `registry.json`.

<!-- mapping-walkthrough:end -->

## Root and Storage Paths

The selected directory MUST contain `registry.json`. Its record MUST have
`kind: "registry"` and `entity.xid: "/"`. Git's `parameters.path` and File's
endpoint select this same directory. Neither adds an implicit extra directory.

Every internal `href` is relative to the selected root, including references
in nested records and inline objects. The referring file's directory does
not supply the base. The `/` character separates components in serialized
storage names; filesystem bindings translate it to the native separator
without URI decoding.

Only the entry-point filename is fixed. Directory names, file extensions, and
the correspondence between physical and Registry hierarchies are producer
choices. The `href` of an external record or index reference identifies the
complete metadata JSON document at that location. An inline reference has
no `href` and allocates no file. A local Version document's `href` selects
a regular file within the root, independently of its extension or domain
format.

Storage paths MUST be nonempty, root-relative strings with `/` separators.
They MUST NOT be absolute or contain empty components, `.` or `..`
components, backslashes, NUL and other control characters, or surrogate
code points. The consumer MUST NOT apply URI decoding to a storage path.
It MUST reject spellings that could encode separators or parent-path
components, such as `%2f`, `%5c`, and `%2e%2e`.
Portable paths MUST NOT contain `<>:"|?*`, end a component with a space or
period, or use Windows device names such as `CON` and `NUL`.
Other Unicode names and spaces within components are permitted.
The [record schema](schemas/document-record.schema.json) limits a storage
path to 4,096 characters. Access failures follow the selected binding's
[File](file.md#errors) or [Git](git.md#errors-and-security) error rules.
This format does not define Unicode normalization for stored paths. The
[File binding](file.md#containment-and-concurrent-changes) governs collisions
caused by the selected filesystem's name comparisons.

Other than the fixed `registry.json` root, only external metadata references
allocate record or index paths. Inline objects occupy no path of their own;
local Version document descriptors allocate document paths. Metadata files
describing different records or indexes MUST have
distinct paths. For portable collision detection only, producers and
consumers MUST compare storage paths using the Unicode 17.0.0 default
case folding defined for [Core string equality](../../core/spec.md#filter-flag),
without normalization. If distinct path strings fold to the same value,
the producer MUST NOT use both and the consumer MUST report `invalid_package`
when it encounters both. The consumer MUST use the original spelling for
lookup, including
[Git tree-entry comparison](git.md#revision-and-object-selection).

Several Versions MAY reference the same local document file using the
same path and identical size/digest values. A
producer MUST NOT also allocate a document path to a metadata record or
index.

An index maps a full [Core XID][core-xid] to a storage path or an inline
object. Entity IDs follow [Core's ID grammar, lookup and uniqueness
rules][core-id]. Storage paths do not derive from the IDs and can represent
Core-valid IDs that are not portable filenames. Changing a storage path
does not resolve a case-insensitive sibling ID collision.

An implementation MUST report `limit_exceeded` if it cannot represent a
conforming path length or object count. It MUST NOT truncate, normalize or
replace an entity ID.

A producer can place external objects under directories such as `records/`,
`indexes/` and `documents/`, using distinct names such as `records/n1a.json`.
For an existing project, the producer can embed records and indexes in
`registry.json` and leave document files in place, as in the [worked
example](#worked-example-map-one-existing-file). These are choices of storage
layout within the path and reference rules above.

## Record and Index Documents

All record and index documents MUST be UTF-8 JSON objects without a byte order
mark, duplicate keys or non-JSON numbers. An inline record or index is part of
its containing file and follows that file's JSON rules. Each record and index
has `format: "xregistry-document-tree"` and `formatversion: "1"`, including
an inline one.
The consumer MUST compare an inline record's or index's `format` and
`formatversion` with those of the enclosing record or index before checking
support for the inline version. It MUST report `invalid_package` for a
mismatch, even if the inline object's version is unknown. Otherwise, the
consumer MUST report `unsupported_version` for an unknown `formatversion`.

An entity record contains `kind` and `entity`. The `entity` object stores a
fragment of Core metadata, including the full `xid` and explicit model-named
identifiers, but no API navigation fields. A consumer adds navigation links
when assembling a Core response, as described in
[Reads and Core Document View](#reads-and-core-document-view).

| Kind | REQUIRED metadata in `entity`, in addition to `xid` |
| --- | --- |
| `registry` | `registryid`, `specversion`, `epoch`, `createdat`, `modifiedat`, `modelsource`, `capabilities`. |
| `group` | `<GROUP>id`, `epoch`, `createdat`, `modifiedat`. |
| `resource` | `<RESOURCE>id`. No inherited default-Version attributes. |
| `meta`, ordinary | `<RESOURCE>id`, `epoch`, `createdat`, `modifiedat`, `readonly`, `defaultversionid`, `defaultversionsticky`. |
| `meta`, alias | `<RESOURCE>id` and `xref`; no other metadata besides `xid`. |
| `version` | `<RESOURCE>id`, `versionid`, `epoch`, `createdat`, `modifiedat`, `ancestorid`, `isdefault`. |

The consumer MUST check the Group, Resource and Version IDs present in
`entity` against the corresponding decoded components of `entity.xid`.
It uses the model's singular names for Group and Resource ID fields.
The Registry's `registryid` does not occur in its XID, `/`.
For example, `/documents/main/assets/item/versions/v1` identifies Version
`v1` of asset `item`, not a Version globally named `v1`. `meta` and `versions`
are literal Core path components. The consumer MUST validate Group and
Resource type names against the captured model. The producer MUST store
Resource and Version extensions on the entities to which
[Model assigns them](../../core/model.md#groupsstringresourcesstringattributes).

Storage metadata MUST omit `self`, `shortself`, `metaurl` and
`defaultversionurl`. It MUST also omit collection navigation/counts, nested
entity collections, and Version `formatvalidated`, `compatibilityvalidated`,
and their reason attributes.
For a Resource type with `hasdocument: true`, the Version record's `entity`
MUST NOT contain inlined `<RESOURCE>` or `<RESOURCE>base64` document content.

These omissions do not extend to other Core or extension data.
On a metadata-only Resource, a model-admitted attribute named `<RESOURCE>`
or `<RESOURCE>base64` remains ordinary metadata, not domain document content.

Registry and Group records have a `collections` array containing exactly one
reference for every modeled child collection, even an empty one.

An ordinary Resource record has exactly one reference in its `collections`
array, to its `versions` collection. It also has a `meta` reference to its Meta
record.

An alias Resource has a `meta` reference but an empty `collections` array: it
owns no local Versions.

Meta and Version records have no `collections` or `meta` reference.

Each reference has `kind` and `xid`, plus the fields of exactly one form.
An external reference stores its target in a separate file. An inline
reference embeds its target:

| Field | Form | Meaning |
| --- | --- | --- |
| `kind` | Both | `collection`, `group`, `resource`, `meta` or `version`. |
| `xid` | Both | Full entity XID, or full typed collection path. |
| `href` | External | Root-relative storage path under the [storage path rules](#root-and-storage-paths). |
| `size` | External | Nonnegative integer count of exact encoded file bytes. |
| `sha256` | External | 64 lowercase hexadecimal digits hashing those exact bytes. |
| `inline` | Inline | The complete referenced record or index object. |

An external reference has exactly `kind`, `xid`, `href`, `size` and
`sha256`. An inline reference has exactly `kind`, `xid` and `inline`.
A reference MUST use exactly one form. The consumer MUST report
`invalid_package` if a reference mixes fields of both forms or if an
external reference lacks `href`, `size` or `sha256`. The external form
names a file inside the selected root.
It is unrelated to the `external` document descriptor kind.

The consumer MUST check that the reference and target have the same
`kind`. It MUST compare the reference's `xid` with the target record's
`entity.xid` or the target index's top-level `xid`. It splits each XID
at literal `/` separators and percent-decodes each component once as UTF-8.
The decoded components MUST match exactly, including case, and satisfy
[Core's ID rules][core-id] and the typed path. The consumer MUST report
`invalid_package` for invalid components or a kind or XID mismatch.
For example, `%62` and `b` in the same component match, but `%42` and `b`
do not. The consumer does not
rewrite either stored XID. The target's role does not depend on its
directory name, file extension or nesting position. An empty file is
not a metadata record or index.

An inline target is a complete record or index document and follows the
format and version checks above. An inline record or index can contain
inline or external references. The root of this nesting is
always the Registry record in `registry.json`, which is never an inline
object. All mapping metadata can therefore be stored in `registry.json`
alone; local Version documents still have their own files. Neither form
can point outside the selected root. A metadata or
collection reference has no URI form.

A collection index has:

- `kind: "collection"`.
- Its full collection `xid`.
- `count`.
- `entries`, an array of entity references.

`count` MUST equal the array length. An empty collection has `count: 0` and
`entries: []`.

Each entry MUST name an immediate member of this collection with the
correct kind. The producer MUST sort references in `entries` and
`collections` by unsigned UTF-8 bytes of the full stored `xid` strings.
For example, `%62` sorts before `a` where those components differ.
The consumer MUST report `invalid_package` for out-of-order references,
duplicate decoded identities, case-insensitive sibling ID collisions or
conflicting metadata storage allocations. These rules apply to inline
and external references.

For example, this complete empty index is valid:

```json
{
  "format": "xregistry-document-tree",
  "formatversion": "1",
  "kind": "collection",
  "xid": "/independent/MAIN/assets",
  "count": 0,
  "entries": []
}
```

Version indexes MUST include all locally owned Versions. An ordinary
Resource MUST have at least one Version. Exactly one Version MUST have
`isdefault: true`. The consumer MUST check that the owning Resource's
[Meta `defaultversionid`](../../core/spec.md#defaultversionid-attribute)
identifies that Version in the index. It MUST check each consumed Version's
`ancestorid` against the same index under
[Core's lineage rules][core-ancestorid].
An alias MUST NOT own a Version index, including a fabricated empty index.

## Model and Capabilities

The Registry's `entity.modelsource` MUST preserve the captured source,
including `ximportresources` provenance. `entity.model`, when supplied, MUST
be the full Core model, not a compact source relabeled as a full model.
It MUST agree with the source, its resolved includes and the captured data.

If `entity.modelsource` contains
[`$include` or `$includes`](../../core/model.md#includes-in-the-xregistry-model-data),
the producer MUST store the include expansion that established the
captured Registry model in the Registry record's `resolvedmodelsource`.
This is the compact source before adding implicit Core definitions or
expanding `ximportresources`. If the producer cannot recover that expansion,
it MUST NOT claim a conforming capture. It MUST NOT re-fetch mutable
includes to reconstruct it.

The resolved source MUST be self-contained and preserve
[Resource type sharing](../../core/model.md#reuse-of-resource-definitions).
When the source contains an include, the Registry record's `modelbase`
MUST record the original source's absolute base URI. Consumers MUST NOT
re-fetch mutable includes during a read.

The producer MUST establish equivalence between the captured source, resolved
source and full model, when present. The original include directives remain
available through
[`entity.modelsource`](../../core/spec.md#modelsource-attribute). The resolved
copy supplies storage context without establishing a second authoritative
domain model.

When `entity.modelsource` does not contain includes, `resolvedmodelsource`
is OPTIONAL and, if present, MUST equal `entity.modelsource`.

For a [`model` read](../federation/spec.md#read-operations), the consumer
MUST return the
[full interpreted model](../../core/model.md#retrieving-the-registry-model)
as `model`. If the Registry record omits `entity.model`, the consumer
derives it from `resolvedmodelsource` when the source contains includes,
or from `entity.modelsource` otherwise. It MUST apply Core defaults, add
implicit Core definitions and expand `ximportresources`. It MUST NOT infer
type sharing from structural similarity.

Model results MUST preserve `modelbase` when present. Registry metadata
envelopes retain `snapshot` and available `source` outside `entity`. These
are capture context, not new Core attributes.

`entity.capabilities` MUST describe access to this snapshot, not copy
upstream declarations of write or filtering capabilities that the selected
binding cannot implement.
It MUST include
[Core's `available` map](../../core/spec.md#available-capability).
The bindings are read-only.

`entity.capabilities` can also carry the
[resolution-owner signal](../federation/spec.md#signaling-who-performs-resolution).
A stored combined view declares `federation.resolution: "producer"` there,
so a consumer does not repeat the producer's catalog resolution. If the
enabled capabilities omit `federation`, the consumer uses `consumer`
resolution. Otherwise the consumer applies the linked rules. Resolution
ownership is independent of snapshot completeness.

Captured source information MAY appear in the Registry record's `source`
object with an absolute, credential-free `uri` and OPTIONAL `revision`.
This is provenance, not the operation's Git pin, an entity XID, or an implicit
base for document links.

## Documents

Each Version record MUST have exactly one `document` descriptor:

| `document.kind` | REQUIRED fields | Meaning |
| --- | --- | --- |
| `local` | `href`, `size`, `sha256` | Exact bytes in an existing or newly stored file inside the selected root. |
| `external` | `uri` | Explicit external domain-document reference. |
| `none` | No others | The Resource model has `hasdocument: false`. |

Under [Federation's snapshot rules][snapshots],
the producer MUST preserve known reference bases and content integrity
descriptors. Omission of this information means it was unavailable.

For a local document, OPTIONAL `base` supplies the base URI used to resolve
relative links inside that document. If the file was copied from an external
location, OPTIONAL `origin` records that original location. The copied
Version omits `<RESOURCE>url` because its document is local.

Both `base` and `origin`, when present, MUST be absolute URIs without embedded
credentials.

For `external`, `document.uri` MUST equal the Version's
`entity.<RESOURCE>url` exactly. A relative URI MUST have an explicit
absolute `document.base` on this descriptor.
Neither the containing file, catalog URL, Git repository URL nor `source.uri`
is an implicit base.

The OPTIONAL `document.size` and `document.sha256` record the external
document's byte count and digest as a pair. An omitted pair does not mean
zero bytes. When retrieving content with this pair, the consumer MUST
check both values and report `integrity_error` for a mismatch.
An external locator does not create a metadata alias.

A Version referencing a document MUST identify either local bytes or an
explicit external location. The consumer MUST report `invalid_package`
for a missing referenced local file.

A zero-byte local document MUST reference an actual zero-byte file, with
`size: 0` and SHA-256
`e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855`.

Consumers MUST NOT decode, reserialize, newline-convert or replace binary
and JSON bytes with an empty JSON wrapper. The Version's `contenttype`,
if present, describes the bytes independently of the file's extension.

For `hasdocument: false`, `document.kind` MUST be `none`. The Core document
attributes do not apply. Consumers MUST preserve and validate ordinary
model-admitted metadata named `<RESOURCE>`, `<RESOURCE>base64` or
`<RESOURCE>url` as metadata. Consumers MUST NOT decode or dereference it as
document content.

For a `document` request to such a Resource or Version, the consumer MUST
report `unsupported_operation` before resolving an alias. This differs
from a present zero-byte document.

## Reads and Core Document View

Core's [`doc` flag][core-doc] defines document-view
metadata. The `document` operation instead retrieves domain bytes.

An exact read starts at the Registry record and follows the necessary typed
collection indexes and selected child records. A Version read MUST NOT
require unrelated domain bytes. A consumer MAY scan a collection index in
memory; the format defines one complete index per collection, without
pagination. Inline objects require no read beyond their containing file.
Each followed external reference requires one read of its file.

If a configured limit prevents a consumer from reading the complete index
or the records needed for its request, the consumer MUST return
`limit_exceeded`. It MUST NOT return the subset already read as a complete
collection or use that subset to report a unique match. The inline nesting
depth within one file and the cumulative number of decoded metadata objects
are such limits, in addition to file count and byte limits.

The following table describes abstract results, not a common wire envelope.
The `entity` and `collection` rows define document-view metadata envelopes;
the other rows describe the result data. The consumer reports storage and
transport context separate from Core metadata:

| Operation | Envelope and materialization |
| --- | --- |
| `entity` | `kind` and `entity`, with descendant metadata recursively inlined and domain bytes excluded. |
| `collection` | `kind: "collection"`, `xid`, `complete: true`, and `entities`, a Core collection map. |
| `model` | Full interpreted `model`, original `modelsource`, and `resolvedmodelsource` and `modelbase` when present. |
| `capabilities` | The captured snapshot access capabilities. |
| `document` | Exact bytes, or an explicit external descriptor subject to caller policy. |

Every [materialized entity's `self`](../../core/spec.md#self-attribute)
MUST locate that entity in the returned envelope using the
[RFC 6901 fragment form](https://www.rfc-editor.org/rfc/rfc6901#section-6).
For example, a standalone Version has `self: "#/entity"`. Collection
members begin at `#/entities/<ID>`. XIDs are not rewritten.

Navigation MUST use a `#` JSON Pointer when the referenced entity or
collection is included in the output. An omitted target cannot be named by
a local pointer. A pointer into another record file is not document-local
navigation.

The consumer inlines all child metadata for Registry and Group results.
For an ordinary Resource, it inlines `meta` and all Version metadata.
The Resource's `metaurl` MUST locate its inlined Meta.
The Meta's `defaultversionurl` MUST locate the inlined default Version.
Under [Core's document-view rules][core-doc], the consumer MUST omit
projected default-Version attributes from the Resource and `documenturl`
from the returned entities. This does not alter the stored metadata or
Version document descriptor.

[Core's collection rules][core-collections-doc] permit omission of collection
URLs and counts. When present, they MUST describe the materialized maps,
including empty maps. For example, `versionsurl` identifies the inlined
`versions` map and `versionscount` gives its size. The consumer does not
generate an API `self` URL for this format.

A standalone ordinary Meta result includes its selected default Version
metadata in an envelope sibling, `related.defaultversion`. The Meta's
`defaultversionurl` MUST be `#/related/defaultversion`, and that Version's
`self` MUST locate the same object. This gives the local pointer a target
without requiring an absolute URL to an undefined native API.
For an alias Meta, the consumer omits that sibling and the default-Version
attributes.

Resource and Meta metadata reads follow Core's
[`xref`](../../core/spec.md#cross-referencing-resources) and
[document-view][core-doc] rules.
For a document-view metadata request to an alias's Version or Versions
collection, the consumer MUST report `unsupported_operation` and retain
Core's [`cannot_doc_xref`](../../core/spec.md#cannot_doc_xref) diagnostic.

For a document-bearing Resource, the consumer MAY support `document`
reads through one local alias hop. If it does not support that operation,
it reports `unsupported_operation`. Otherwise, it MUST NOT follow a second
alias. It reports `not_found` if the one-hop target does not exist or is
itself an alias. Policy, retrieval, integrity and missing internal file failures
have their own [outcomes](#completeness-and-integrity).

For a Resource request, the consumer uses the supplying Resource's Meta
`defaultversionid`. For an explicit Version request it uses exactly the
requested Version ID. For an alias, the supplying Resource is the one-hop
target. The consumer MUST NOT substitute a snapshot revision, index
position or highest Version string for the Core default.

The following table shows what each operation returns for an alias.
These results are not additional stored records:

| Request to an alias | Result |
| --- | --- |
| `entity` on the Resource or its Meta | Minimal source identity. The Resource's Meta retains `xref`, not target metadata. |
| `entity` on an alias Version or `collection` on the alias's `versions` | `unsupported_operation`, retaining Core `cannot_doc_xref`. |
| `document` on a metadata-only type or without one-hop support | `unsupported_operation` before target lookup. |
| Supported `document` on a document-bearing alias Resource or Version | The target's default or explicitly requested Version's bytes or external descriptor. |
| Supported `document` when the one-hop target is absent or itself an alias | `not_found`. The source metadata still exists. |

The consumer selects Resources using effective default-Version metadata,
applying one-hop alias semantics where applicable. It MUST use the
[federation label comparator](../federation/spec.md#selectors)
over the complete collection, and return `not_found` or `ambiguous` as
appropriate.
The selected metadata result still obeys document-view alias suppression.

## Completeness and Integrity

The root's `snapshot` object MUST contain `scope: "/"` and `completeness`,
either `linked` or `offline-complete`. Both classes MUST contain the complete
internal record/index/document graph. An `offline-complete` snapshot MUST NOT
contain external-only domain documents. Captured resolved model material MUST
permit offline interpretation in both classes.

The shared [snapshot classes](../federation/spec.md#snapshots-and-completeness)
distinguish snapshot completeness from the files visited by a selective read.

The value `scope: "/"` covers the modeled Registry. Completeness and
integrity checks cover files reached through the mapping's references,
rather than every file in the selected directory. Unreferenced project
files remain outside the graph.

Only the mapping's external record and index references and its
local-document descriptors identify files that belong to its stored Registry
graph. Together with inline references, which stay inside their containing
file, they are the graph's containment edges. For example, `registry.json`
links to a collection index, and a Version record links to its local
document file.

External catalog advertisements, provenance URLs and links embedded inside
domain bytes are not such references. Offline completeness does not require
copying every Registry mentioned by a catalog or following links inside
domain documents.

A full-graph validator is OPTIONAL and checks every referenced object.
For each opened metadata file, the consumer MUST validate the entire file,
including all inline records and indexes, even those outside the requested
path. The consumer MUST report `invalid_package` for malformed records or
indexes unless a more specific outcome applies. A selective read does not
require opening unrelated referenced files. The consumer MUST NOT report
that read as an independent audit of unvisited graph closure.

Consumers MUST verify the length and SHA-256 of every internally referenced
file they open before parsing or returning its bytes. An inline object has
no separate size or digest.
The bytes of its containing file cover it. Root bytes are captured once per
operation.
Their SHA-256 identifies that root serialization, not universal semantic
identity or publisher authenticity.

The root pins separate metadata files and local document bytes through
their references. For an external document, it pins the locator and any
supplied integrity pair, not arbitrary bytes retrieved later. Newly
published states MUST be complete without replaying a prior snapshot.
Shared content reuse does not relax closure.

The consumer MUST report `invalid_package` for missing indexed objects,
invalid kinds, invalid model types or inconsistent defaults. It MUST
report `not_found` for an absent requested member unless the model or a
reference requires that member. It MUST report `integrity_error` if
complete, stable bytes do not match the descriptor's size or digest.
For File reads, the consumer applies the
[File binding's consistency rules](file.md#containment-and-concurrent-changes)
to distinguish a stable mismatch from an observed mutation. The
[Git binding's error rules](git.md#errors-and-security) distinguish initial
acquisition failure from an object that cannot be read after pinning.
Consumers MUST NOT return empty collections or retry another profile to hide
these failures.

## Security

All data in a [package](../federation/spec.md#notations-and-terminology), the
stored mapping and its referenced documents, is untrusted.

Producers MUST use regular files and real directories. They MUST NOT use
symlinks, reparse points, parent paths, device names, alternate data streams
or OS aliases.

Consumers MUST enforce selected-root containment before reading bytes.

Consumers MUST validate `href` under the
[storage path rules](#root-and-storage-paths) before reading a referenced
file.

Bindings define access to the selected root and race protection. Consumers
MUST impose explicit file, byte, and traversal limits. Traversal limits cover
inline nesting depth, counted within each containing file, and the cumulative
number of decoded metadata objects. Integrity checks do not
ensure authorized filesystem access or establish publisher trust. Before
retrieving an external URI, the consumer MUST check that destination against
its access policy and use only credentials authorized for that destination.

## References

- [xRegistry Core](../../core/spec.md) and [Model](../../core/model.md),
  repository revision of this draft.
- [xRegistry HTTP document/metadata distinction](../../core/http.md#resource-metadata-vs-resource-document).
- [Shared federation contract](../federation/spec.md).
- [JSON Pointer, RFC6901](https://www.rfc-editor.org/rfc/rfc6901).
- [JSON Schema Draft 2020-12](https://json-schema.org/draft/2020-12/json-schema-core).

[snapshots]: ../federation/spec.md#snapshots-and-completeness
[core-id]: ../../core/spec.md#singularid-id-attribute
[core-xid]: ../../core/spec.md#xid-attribute
[core-ancestorid]: ../../core/spec.md#ancestorid-attribute
[core-doc]: ../../core/spec.md#doc-flag
[core-collections-doc]: ../../core/spec.md#collections-in-document-view
