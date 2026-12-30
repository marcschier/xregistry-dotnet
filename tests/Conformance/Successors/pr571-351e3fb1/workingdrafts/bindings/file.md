# xRegistry File Federation Binding

<!-- words: filesystem symlinks reparse unc sha256 percent-encoded -->
<!-- words: filenames href uri oid oci modelsource hasdocument -->
<!-- words: documenttree filestore localhost posix py realpath symlink -->
<!-- words: mnt nas -->
<!-- words: powershell workingdrafts -->

## Abstract

This binding defines how a consumer reads a Registry snapshot from a selected
filesystem directory. The directory contains either a document-tree mapping
or an OCI image layout. Neither format requires an xRegistry server.

**Status:** Unreleased working draft. This binding is not part of a released
xRegistry specification.

## Table of Contents

- [Scope and Conventions](#scope-and-conventions)
- [Motivation and Example](#motivation-and-example)
- [Advertisement and File URI](#advertisement-and-file-uri)
- [Layout Selection and Reads](#layout-selection-and-reads)
- [Containment and Concurrent Changes](#containment-and-concurrent-changes)
- [Errors](#errors)
- [References](#references)

## Scope and Conventions

The key words "MUST", "MUST NOT", "REQUIRED", "SHALL", "SHALL NOT", "SHOULD",
"SHOULD NOT", "RECOMMENDED", "MAY", and "OPTIONAL" in this document are to be
interpreted as described in [RFC 2119](https://www.rfc-editor.org/rfc/rfc2119).

The [Federation read contract](../federation/spec.md#read-operations),
[Core](../../core/spec.md) and [Model](../../core/model.md) define the
read semantics. Core and Model refer to the repository revision of this
draft. The Core wire version is `1.0-rc4`.
Filesystem mutation, synchronization, file watchers, and HTTP facades are
outside the scope of this binding.

## Motivation and Example

A local snapshot supplies metadata and documents when a consumer cannot
reach a remote service. Deployment tooling can use the same snapshot as a
fixed input. The resolver reads it from an existing directory without
requiring an xRegistry server to interpret requests.

For example, `file:///D:/registry-snapshots/first` with
`layout: "document-tree"` selects that directory's `registry.json`.
A `document` request for `/documents/main/assets/item/versions/v1` follows
the record and index references and reads the selected document bytes.
An `entity` request for the same XID reads metadata. Alternatively,
`layout: "oci-layout"` and `reference: "release-1"` select one snapshot
from an OCI layout at the same kind of local location.

The directory can reside on local storage, network-attached storage (NAS),
or another file share exposed by the operating system as a mounted
filesystem. For example, `file:///mnt/team-registry` can select a mounted
share on a POSIX host, while `file:///R:/team-registry` can select a Windows
mapped drive. Mounting the share and configuring its credentials are
operating-system tasks, not operations defined by this binding.

These paths select shares that the operating system has already mounted.
They do not enable remote-authority URIs such as `file://nas/team-registry`.
The authority and containment rules in the "Advertisement and File URI" and
"Containment and Concurrent Changes" sections also apply to mounted shares,
including the restrictions on symlinks and reparse points.

Consumers can read either format directly. A federating API server can also
read the directory as a source and return ordinary xRegistry responses to its
client. The shared [hosting models](../federation/spec.md#design-hosting-models)
describe both arrangements.

In either arrangement, the directory remains mutable unless its storage
provides an immutable snapshot. The containment, digest, and concurrent-change
rules in the "Containment and Concurrent Changes" section therefore apply to
both.

For example, `file:///D:/example/portable` selects the directory containing
`registry.json` when `layout` is `"document-tree"`. To read
`/documents/main/assets/item/versions/v1`, the resolver verifies the objects
it consumes. A full-graph validator checks every object in the declared graph.
The root record's digest identifies its bytes, not an immutable filesystem
snapshot.

## Advertisement and File URI

The advertisement's `binding` MUST be `file`. Its `endpoint` MUST be an
absolute file URI identifying the selected directory, under
[RFC 8089 §2][file-uri-syntax]. The endpoint MUST NOT contain user
information, embedded credentials, a query or a fragment.

This binding restricts [RFC 8089's definition of locality][file-locality].
The resolver treats an absent `file-auth` (as in `file:/mnt/team` or
`file:///mnt/team`) and `localhost` as local. It MUST report `policy_denied`
for any other host, including a Universal Naming Convention (UNC) server
or a host name that resolves to the local machine.
A separately named extension can define a remote filesystem access policy.
An implementation MUST NOT infer such a policy from this profile.

This version recognizes the following `parameters` members:

| Parameter | Constraint |
| --- | --- |
| `layout` | REQUIRED, exactly `document-tree` or `oci-layout`. |
| `reference` | REQUIRED for `oci-layout`, forbidden for `document-tree`. An [OCI tag or `sha256` digest](oci.md#2-advertisement-and-root-selection). |

Under [Registry advertisement selection][selection], the resolver
validates common fields before filtering. It checks
[parameters](../models/registry/spec.md#514-parameters) only after ranking
and selection, before accessing the directory. It MUST report
`unsupported_operation` for an unknown parameter name before checking
recognized values. It reports `invalid_package` for a missing or malformed
REQUIRED value. The resolver MUST NOT remove a parameter and retry or try
another advertisement in the same operation.

The resolver MUST NOT infer a layout from the directory's files or switch
layouts after a failure. When an OCI layout contains several snapshots,
`reference` selects the root; directory-entry order does not.

These advertisements select a document tree on Windows and a tagged OCI
snapshot on a POSIX host, respectively:

```json
{
  "binding": "file",
  "endpoint": "file:///D:/registry-snapshots/first",
  "parameters": {
    "layout": "document-tree"
  }
}
```

```json
{
  "binding": "file",
  "endpoint": "file:///var/lib/xregistry/layout",
  "parameters": {
    "layout": "oci-layout",
    "reference": "release-1"
  }
}
```

For a Windows root, the initial path component is a drive designator,
as in `/D:/registry-snapshots/first`. [RFC 8089 Appendix E.2][file-uri-drive]
describes drive-letter URI forms. This
binding excludes drive-relative paths and legacy `C|` spellings. A drive
designator belongs to the endpoint, not to a root-relative mapping `href`.

The resolver MUST validate URI escapes and reject encoded separators
before decoding the path as UTF-8. It MUST decode the path exactly once
under [RFC 3986 §2.4][uri-decode]. The UTF-8 requirement is specific to
this binding; [RFC 8089 §4][file-uri-encoding] describes filename encoding.

After decoding, the resolver MUST reject NUL and other control characters,
backslashes, empty interior components, `.` and `..`, and nested drive
designators or device prefixes. It allows the initial drive designator of
an absolute Windows root and a single terminal slash for a directory URI.
For a Windows path, the resolver MUST also reject alternate data streams,
components that end in a space or period, and Windows-reserved names.

The resolver reports `invalid_package` for malformed File advertisements,
including embedded credentials, malformed escapes or invalid decoded UTF-8.
For an otherwise valid URI, it reports `policy_denied` for a disallowed
host, path or root. If the endpoint otherwise conforms but the host cannot
interpret its path form, the resolver reports `unsupported_operation`.
It MUST NOT reinterpret the path as a different filesystem root.

The selected directory's spelling locates the snapshot. Directory mappings
separate entity IDs from native filenames, while OCI layouts use
digest-based storage names.

## Layout Selection and Reads

A producer MUST provide a complete internal graph in one explicitly
declared layout, whether the snapshot is linked or offline-complete.
A consumer MUST identify the layouts it supports and apply the metadata,
document, containment and consistency rules for each. Support for one
layout does not imply support for the other.

For `document-tree`, the selected directory MUST contain `registry.json`.
The resolver follows the directory mapping's
[record and index](mapping.md#record-and-index-documents),
[model and capabilities](mapping.md#model-and-capabilities),
[document](mapping.md#documents),
[read and selection](mapping.md#reads-and-core-document-view)
and [integrity rules](mapping.md#completeness-and-integrity).
Every internal `href` is
[relative to this directory](mapping.md#root-and-storage-paths), including
references in nested records. The resolver does not append `xregistry`
to the selected directory.

Both layouts can carry the selected Registry's
[resolution-owner capability](../federation/spec.md#signaling-who-performs-resolution).
A consumer MUST NOT repeat catalog resolution for a `producer` view.
The consumer uses `consumer` resolution when the Registry's enabled
capabilities omit `federation`. Otherwise it applies the linked rules.

A producer can add a document tree without moving existing files. It can embed
metadata records and indexes in `registry.json`, place them alongside existing
files, or keep them in a separate metadata directory. A local document
reference can point anywhere inside the selected root. The format does
not require `records/`, `indexes/` or `documents/` directories.
Unreferenced files are outside the Registry view.

For `oci-layout`, the resolver MUST select, verify and pin the root under
the [OCI image-layout rules](oci.md#22-image-layout-selection). Those rules
govern tag ambiguity and selection by digest. Other roots in the directory
are separate snapshots. The resolver MUST follow the OCI rules for
[descriptor verification](oci.md#3-media-types-and-descriptor-rules),
[nested indexes, bounds and routing](oci.md#4-containment-and-range-shards)
and [containment closure](oci.md#54-snapshot-completeness).

The layout index is a local entry point. The resolver reports `not_found`
for an absent, directly requested root digest not listed in the layout.
If a selected layout descriptor references a missing root blob, or a
followed internal reference names a missing blob, the resolver MUST
report `invalid_package` under the
[OCI binding's error rules](oci.md#8-errors-and-security), including for a
linked snapshot. The resolver MUST NOT retrieve a missing internal blob
from a Distribution endpoint to complete a File read.

Both modes return the same logical Core metadata and document bytes, subject
to the selected snapshot. Resource defaults come from Core metadata, not
file modification time, under
[Core default selection](../../core/spec.md#default-version-of-a-resource).
Equal XIDs in different directories belong to different Registry contexts.

External domain-document links are explicit. Retrieving one requires
separate caller authorization and the selected format's locator and
integrity checks. A relative external locator in the
[directory mapping](mapping.md#documents) uses the descriptor's absolute
`base`; the [OCI layout](oci.md#53-version-documents-and-placeholders)
stores an absolute external locator.
The resolver MUST confine all internal `href` paths to the selected root.

Linked snapshots permit external-only domain documents. Offline-complete
snapshots do not and MUST satisfy the selected layout's offline content
closure rules. Neither class implies following catalog advertisements,
rewriting `xref` into a filesystem link, or fetching arbitrary domain links.

## Containment and Concurrent Changes

The caller MUST authorize a filesystem boundary before the resolver opens
the selected directory. The resolver MUST verify that the directory is
within that boundary, then constrain all internal reads to that selected
root. A string prefix test is insufficient: `root-other` is not inside
`root`.

The resolver MUST check every directory component, including components of
the selected root, for symlinks and Windows reparse points. Internal objects
MUST be regular files. The resolver MUST NOT follow symlinks, junctions,
mount-point reparse records, or other path redirections. It MUST NOT
read device files, pipes, sockets, and alternate data streams as snapshot
content.
The resolver MUST NOT use case folding, short-name aliases or reserved OS
names to select a different object. This check concerns the storage path,
not the spelling of a Core ID, which is looked up case-sensitively.

The resolver MUST preserve stored path spellings. If two distinct stored
paths checked during an operation resolve to the same directory entry
because the selected filesystem treats their Unicode spellings as equal,
the resolver MUST reject the package as `invalid_package`. Equal file bytes
or distinct directory entries that are hard links do not establish a name
collision. This check applies to filesystem lookup, not to the spelling or
comparison of paths in the layout itself.

Before interpreting bytes, the resolver MUST establish that the actual opened
objects are contained within the selected root. When a hostile process can
change paths concurrently, containment requires directory/handle-relative
no-follow access, equivalent platform protection, or a private immutable
copy made before resolution. Checking `realpath` before opening a mutable
pathname is insufficient. Hard links also provide no immutability guarantee:
a writer outside the directory can still change shared content.

For document-tree reads, the resolver MUST capture the root record once and
retain its exact-byte SHA-256. The root pins separate metadata files and
local document bytes through their references. For an external document,
it pins the locator and any supplied integrity pair, not arbitrary bytes
retrieved later. The resolver validates
[each opened metadata file](mapping.md#completeness-and-integrity),
including all its inline records and indexes.

For OCI reads, the resolver MUST retain the selected root digest and verify
each descriptor it follows. A selective read does not audit unopened files.

A directory that is read-only to the resolver can still change through
another writer. Read-only access therefore does not establish an atomic
snapshot.

The resolver MUST detect incomplete logical reads and changes during open/read
operations or to already captured selection state. A nonempty
operating-system read that returns fewer bytes than requested is progress.
The resolver MUST continue as needed to complete the logical read. Reaching
normal end of file on a stable file completes the read, even if the file is
shorter than the descriptor declares. The resolver MUST report
`inconsistent_snapshot` if the logical read is interrupted or otherwise
incomplete, or if it observes a change. If the read yields complete,
stable bytes that do not match the descriptor's size or digest, the
resolver MUST report `integrity_error`.

The resolver MUST establish that all bytes used by the operation are
coherent with the selected root. If it can establish coherence without an
immutable filesystem snapshot guarantee, it MAY return the result and MUST
report it as live with no immutable filesystem pin.

If the resolver cannot establish coherence, it MUST capture a private
stable snapshot that establishes coherence or report the applicable
[error](#errors). If it cannot establish coherence and no more specific
failure applies, it reports `inconsistent_snapshot`. It MUST NOT return
incomplete or unverifiable bytes as a successful read.

Coherence for one operation does not establish an immutable filesystem
snapshot or an atomic capture of the upstream Registry. The consumer
MUST NOT use consistent file timestamps alone to advertise such a capture.

For example, after capturing a root and its referenced descriptor:

| Observed read | Outcome |
| --- | --- |
| All bytes used by the operation are coherent with the captured root, but the filesystem provides no immutable snapshot guarantee | The resolver can return a live result with no immutable filesystem pin. |
| The resolver cannot establish coherence and no more specific failure applies | The resolver captures a private stable snapshot that establishes coherence or reports `inconsistent_snapshot`. |
| The read reaches normal end of file after 80 bytes from a stable file, but the descriptor declares 100 bytes | `integrity_error`. |
| A complete, stable file differs from the descriptor's size or digest | `integrity_error`. |
| The file changes during the read or the logical read is incomplete | `inconsistent_snapshot`. |

The resolver MUST NOT select a newer root in response to these outcomes.

A producer SHOULD construct a complete snapshot separately and then make
it available atomically using platform-appropriate synchronization. Updating
files in place while readers traverse them does not establish completeness.
Retaining immutable old files can let readers with an older pinned root
complete without mixing revisions.

The [origin context](../federation/spec.md#read-operations) MUST identify
the file URI, layout, and selected root hash or digest,
plus whether an immutable filesystem snapshot guarantee is present.
It MUST NOT replace entity XIDs, Resource Version IDs, or Core navigation.

## Errors

The resolver reports the following outcomes:

| Condition | Outcome |
| --- | --- |
| Selected directory or initial document-tree root absent | `not_found`. |
| Malformed advertisement, including user information, embedded credentials or invalid decoded UTF-8 | `invalid_package`. |
| Missing file or blob referenced internally or by the selected layout descriptor | `invalid_package`. |
| Distinct stored paths resolve to the same directory entry because of Unicode name equivalence | `invalid_package`. |
| Complete, stable bytes do not match the descriptor's byte length or digest | `integrity_error`. |
| Observed concurrent mutation, incomplete logical read or inability to establish coherence without a more specific failure | `inconsistent_snapshot`. |
| Host other than `localhost`, unauthorized root, disallowed path component, traversal, symlink or reparse point | `policy_denied`. |
| Unsupported selected parameter or layout operation, or a valid path form the host cannot interpret | `unsupported_operation`. |
| Unsupported Core or package version | `unsupported_version`. |
| Exhausted path, count or byte limit | `limit_exceeded`. |

OCI layout root selection follows the
[OCI binding](oci.md#22-image-layout-selection).
Entity absence and selector ambiguity follow the
[common federation outcomes](../federation/spec.md#errors).
The resolver reports `unavailable` for other I/O failures unless a more
specific outcome applies. It does not switch layouts, retry another profile
or report a successful empty collection after a failure.

## References

- [Shared federation](../federation/spec.md).
- [Directory mapping format](mapping.md).
- [OCI layout and native binding](../bindings/oci.md).
- [File URI scheme, RFC8089](https://www.rfc-editor.org/rfc/rfc8089).
- [URI syntax, RFC3986](https://www.rfc-editor.org/rfc/rfc3986).

[file-uri-syntax]: https://www.rfc-editor.org/rfc/rfc8089#section-2
[selection]: ../models/registry/spec.md#62-advertisement-selection
[file-locality]: https://www.rfc-editor.org/rfc/rfc8089#section-3
[file-uri-drive]: https://www.rfc-editor.org/rfc/rfc8089#appendix-E.2
[file-uri-encoding]: https://www.rfc-editor.org/rfc/rfc8089#section-4
[uri-decode]: https://www.rfc-editor.org/rfc/rfc3986#section-2.4
