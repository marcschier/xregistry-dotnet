# Git binding completion and evidence scope

The binding remains managed-only: no Git/helper process, checkout, hooks,
filters, LFS/submodule acquisition, local repository configuration, alternates,
replacement objects or grafts are consulted at runtime. See
[Managed Git](managed-git.md), [the design decision](adr/0003-pure-managed-git.md)
and [Git interoperability evidence](git-interoperability.md).

## Acquisition and immutable selection

`GitSmartHttpClient.FetchAsync` explicitly acquires one verified, bounded,
self-contained commit/tag object set. It supports v2 and legacy v0/v1 framing,
including a service banner and version-1 marker. Full refs and complete OIDs
are selection inputs; the verified commit remains pinned afterwards.

If the selected object or an annotated-tag target is absent before a commit is
resolved, acquisition reports `GitFailure.PathNotFound`. The Publication
adapter maps that failure to `not_found`. Once the commit is resolved, a
missing root tree or selected descendant object reports `GitFailure.MissingObject`
and maps to `inconsistent_snapshot`. A remote fatal response remains a transport
failure because it does not establish that the object is absent.

`GitFetchOptions.MaxReferences` bounds both references and advertised
capabilities. Capability overflow now fails before any fetch, rather than using
only the larger packet-framing allowance as an accidental capability limit.
The control-byte and ref-count limits are independent and inclusive. Deadlines
cover response bodies, and caller cancellation remains distinct from success.

The existing SHA-1 policy is unchanged: network acquisition requires an
independently trusted `TrustedRegistryRootSha256`, never a digest obtained from
the same untrusted response. SHA-256 object format does not make Git OIDs
equivalent to raw Document SHA-256, Core Version IDs or publisher signatures.

Authentication denial and redirects terminate acquisition without a fallback
or a request to the redirect target. The explicit credential callback sees only
the configured repository origin. Normal certificate validation and the shared
actual-address policy are not bypassed to facilitate tests.

## Git-backed mapping reads

After acquisition, `GitDocumentTreeReader` reads exact objects beneath the
selected tree, and `DirectoryMapping` owns the common model/view/selection and
closure semantics. The reader context separates repository `Source`, storage
`RootPath`, `RequestedRevision` and immutable commit `Revision`.
Unfiltered Directory Mapping collections write one member at a time to a
bounded response. If the response cannot fit another member, the reader
stops before materializing it. Version collections still validate their
Version set before writing the response.
Before opening a referenced metadata or Document blob, Directory Mapping
checks the pinned size against the remaining aggregate byte budget. It reads
at most one byte past the pin to detect an overlong blob. Each read,
including the unpinned root, also stops after a one-byte probe at the
remaining aggregate limit. Raw Document responses must fit the result
byte limit.

Label selection charges the read work budget when validating keys and
comparing literal values. Current public composition tests verify literal
label values, later-member
ambiguity/errors, default selection, one-hop aliases, explicit external
descriptors and their original URI base. An offline-complete mapping cannot
hide an external Version. `DirectoryMapping.ValidateAsync` performs full
declared-closure validation over a Git reader; an ordinary successful selective
read is not a substitute for that operation.

Missing tree names and unavailable pinned objects remain different outcomes.
Selected symlinks/gitlinks fail without following them, while unrelated
indirections do not invalidate readable ordinary/executable-mode data.
Present wrong object kinds, contradictory tag declarations and unsupported
Core/mapping versions are rejected. A verified Git object does not waive the
mapping's independent exact-byte descriptor SHA-256.

## Important scope and qualification distinctions

Commit acquisition precedes the XID request and may transfer other objects in a
self-contained pack. The later XID traversal is selective and does not open
unrelated domain Documents. This module does **not** claim target-aware minimal
network transfer, blob filtering or implicit lazy fetching; those are different
acquisition features. `PinnedReadsOpenOnlyTheSelectedPayloadAfterExplicitPackAcquisition`
checks the transferred object inventory with and without an unrelated
payload. After the peer stops, a label lookup opens no domain payload,
the explicit Version opens only its own blob, and a Resource read opens
the different blob selected by Meta. Both reads use the peeled commit.
If the network transfer itself must exclude unrelated bytes, supply an
independently acquired object set covering the requested operation rather
than using the general commit fetch as a selective downloader.

### Repository HTTPS fixture

On Linux with unprivileged user and network namespaces, `ip`, OpenSSL and
Python 3, build the test projects first. Then run each built project inside
the isolated network, for example:

```sh
python3 eng/test-repository-https.py -- dotnet test --no-build -c Release \
  --project tests/XRegistry.Git.Tests/XRegistry.Git.Tests.csproj --max-parallel-test-modules 1
```

The fixture assigns a private address to the namespace's only interface,
creates two short-lived certificates and trusts only one in the child
process. It never changes system trust. The Git test requires a successful
authenticated advertisement and pack fetch, an anonymous denial and a TLS
failure before HTTP on the untrusted peer. The launcher rejects missing or
unexpected routes. Outside the launcher, the address-policy check still
runs but does not establish the positive TLS result. This is managed
transport evidence, not native or mapped-share qualification.

## Single-commit publication

`GitMappingPublisher.PublishAsync` prepares a complete mapping and builds one
parentless SHA-1 or SHA-256 commit at the supplied root path. An empty path
selects the repository root. The producer includes only reachable files, uses
regular blobs without checkout conversion and reopens the mapping by commit
ID before publication. Both traversals share the caller's Federation budget.
Linked locators remain external. An offline-complete mapping with missing or
external-only bytes fails before the destination receives any objects.

The host provides an independently authorized `IGitMappingDestination`.
It stores the complete object set before atomically publishing the selected
ref and returns the actual commit ID. A changed repository or a different
receipt fails without retry. The binding does not implement receive-pack,
merge into an existing branch or invoke a local Git executable.
