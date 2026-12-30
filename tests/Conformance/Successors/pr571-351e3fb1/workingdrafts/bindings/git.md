# xRegistry Git Federation Binding

<!-- words: fullref oid oids sha256 symlinks reparse gitlink gitlinks -->
<!-- words: submodule submodules lfs smudge checkout filesystem filenames -->
<!-- words: modelsource hasdocument xids worktree refspec -->
<!-- words: documenttree filestore gitattributes gitrepository gitrevisions -->
<!-- words: gitstore href py scm ssh workingdrafts -->
<!-- words: powershell adoc gitformat -->

## Abstract

This binding defines how a consumer reads one xRegistry snapshot from a Git
repository. The consumer selects and pins a commit, then reads the
[directory mapping format](mapping.md) directly from Git objects.

**Status:** Unreleased working draft. This binding is not part of a released
xRegistry specification.

## Table of Contents

- [Scope and Conventions](#scope-and-conventions)
- [Motivation and Example](#motivation-and-example)
- [Advertisement](#advertisement)
- [Revision and Object Selection](#revision-and-object-selection)
- [Read Operations](#read-operations)
- [Unsupported Indirections](#unsupported-indirections)
- [Errors and Security](#errors-and-security)
- [References](#references)

## Scope and Conventions

The key words "MUST", "MUST NOT", "REQUIRED", "SHALL", "SHALL NOT", "SHOULD",
"SHOULD NOT", "RECOMMENDED", "MAY", and "OPTIONAL" in this document are to be
interpreted as described in [RFC 2119](https://www.rfc-editor.org/rfc/rfc2119).

This binding implements the read contract of
[federation](../federation/spec.md#read-operations), using
[Core](../../core/spec.md) and [Model](../../core/model.md) at the repository
revision of this draft. The Core wire version is `1.0-rc4`.
Write-through, synchronization, checkout, builds, and repository execution
are outside its scope. Publishing a mapped tree is separate from selecting
and reading it through this binding.

## Motivation and Example

A Git repository can store a Registry alongside the project metadata that
defines or consumes it. A release can pin the approved Registry state to a
commit and retain that state even if the branch or tag later moves. Within
the commit, the [directory mapping format](mapping.md) keeps Registry
metadata separate from domain bytes.

For example, a repository at `https://example.com/registries.git` can store
the mapping under `xregistry`. When a consumer selects `refs/tags/release-1`
and requests `/documents/main/assets/item/versions/v1`, the resolver pins the
tag's commit before reading the corresponding Git blobs. The resolver does
not read working-tree files or use a Git timestamp to select the default
Version of a Resource.

The resolver can run in the consumer or in a federating API server. When it
runs in the server, the consumer uses a standard xRegistry API and the server
reads the source through this binding. The shared
[hosting models](../federation/spec.md#design-hosting-models) define that
choice. Repository acquisition and source policy remain separate from the
Core metadata returned to the consumer.

## Advertisement

The advertisement's `binding` MUST be `git`. Its `endpoint` MUST be an
absolute HTTPS repository URL with a host and MUST NOT contain credentials,
a query or a fragment. Native Git, SSH, `file:`, `git+https:` and remote-helper
transports are not part of this binding. A web page URL is not implicitly a
repository.

This version recognizes the following `parameters` members:

| Parameter | Constraint |
| --- | --- |
| `revision` | REQUIRED string: full Git ref or complete SHA-1/SHA-256 object ID. |
| `path` | OPTIONAL portable relative directory. Default `xregistry`. `""` selects the repository tree root. |

A full ref MUST begin with `refs/` and pass Git's
[`check-ref-format` rules][git-ref-format].
For example, `refs/heads/main` and `refs/tags/release-1` are valid.
The resolver MUST NOT accept:

- `HEAD`.
- Branch shorthand.
- Abbreviated object IDs (OIDs).
- Reflog selectors.
- Revision ranges.
- `~` or `^` expressions.
- `:<path>` expressions.

A complete object ID consists of exactly 40 or 64 hexadecimal characters,
according to the repository's [object format][git-objects]. The resolver
records the pin in lowercase. A full ref, by contrast, selects an
object but does not itself provide an immutable pin.

A nonempty `path` MUST use `/`-separated portable directory components.
Components MUST be 1 to 64 ASCII letters, digits, `_`, `-`, or `.`, begin with
a letter, digit or `_`, and MUST NOT end in `.`. A component MUST NOT have a
case-insensitive Windows device name (`CON`, `PRN`, `AUX`, `NUL`, `COM1`
through `COM9`, or `LPT1` through `LPT9`, including before an extension).
Leading/trailing separators, empty components, `.` and `..`, backslashes,
colon/drive names, URI escapes and OS aliases are forbidden. This constraint
applies to the storage root locator, not to Core entity IDs.

This advertisement selects `xregistry` at the commit resolved from
`refs/tags/release-1`:

```json
{
  "binding": "git",
  "endpoint": "https://example.com/registries.git",
  "parameters": {
    "revision": "refs/tags/release-1",
    "path": "xregistry"
  }
}
```

Under [Registry advertisement selection][selection], the resolver
validates common fields before filtering. Only after ranking
and selection does it check the selected advertisement's
[parameters](../models/registry/spec.md#514-parameters), before accessing
the repository. It MUST report `unsupported_operation` for an unknown
parameter name before checking recognized values. It reports
`invalid_package` for a missing or invalid `revision`. It MUST NOT remove
a parameter and retry or switch advertisements in the same operation.
Caller policy controls authentication and endpoint authorization.

## Revision and Object Selection

A producer MUST publish a complete document-tree mapping at the advertised
path in one commit.

The resolver MUST establish one repository context using the selected HTTPS
endpoint and the caller's access policy. It can fetch into an isolated
object store, but MUST NOT create or execute a working tree. Any acquisition
MUST be explicit, bounded, and complete for the requested operation.

The resolver MUST resolve the exact full ref or complete object ID in
`parameters.revision` once. This binding requires an
[exact ref path][git-exact-ref], not Git's search for alternative names.
Lightweight tags and branches select their referenced object. The resolver
MUST [peel annotated tags recursively][git-revisions]. If the resulting
non-tag object is present but is not a commit, the resolver MUST report
`invalid_package`.
[Errors and Security](#errors-and-security) distinguishes absence from
failed acquisition.

The resolver MUST record the resulting complete commit OID and retain that
pin for the entire operation, including model, label and document reads.
A caller selects the same state in a later operation by supplying the
pinned commit object ID as `parameters.revision`. If the ref moves, the
resolver MUST retain the original pin and MUST NOT resolve the ref again.
The resolver MUST NOT substitute another commit if the selected commit
becomes inaccessible.

For example, let `A` and `B` denote different complete commit OIDs
(symbolic placeholders, not valid command arguments):

| Time | Selection and reads |
| --- | --- |
| Start | `refs/tags/release-1` resolves to `A`. The operation pins `A`. |
| Ref moves | The tag now resolves to `B`. Metadata and document reads still use `A`. |
| A pinned object becomes unavailable | `inconsistent_snapshot`. The operation does not substitute `B`. |

Starting at the pinned commit's tree, the resolver MUST walk `path` with
case-sensitive Git tree-name comparison. Every component MUST be a tree.
The selected tree MUST contain the format root `registry.json`.
The resolver MUST resolve each internal `href` inside the selected tree.
It compares each component's UTF-8 bytes with the Git tree-entry name
without URI decoding, case folding or Unicode normalization. The format's
[portable case-collision check](mapping.md#root-and-storage-paths) does not
change lookup.

A producer can add a Registry mapping to an existing repository tree by
committing `registry.json` and any metadata files it references. Existing
content keeps its paths. The mapping defines the Group, Resource and Version
hierarchy independently of the physical directory layout. Files outside that
mapping's references do not participate in the Registry's closure.

The resolver MUST read `registry.json`, separate records and indexes, and
local documents as blob payloads. It validates every inline record and
index in each metadata blob it reads.
The resolver MUST NOT use checkout bytes, text conversion, clean/smudge filters
or Git attributes to obtain the bytes. It MUST NOT use LFS downloads,
hooks, external diff commands, build steps or repository code.
Blob modes `100644` and `100755` both denote data; executable permission does
not authorize execution. The resolver MUST verify Git object type and identity,
as well as the format's descriptor size and SHA-256.

A [Git OID][git-objects] identifies the typed Git object, including its
header. It is distinct from a document SHA-256 and a Core `versionid`.
For each read result, the separate
[origin context](../federation/spec.md#read-operations) MUST distinguish
the repository endpoint, selected root path, requested revision and resolved
commit. These values neither become
`self` nor modify the selected entity XID.

## Read Operations

The native resolver MUST implement the
[common read operations](../federation/spec.md#read-operations). Logical
reads follow the shared format's rules for
[indexes and records](mapping.md#record-and-index-documents),
[model and capabilities](mapping.md#model-and-capabilities),
[documents](mapping.md#documents),
[Core document-view assembly](mapping.md#reads-and-core-document-view)
and [integrity](mapping.md#completeness-and-integrity).
This binding defines no checkout-specific or Git-specific entity
serialization.

The mapped Registry's enabled capabilities identify
[who performs federation resolution](../federation/spec.md#signaling-who-performs-resolution).
Consumers read a `producer` view directly. They use `consumer` resolution
when the enabled capabilities omit `federation`. Otherwise they apply the
linked rules.

For an explicit XID, the resolver MUST NOT retrieve unrelated domain
documents. For [label selection](../federation/spec.md#selectors), it MUST
look up the exact key, compare the literal value under the shared rules
and inspect all necessary index and member metadata before asserting
uniqueness. Neither tree ordering nor a Git tag determines the default
Resource Version, whose choice follows
[Core default selection](../../core/spec.md#default-version-of-a-resource).

Both linked and offline-complete snapshots MUST contain every internal graph
object in the selected commit. An offline-complete snapshot also contains
all declared document bytes locally. Linked external document locators
require a separate caller-authorized retrieval, not an implicit Git fetch.
Relative domain links use the format's explicit base, not the repository URL.
Core [`xref`](../../core/spec.md#cross-referencing-resources) resolves only
inside this captured Registry and is one-hop.

## Unsupported Indirections

The resolver applies these rules to objects on the selected root path
and the internal graph it traverses. Git defines the
[entry modes][git-modes]; this binding defines the outcomes:

| Git object or indirection | REQUIRED outcome |
| --- | --- |
| Mode `120000`, a symbolic link | `policy_denied`. The resolver MUST NOT follow the link or treat its target string as metadata. |
| Mode `160000`, a submodule gitlink | `unsupported_operation`. The resolver MUST NOT initialize or fetch the submodule. |
| Git LFS signature in a blob (see below) | `unsupported_operation`. The resolver MUST NOT substitute content through a filter or network retrieval. |
| A tree entry exists but its pinned object is unavailable | `inconsistent_snapshot`. The resolver MUST NOT fetch the object implicitly or resolve the ref again. |
| Wrong tree/blob type or malformed tree entry | `invalid_package`. |

[Git LFS v3.7.0][git-lfs-pointer] defines the pointer format. In this binding
the resolver rejects a blob whose first line is
`version https://git-lfs.github.com/spec/v1`, even if the rest of the
blob is not a valid pointer. That line can end at EOF or be followed by LF
or CRLF. If a domain document needs those literal bytes, its producer
needs a different binding. `.gitattributes` does not override this rule.

Submodules and LFS files outside the selected graph do not invalidate the
selected tree. A full snapshot validator traverses the entire declared
closure. A selective resolver checks all inline objects in the metadata
blobs it reads, without opening unrelated blobs.

## Errors and Security

The resolver reports `not_found` if reliable evidence establishes that
the requested ref or initial commit does not exist in the selected
repository context. If the resolver cannot complete acquisition before
pinning, it reports `unavailable` unless a more specific policy, integrity
or limit outcome applies. A missing backing object does not by itself establish
that the initial selection is absent.

After pinning, the resolver reports `not_found` if an otherwise readable
tree does not contain the selected directory or its `registry.json`. It
reports `invalid_package` if that tree does not contain an entry named by
an internal reference, or `inconsistent_snapshot` if it cannot read a
needed pinned object.
It reports `integrity_error` for a descriptor or Git object identity
mismatch, and `unsupported_version` for an unsupported Core or format
version. For Resource, label and document failures the resolver reports the
[common Federation outcomes](../federation/spec.md#errors).

Resolvers MUST enforce HTTPS authentication, certificate, redirect and
credential-scoping policy during acquisition. They MUST disable unsupported
protocols, repository-controlled execution and implicit lazy fetching.

The resolver MUST prevent local object-store alternates, replacement
objects, grafts, untrusted configuration includes, and filesystem
indirections from changing the selected graph or bypassing the permitted
storage boundary.

A resolver using Git subprocesses MUST pass validated arguments directly
without shell evaluation and MUST isolate unsafe configuration and
environment settings.

The resolver MUST apply explicit resource limits to acquisition, tag peeling,
tree traversal and object reads. It reports
[`limit_exceeded`](../federation/spec.md#errors) if it exhausts a configured
bound. The resolver MUST NOT report an exhausted limit or incomplete
acquisition as a successful empty result or use either condition to
justify fallback to another profile.

A Git content identity verifies content, not the publisher's identity.
Signature and repository trust policies are separate.

## References

- [Shared federation](../federation/spec.md).
- [Directory mapping format](mapping.md).
- [Git objects](https://git-scm.com/book/en/v2/Git-Internals-Git-Objects).
- [Git 2.56.1 revision syntax][git-revisions].
- [Git repository layout](https://git-scm.com/docs/gitrepository-layout).
- [Git LFS v3.7.0 pointer specification][git-lfs-pointer].

[selection]: ../models/registry/spec.md#62-advertisement-selection
[git-revisions]: https://github.com/git/git/blob/v2.56.1/Documentation/revisions.adoc#specifying-revisions
[git-ref-format]: https://github.com/git/git/blob/v2.56.1/Documentation/git-check-ref-format.adoc#description
[git-exact-ref]: https://github.com/git/git/blob/v2.56.1/Documentation/git-show-ref.adoc#options
[git-objects]: https://github.com/git/git/blob/v2.56.1/Documentation/gitformat-loose.adoc#loose-objects
[git-modes]: https://github.com/git/git/blob/v2.56.1/Documentation/git-fast-import.adoc#filemodify
[git-lfs-pointer]: https://github.com/git-lfs/git-lfs/blob/v3.7.0/docs/spec.md#the-pointer
