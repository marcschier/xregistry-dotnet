# xRegistry HTTP Federation

<!-- words: federationprofiles modelsource weburl xregurl xid xids -->
<!-- words: revalidation revalidate revalidated etag etags nfc -->
<!-- words: readme reparsing uncacheable validators website -->
<!-- words: workingdrafts -->
<!-- words: sequencediagram -->
<!-- words: federationerror revalidates -->
<!-- words: coreerror inspectstage inspecttarget nextoffset -->
<!-- words: unprocessable -->
<!-- words: expectedregistryuri maxchunkbytes maxcontrolbytes registryuri -->
<!-- words: detailsurl documenturl txid -->

## Abstract

This specification defines how a federation resolver uses the existing
[xRegistry HTTP binding][core-http] to perform
[xRegistry Federation](../federation/spec.md) reads. It specifies catalog
bootstrap, binding selection and capture requirements without changing
the Core HTTP API. The OPTIONAL [downstream deployment
profile](#downstream-deployment) defines a separate HTTPS API.

**Status:** Unreleased working draft for xRegistry Core Version 1.0-rc4.

## Table of Contents

- [Notations and Scope](#notations-and-scope)
- [Motivation and Example](#motivation-and-example)
- [Advertisement and Bootstrap](#advertisement-and-bootstrap)
- [Registry Root and Version Discovery](#registry-root-and-version-discovery)
- [Native Read Mapping](#native-read-mapping)
- [Metadata, Documents and Versions](#metadata-documents-and-versions)
- [Literal Label Selection](#literal-label-selection)
- [Pagination and No-Filter Fallback](#pagination-and-no-filter-fallback)
- [HTTP Validators and Partial Content](#http-validators-and-partial-content)
- [Redirects and Authorization Boundaries](#redirects-and-authorization-boundaries)
- [Live Capture and Errors](#live-capture-and-errors)
- [Downstream Deployment](#downstream-deployment)
- [Concrete Read Sequences](#concrete-read-sequences)
- [References](#references)

## Notations and Scope

The key words "MUST", "MUST NOT", "REQUIRED", "SHALL", "SHALL NOT", "SHOULD",
"SHOULD NOT", "RECOMMENDED", "MAY", and "OPTIONAL" in this document are to be
interpreted as described in [RFC 2119][rfc2119].

The [Core specification][core] governs Registry semantics. The
[Core HTTP binding][core-http] governs their HTTP representation, and
the [Pagination specification][pagination] governs pagination. These
references use the same pinned revision. The wire `specversion` is
`1.0-rc4` at that revision.
[HTTP Semantics][http] and [HTTP Caching][cache] govern HTTP processing.
This document's read requirements apply to federation resolvers. They
neither require servers to implement an OPTIONAL Core API nor redefine
CRUD operations.
Servers follow [Core HTTP][core-http]; a no-code server need not support
queries.

In the tables, `B` is the selected Registry root URL, `G` is
`/<GROUPS>/<GID>`, `R` is `G/<RESOURCES>/<RID>`, and `V` is
`R/versions/<VID>`. Collection names come from the selected model.
`B + path` means appending the path below the Registry base path with one
separating slash, not resolving a leading-slash URI against the host.

## Motivation and Example

An existing xRegistry HTTP service can be a federation source through
its current API. A consumer-side resolver can select the service through its
catalog entry, or a federating API server can read the service on behalf of
its HTTP clients.

For example, a source advertised at
`https://first.example.com/services/xreg/` can supply the Resource at XID
`/documents/main/assets/item`. The resolver reads metadata from that
Resource's `$details` URL, obtains the explicit default Version choice and
reads the selected document through its Version URL. The server hosting
the consumer-visible Registry can perform those steps after a local Resource
miss. A local shadow Resource takes precedence as described by the
[shared resolution model](../federation/spec.md#design-resolving-a-consumer-request).

A catalog advertisement describes how to access the source; it does not
establish that live reads form an immutable snapshot or that the source
honors unsupported query flags. The resolver uses the source's HTTP
capabilities, pagination, and conditional requests while preserving its
authorization boundaries.

## Advertisement and Bootstrap

An HTTP advertisement has `binding: "http"` as defined by the
[Registry domain](../models/registry/spec.md#511-binding), an absolute
HTTP(S) Registry-root `endpoint`, and no recognized parameter keys in this
version. An omitted `parameters` object is equivalent to an empty one.
The advertisement's `endpoint` MUST NOT contain user information, embedded
credentials, a query or a fragment.

The resolver MUST apply the
[Registry domain's selection procedure](../models/registry/spec.md#62-advertisement-selection).
Before filtering, the resolver validates every advertisement's common
fields, including each HTTP endpoint. It MUST report `invalid_package`
for malformed common fields even on an advertisement it would not select.

The resolver MUST NOT contact a denied endpoint. It MUST report
`policy_denied` if policy denies the explicitly selected advertisement.
Otherwise, it reports `unsupported_binding` if none of the matching
candidates is supported. When supported candidates match, the resolver
excludes denied candidates and MUST report `policy_denied` if policy
denies all supported matches. It ranks the remaining candidates and checks
binding parameters only on the selected advertisement, before contacting
the endpoint.
If the selected HTTP advertisement contains any parameter, the resolver
MUST report `unsupported_operation`. It MUST NOT remove the parameter and
retry or try another advertisement.

The following advertisement identifies the HTTP root used in the read
examples. It omits `parameters`:

```json
{
  "binding": "http",
  "endpoint": "https://first.example.com/services/xreg/",
  "priority": 0
}
```

Selection, priorities, ties, and implicit `xregurl` handling follow
[Federation discovery](../federation/spec.md#discovery-and-binding-selection).
`weburl` is a website, not an API fallback.

A resolver bootstrapping from a catalog MUST read the catalog Registry's
model before interpreting the catalog's `categories` and `registries`
collections. The catalog Resources have `hasdocument: false`, so the
resolver reads `xregurl`, `weburl`, `registryuri`, and any
`federationprofiles` from the catalog Resource Version's metadata.

If the caller selects an explicit catalog-description Version, the resolver
uses that Version. Otherwise, it uses the catalog Resource's Core default
Version. The described Registry's `registryid` need not equal the catalog
entry ID.

Before contacting the target, the resolver MUST reconcile the caller's
`expectedregistryuri` with the selected catalog-description Version's
`registryuri` under
[Federation Read Operations](../federation/spec.md#read-operations).
Either value supplies the expected identity. The resolver MUST report
`integrity_error` without contacting the target if the two values conflict
or if it already knows that the selected description Version's
[advertisements identify different Registries](../models/registry/spec.md#63-consistency-and-failure).

The chosen advertisement establishes a new Registry context. The resolver
MUST discover the selected Registry's Core `specversion`, model and
enabled capabilities independently of the catalog. When an expected
identity applies, the resolver MUST check the selected root's `registryuri`
under [Federation Registry Identity](../federation/spec.md#registry-identity)
before resolving the target or returning a result. A failed root read
retains its specific failure. The resolver MUST NOT transfer catalog
credentials, compatibility assumptions, or label requirements to the target.

## Registry Root and Version Discovery

The advertised root can have an arbitrary base path. For example, XID
`/documents/main/assets/item` at
`https://first.example.com/services/xreg/` is below
`/services/xreg/documents/main/assets/item`, not `/documents/main/assets/item`.
The initial root request uses the advertised root itself. When constructing
descendant URLs from typed XIDs, the resolver MUST retain the complete base
path of the selected root `B`, preserve case-sensitive Core IDs and encode
path segments without double encoding. A resolver MUST NOT derive global
entity identity by splitting an arbitrary URL.

The HTTP binding's
[`Link` with `rel=xregistry-root`][root-link]
identifies the Registry root for the received representation. The resolver
MUST resolve the link in its HTTP response context under
[RFC 8288](https://www.rfc-editor.org/rfc/rfc8288#section-3) and apply the
same locator policy as for other links.

The resolver considers only `xregistry-root` assertions applicable to
that representation under RFC 8288. After resolving those references,
it MUST compare the resulting URL strings exactly, without further
equivalence normalization. Identical strings count as one assertion. An
HTTPS URL with an explicit `:443` is distinct from the otherwise identical
URL that omits the port. If an applicable assertion is malformed, or
applicable assertions resolve to distinct root URLs, the resolver MUST
report `invalid_package` rather than choose a root.
If the response does not contain an applicable assertion, the resolver uses
the effective URL of the verified Registry-root response.

Before using a linked root as `B`, the resolver MUST establish that it
serves the same selected Registry and view and passes the caller's
destination and access checks. The resolver MUST use the verified linked
root for subsequent requests. The caller's trust policy determines what
evidence is sufficient, such as a trusted configured mapping from the
advertised root to the serving root. An authenticated link, permission to
contact its destination, and matching `registryid` and model do not, on
their own or together, prove that the roots serve the same Registry and view.

If a single well-formed assertion indicates a relocation but
the evidence is insufficient, the resolver MUST report
`unsupported_operation`. If policy denies access, retrieval fails, or a
check establishes contradictory state, the resolver MUST report the
specific failure under [Live Capture and Errors](#live-capture-and-errors).
The resolver MUST NOT treat unverified roots as interchangeable or try
another advertisement after the failure. It MUST retain any selected
Publication context or other revision pin across a verified relocation.
A relocation does not authorize forwarding credentials across a trust
boundary.

Before interpreting model-dependent entities, the resolver MUST obtain a
valid `specversion` from the Registry representation. The resolver MUST
report `invalid_package` if the value is missing or malformed and
`unsupported_version` if the version is unsupported. Successful JSON parsing
does not establish compatibility.
Where supported, the resolver MAY use Core's
[`specversion` flag][core-specversion] to request a
compatible representation. The resolver MUST verify the returned version
and MUST NOT treat a silently ignored query parameter as successful
negotiation.

`GET B/model` retrieves the interpreted model. When available,
[`GET B/modelsource`][http-modelsource] retrieves the client-provided
source, preserving information such as shared Resource type definitions.
If the Registry's model has never been specified through `modelsource`,
the supported API returns `{}`. Neither an unavailable source nor an empty
source establishes that the interpreted model is empty.

`GET B/capabilities` retrieves
[enabled capabilities][core-capabilities].
A resolver MAY use already inlined capabilities or request supported
inlining. It MUST NOT assume that `filter`, `inline`, pagination, `/export`
or writes are enabled.

Before composing the selected view, the resolver MUST apply the shared
[resolution-owner signal](../federation/spec.md#signaling-who-performs-resolution).
With `federation.resolution: "producer"`, the resolver reads the view
directly without repeating the producer's catalog traversal. The resolver
defaults to consumer resolution only after obtaining the selected view's
enabled capabilities and finding that they omit `federation`. If the
capabilities API is unsupported and the resolver cannot obtain an equivalent
enabled representation, it MUST report `unsupported_operation`. If retrieval
fails, the resolver MUST report that failure rather than default to consumer
resolution.

Under [Core's `flags` capability][core-flags], an omitted `flags` array
defaults to an empty array. Neither form indicates support for any flag.
An unavailable capabilities API does not establish that the array is empty.

[`/capabilitiesoffered`][core-offered] describes
choices that can be enabled. It does not report the currently enabled
capabilities.

If the selected endpoint does not implement an OPTIONAL read API, the
resolver MAY use an equivalent representation it already obtained, a
supported inline request, or an advertised Core `/export` document. It
MUST preserve the requested view and completeness. If the endpoint does
not support an equivalent read, the resolver MUST report
`unsupported_operation`. A retrieval failure does not establish lack of
support. The resolver MUST report the applicable retrieval failure.

## Native Read Mapping

The table maps [Federation reads](../federation/spec.md#read-operations)
to [HTTP API paths][http-paths] using the
[HTTP metadata and document rules][http-views]. It does not define request
envelopes sent to the server. The abstract target of `model` and
`capabilities` is `/`; `/model` and `/capabilities` are HTTP API paths
rather than entity XIDs.

| Abstract operation and target | Native HTTP request | Result |
| --- | --- | --- |
| `entity`, `/` | `GET B` | Registry metadata. |
| `collection`, `/<GROUPS>` | `GET B/<GROUPS>` | Map keyed by Group ID. |
| `entity`, `G` | `GET B + G` | Group metadata. |
| `collection`, `G/<RESOURCES>` | `GET B + G/<RESOURCES>` | Map keyed by Resource ID, containing Resource metadata. |
| `entity`, `R`, document-bearing type | `GET B + R$details` | Resource metadata, including the default Version projection in API view. |
| `entity`, `R`, metadata-only type | `GET B + R` | Resource metadata. `$details` is also accepted by Core but is unnecessary. |
| `entity`, `R/meta` | `GET B + R/meta` | Resource Meta entity, not default Version metadata. |
| `collection`, `R/versions` | `GET B + R/versions` | Map keyed by Version ID, containing Version metadata. |
| `entity`, `V`, document-bearing type | `GET B + V$details` | That Version's metadata. |
| `entity`, `V`, metadata-only type | `GET B + V` | That Version's metadata. |
| `document`, `R`, document-bearing type | `GET B + R` | Default Version document. The [redirect rules](#redirects-and-authorization-boundaries) apply to an external-document redirect. |
| `document`, `V`, document-bearing type | `GET B + V` | Explicit Version document. The [redirect rules](#redirects-and-authorization-boundaries) apply to an external-document redirect. |
| `document`, metadata-only `R` or `V` | No document request | `unsupported_operation`. The unsuffixed URL would return metadata. |
| `model`, `/` | `GET B/model`. `GET B/modelsource` when available | Effective model and available source, kept distinct. |
| `capabilities`, `/` | `GET B/capabilities` or equivalent enabled map | Enabled capabilities for this endpoint and caller. |

Collection, Meta, Group and Registry URLs do not take `$details`.
`Accept: application/json` cannot replace `$details`, because a domain
document can itself be JSON.

By default, [`GET B/export`][http-export], if supported, aliases
`GET B?doc&inline=*,capabilities,modelsource`. A supported explicit `inline`
overrides the default. This API does not guarantee a snapshot. A resolver
consuming an export MUST resolve document-local pointers within the
returned document, not against `B` or a request URL.

## Metadata, Documents and Versions

A Resource's API-view `versionid` projects the default Version;
[`meta.defaultversionid`][core-defaultversionid]
records which Version was selected. A resolver MUST NOT substitute lexical
order, modification time, enumeration order or the greatest Version
identifier for that default choice.

For an explicit Version target, the resolver MUST select that exact,
case-sensitive Version.

When a multi-request operation needs both default metadata and bytes, the
resolver SHOULD record the selected default Version's ID and use that
Version's explicit URLs for subsequent requests.

A resolver reporting a capture as consistent MUST detect changes to the
selection. A live Version can change without its Version ID changing.
Rechecks can reveal changes but do not prove snapshot consistency.
[Live Capture and Errors](#live-capture-and-errors) explains the limits
of revalidating individual responses.

The following partial exchange uses the non-root base from the advertisement.
Model, Core version and enabled-capability discovery precede these reads.
The paths use the existing `item` example. Response labels show only the
values needed to explain selection, not complete HTTP or JSON messages.

```mermaid
sequenceDiagram
    participant R as Resolver
    participant H as HTTP service
    R->>H: GET /services/xreg/documents/main/assets/item$details
    H-->>R: Resource metadata, projected versionid = v1
    opt Confirm the selection in Resource Meta
        R->>H: GET /services/xreg/documents/main/assets/item/meta
        H-->>R: Meta, defaultversionid = v1
    end
    R->>R: Retain selected Version v1
    R->>H: GET /services/xreg/documents/main/assets/item/versions/v1
    H-->>R: Exact domain bytes, even when the document is JSON
    opt Recheck for changes during capture
        R->>H: Recheck selection and dependent representations
        H-->>R: Current metadata or HTTP revalidation response
        R->>R: Report inconsistent_snapshot if the selection or representation changed
    end
```

Figure 1 (informative): The resolver selects the Version from the Resource
metadata and reads the document at that Version's URL without resolving the
default again. The resolver need not read the Version's metadata at the
URL with `$details` in this sequence.

If the resolver detects a selection change during capture, it reports
`inconsistent_snapshot` under
[Live Capture and Errors](#live-capture-and-errors) rather than continuing
with newer bytes. The
[concrete read sequences](#concrete-read-sequences) also illustrate
metadata-only and conditional reads.

The resolver MUST preserve [Core HTTP `self` rules][http-self] in API
view and [Core document-view pointers][core-doc] in document view.
It MUST NOT replace `self` with an endpoint label.
Core's [`documenturl` rules][core-documenturl] govern the API-view
document locator and its omission from document view.

Raw document reads use the domain media type and bytes. The
[Core document serialization clause][http-document] governs accompanying
metadata, including `xRegistry-detailsurl` and `xRegistry-documenturl`.
The resolver interprets `xRegistry-` fields under
[Core HTTP Header Processing][http-headers], including map-key encoding.
HTTP field names are case-insensitive. Core map keys follow
[Core Data Types][core-types].

A zero-byte document is present content. Under
[Core document attribute processing][core-document-input], an explicit
`"<RESOURCE>": null` in a metadata write requests an empty document.
This binding adds an exception to the pinned Core
[inline representation][core-resource]: when inlining the four document
bytes `null`, the resolver MUST use `<RESOURCE>base64` even without
`binary`. The resolver MUST distinguish an empty document, missing content
and a metadata-only type.

For a Federation `document` result that returns bytes or a locator, the
resolver MUST identify the exact supplying Version XID. For a non-alias
Resource read, the checked `xRegistry-versionid` in the same Core `200`
or `303` response can identify that Version under the verified Resource XID.
The resolver uses `Content-Location` as supplier evidence only after
verifying that it names the actual Version in the selected source
context. An exact-Version read
from the supplying Resource identifies the supplier when the response is
verified to belong to that Version.

For an alias, the resolver can establish the supplier by verifying the
authorized one-hop Core `meta.xref` target and obtaining the result from
that target's exact selected Version. Before using a producer-resolved
service's documented origin information, the resolver verifies that the
information applies to the response. An alias-facing URI or header, a redirect
destination, or a later observation of the default does not identify the
supplier of a response already obtained. The resolver retains the selected
Registry, view, Version and any revision pin, and applies the
[redirect and authorization rules](#redirects-and-authorization-boundaries)
on every retrieval path.

If an otherwise valid document result lacks evidence of its exact supplier,
the resolver MUST report `unsupported_operation`. It preserves more specific
failures and verified conflicts in the selected state. Lack of supplier
evidence does not establish absence or permit fallback to another source
or advertisement.

For byte-preserving capture, raw Version reads or supported Core `binary`
serialization are appropriate. Reparsing and pretty-printing JSON is not
byte preservation.

Aliases follow [Core's cross-reference rules][core-xref], including
the [document-view rules][core-doc] for alias metadata and Version reads.
The resolver MUST NOT interpret a remote URL as `xref`.

A Version's `<RESOURCE>url` identifies domain content, not a remote
metadata alias. Following it does not merge remote Versions, rewrite source
IDs or change the selected Registry context.

## Literal Label Selection

For a [Federation selector](../federation/spec.md#selectors), the resolver
looks up the exact key in the member's `labels` map. An absent key does not
match an empty value. The resolver MUST compare the decoded string values
using [Federation's Core equality rule](../../core/spec.md#filter-flag):
Unicode 17.0.0 full default case folding without normalization or
locale-specific rules. The resolver MUST NOT require a language label,
infer a locale from a category, or interpret the caller's `*` as a wildcard.

The [pinned Core filter comparison][core-filter] requires case-insensitive
string comparison but does not specify that fold. The resolver MAY narrow
the candidates with a supported [HTTP filter][http-filter] only if doing so
preserves the shared selector outcome and the
[source precedence and case-sibling checks](../federation/spec.md#local-resources-and-ordered-sources).
Otherwise the resolver MUST select locally over the unfiltered collection.

For a native filter, the resolver MUST construct the
[Core dot notation][core-dot] relative to the requested collection while
preserving the selector's literal meaning.
It MUST escape a literal wildcard using Core's backslash escape
before URI encoding. It MUST quote label keys containing dot-notation
operators using Core bracket notation. For example:

| Selector | Core expression before URI encoding |
| --- | --- |
| `{"label":"stage","value":"PRODUCTION"}` | `labels.stage=PRODUCTION` |
| `{"label":"note","value":""}` | `labels.note=` |
| `{"label":"note","value":"A*B"}` | `labels.note=A\*B` |
| `{"label":"release.channel","value":"stable"}` | `labels['release.channel']=stable` |

One encoded literal-wildcard request is:

```http
GET /services/xreg/documents/main/assets?filter=labels.note%3DA%5C%2AB HTTP/1.1
Host: first.example.com
```

The common selector is narrower than Core's filter language. For example,
the literal string `null` is not Core's missing-attribute expression.
If literal commas, quotes, backslashes, or other syntax cannot be represented
unambiguously by a supported filter, the resolver MUST use local selection
over an unfiltered collection.
URI encoding alone does not escape Core expression syntax.

Under [HTTP's Adherence to HTTP Standards clause][http-standards], servers
SHOULD silently ignore unsupported query parameters. Even after requesting
a filter, the resolver MUST apply the same literal comparison locally to
the returned candidates.

## Pagination and No-Filter Fallback

A resolver MUST process collection pages according to the
[Pagination HTTP Binding][pagination-http]. Core defines
[`pagination_noncollection`][core-pagination-error] for a pagination
request on a non-collection result.
The resolver MUST follow every necessary `next` link, resolving relative
links against the request URL for the response without editing the query.
An empty page does not end the read while a `next` link is present.
The resolver MUST NOT synthesize page numbers, reattach the original filter,
or add `limit` to subsequent links. Pagination links are subject to the same
credential and locator policy checks as redirects.

Before filtering a composed view, the resolver MUST apply
[Federation's selection and case-sibling rules](../federation/spec.md#collections-and-selection).
It reports `ambiguous` for an unresolved same-source tie that affects the
read or a visible case-only sibling collision in scope, even if only one
member matches the label. Under the
[shared selector rules](../federation/spec.md#selectors), the resolver
can report `ambiguous` after establishing two distinct visible matches and
completing the relevant case-sibling checks. It MUST finish evaluating the
visible collection before reporting a unique result or `not_found`.
If a necessary page is unavailable or a traversal limit prevents completion,
the resolver MUST report that failure.

Within one page sequence, the resolver MUST identify members by exact XID
in the selected Registry context. It compares repeated members' decoded
metadata under the selected view, not their JSON spelling or label values
alone.
The resolver MUST report `inconsistent_snapshot` for conflicting member
records or changed declared totals. It MAY coalesce identical repeats but
MUST count each member only once, both for selection and for completeness.
When the sequence ends, any declared sequence total MUST agree with the
number of distinct members returned, not just those that match the local
selector. Pagination defines the OPTIONAL [`count`][pagination-count]
parameter on a `Link` as an unsigned 64-bit total for the page sequence
after any server-side filtering. If a link omits `count`, it does not
declare a total; `count=0` asserts an empty result set. This total is
distinct from the owning entity's `<COLLECTION>count` and the number of
matches found by a local selector. The resolver MUST report a total
mismatch as `inconsistent_snapshot` even on the last page.
The resolver reports other failures under
[Live Capture and Errors](#live-capture-and-errors).

If filtering is unavailable, the resolver MUST enumerate the relevant
unfiltered collection and apply the common selector locally. This applies
to no-code endpoints as well as API servers. The resolver SHOULD use
metadata already present in collection responses and avoid unrelated
document downloads.
Neither filtering nor inlining is a prerequisite for HTTP federation.

An endpoint that advertises `pagination: false` normally supplies its
complete collection in one response. If a `next` link is nevertheless
returned, the resolver handles it under the pagination and locator-policy
rules or reports `inconsistent_snapshot` for the conflict. Reporting a
conflict does not establish completeness. The owning entity's
`<COLLECTION>count` cannot replace the members or `next` links.

## HTTP Validators and Partial Content

An ETag validates one representation. It is opaque and supplies neither an
XID, a Core epoch, a global content digest, nor a Registry-wide revision pin.
Metadata and document URLs, query variants, and content codings can have
different validators.
The resolver MUST use the selected representation's validator with that
representation, respecting `Vary`, cache directives and authorization scope.

For conditional requests, the resolver applies
[RFC 9110's validator rules](https://www.rfc-editor.org/rfc/rfc9110#section-13.1).
After a `304 Not Modified`, it MUST reuse and update an applicable cached
response under
[RFC 9111, Section 4.3.4](https://www.rfc-editor.org/rfc/rfc9111#section-4.3.4).
If the resolver cannot reuse a cached response, it MUST repeat the read
unconditionally or report `unavailable` unless a more specific failure
applies. The resolver applies RFC 9110's
[precondition precedence](https://www.rfc-editor.org/rfc/rfc9110#section-13.2.2)
and the rules for
[`If-Modified-Since`](https://www.rfc-editor.org/rfc/rfc9110#section-13.1.3)
and [`Last-Modified`](https://www.rfc-editor.org/rfc/rfc9110#section-8.8.2)
independently of Core timestamp semantics.

A resolver assembling partial bytes MUST apply
[RFC 9110 §14.4](https://www.rfc-editor.org/rfc/rfc9110#section-14.4)
to `Content-Range` and
[§15.3.7.3](https://www.rfc-editor.org/rfc/rfc9110#section-15.3.7.3)
when combining parts. It MUST verify representation identity and account
for every byte.

The resolver applies the validator restrictions for
[`If-Range`](https://www.rfc-editor.org/rfc/rfc9110#section-13.1.5).
If an `If-Range` request returns a complete `200` response,
the resolver MUST replace, not append to, its partial bytes.

A `206` response is not a complete document merely because the transfer
ended successfully. The resolver MUST NOT report a complete snapshot for
missing ranges, truncation, changed validators, or unverified joins.
The resolver reports `inconsistent_snapshot` if a precondition used to
hold a capture stable fails, for example with `412 Precondition Failed`.
It reports other retrieval failures under
[Live Capture and Errors](#live-capture-and-errors).

If a gateway transforms a representation, it MUST NOT forward the upstream
strong ETag unchanged as the validator for different bytes. The gateway
either preserves HTTP validator semantics for its own representation or
omits that validator. Federation does not require preservation of the
upstream ETag.

## Redirects and Authorization Boundaries

Redirect processing follows
[RFC 9110, Section 15.4](https://www.rfc-editor.org/rfc/rfc9110#section-15.4).
The resolver applies the pinned [Resource GET][http-get-resource] and
[Version GET][http-get-version] rules to Core HTTP document redirects. It
MUST distinguish those redirects from Registry or representation
relocations. A document redirect's destination is domain content, not a
Registry root.
A generic redirect does not establish that its destination supplies the
selected Version's document. Before accepting bytes from such a redirect,
the resolver MUST establish that they belong to the selected Version, for
example through a trusted mapping or by checking a digest already bound to
that Version. If the evidence is insufficient, the resolver MUST report
`unsupported_operation`. It preserves specific failures such as policy
denial, failed retrieval, malformed Core metadata, or a verified digest
mismatch under [Live Capture and Errors](#live-capture-and-errors).

For a Registry relocation, the resolver applies the
[Registry root checks](#registry-root-and-version-discovery).

The resolver MUST apply caller policy to every advertised endpoint,
redirect, `next` link and external document URL before using it. The
resolver MUST NOT access a destination that policy denies. The policy
covers scheme, destination, network access and redirect limits.

The resolver MUST reject embedded credentials and MUST NOT automatically
forward `Authorization`, cookies, client credentials, or origin-specific
conditional headers across a trust boundary.

Destination credentials require independent authorization. HTTPS downgrade and
access to restricted network locations require explicit policy, not an implicit
fallback.

On `401` or `403`, the resolver MUST NOT silently retry against another
advertisement, a public mirror, or a weaker authentication mode. The
resolver reports `limit_exceeded` for a redirect loop or exhausted
traversal budget and `policy_denied` for rejection by trust policy.

Redirect caching follows [HTTP cache rules][cache], including
[shared caching of authenticated responses](https://www.rfc-editor.org/rfc/rfc9111#section-3.5).
Cached redirects do not waive target-policy checks.

## Live Capture and Errors

A [Publication HTTP projection](../publication/spec.md#http-projection)
exposes a snapshot-specific Core root. The root response's `Link` targets
the [open record](../publication/spec.md#open-record) and carries the
absolute relation URI `https://xregistry.io/workingdrafts/publication/context`.
Before reporting a pinned result, the resolver MUST obtain and validate
the open record and manifest. It MUST keep subsequent URLs and pages in
the same selected view. This OPTIONAL extension does not add HTTP
advertisement parameters or change the ordinary root and version discovery
rules.

For example, a selected root can return:

```http
Link: <https://publisher.example.test/contexts/s12.json>; rel="https://xregistry.io/workingdrafts/publication/context"
```

The link target returns the `xregistry-open/1` record. The resolver applies
redirect, destination and credential policy when following the link.
The record identifies the exact manifest/Registry bytes. It is not an ETag
for every API serialization.

A context link identifies the snapshot but does not prove that API responses
match it. A conforming producer MUST serve the checked graph, and a consumer
claiming verified equivalence MUST check that correspondence.

Without this extension or another explicit snapshot guarantee, the resolver
reports live access. It MUST NOT interpret an absent link as a frozen
Registry.

A live endpoint can change between requests. Its root epoch or ETag need
not cover descendants, and equal modification times do not establish that
a subtree is unchanged. Successful revalidation of individual representations
also does not establish a transaction spanning multiple URLs.

For a capture, the resolver MUST record the following separately from
Core IDs:

- The selected Registry root.
- The actual Core version.
- Selected Version IDs.
- Retrieval scope.
- Available validators.
- The immutable pin, or its absence for live access.

The resolver MUST distinguish live observations, which carry no snapshot
guarantee, from producer-guaranteed snapshots.

A resolver requiring a stronger guarantee MUST fail explicitly when the
endpoint cannot provide it. If the necessary capture operation is unsupported,
the outcome is `unsupported_operation`. If a specific failure prevents
completion, the resolver MUST report that failure and record that the
capture is incomplete.
The resolver MUST report `inconsistent_snapshot` for conflicting
observations of the selected state, or for incomplete capture when no more
specific failure is known.

For a multi-request capture, the resolver SHOULD recheck the default
selection and the representations on which the capture depends. This
recheck alone does not establish a Registry-wide consistency guarantee.

If a default or representation changes or membership conflicts, the
resolver MUST report `inconsistent_snapshot`. The resolver MUST NOT
present an interrupted page or byte sequence as complete or consistent.
For example, the resolver reports `policy_denied` if policy denies the
next page and `unavailable` if the page request times out.
The resolver MAY start a new, separately identified operation; that fresh
capture does not continue the previous operation with mixed old and new state.

Common errors are resolver outcomes, not additional Core HTTP errors:

| Observed condition | Resolver outcome |
| --- | --- |
| No supported advertisement matches the caller's choice, unless policy denies an explicitly selected advertisement | `unsupported_binding` |
| Incompatible returned `specversion` or Core `unsupported_specversion` | `unsupported_version` |
| Unsupported selected parameter, unsupported API with no equivalent read, document of a metadata-only type, or insufficient evidence for a well-formed root relocation or generic document redirect | `unsupported_operation` |
| Otherwise valid document result without evidence of the exact supplying Version | `unsupported_operation` |
| Missing requested entity or complete selector with no match | `not_found` |
| Unresolved same-source tie affecting the read, visible case-only sibling collision in scope, or multiple distinct visible matches | `ambiguous` |
| Policy denies an explicitly selected advertisement or all supported matches, or authentication, authorization or destination policy prevents the read | `policy_denied` |
| Conflicting identity expectations, known conflicting advertisements, a missing or different valid root `registryuri` when expected, or a failed size, digest, peer identity or representation-integrity check | `integrity_error` |
| Malformed metadata (including a malformed `registryuri`), wrong XID/model type or invalid advertisement | `invalid_package` |
| Conflicting selected state, including a failed capture precondition, or incomplete capture with no more specific failure | `inconsistent_snapshot` |
| Page, byte or redirect budget exhausted | `limit_exceeded` |
| Transport failure, rate limit, transient server failure, unclassified `404`, or `304` without a usable cached response when the resolver does not repeat the read and no more specific failure applies | `unavailable` |

The resolver MUST retain the original HTTP status and any safe Core error
detail without exposing credentials or protected data.
[`xRegistry-txid`][http-txid] and a Core error's `txid` identify an
interaction under [Core's transaction ID rules][core-txid]. They do not
identify a representation or establish a capture pin.
[`api_not_found`][http-api-not-found] indicates an unsupported API, not
an absent entity. The resolver reports `not_found` for a lookup only
when the response or other evidence establishes that the requested target
is absent in the selected Registry context. If the
resolver cannot classify a `404` from the available evidence, it MUST
report `unavailable`, not `not_found` or an empty collection.

If the resolver cannot retrieve a previously identified member, it marks
the capture incomplete. The failure alone does not establish deletion.
During origin selection the resolver advances to another eligible source
only after confirming that all eligible mappings at the requested Group
or owning Resource path are absent in the current context. A root, page,
Version or document retrieval failure does not establish that absence.
The resolver MUST NOT try another advertisement after a selected
advertisement fails.

## Downstream Deployment

The OPTIONAL `https-deploy/1` profile maps [Federation downstream
deployment](../federation/spec.md#downstream-deployment) to HTTPS. The
[shared operation data](../federation/spec.md#deployment-operation-data)
apply.

The profile uses a configured HTTPS base URL outside Core entity CRUD.
The base URL has no user information, query, or fragment. The sender
MUST authenticate the service, use credentials scoped to the configured
destination, and reject redirects. The receiver MUST authenticate each
request. The sender MUST NOT configure automatic transport or intermediary
retries for `commit`.

The receiver MUST implement the following paths under the complete
configured base path. `{stage}` is one path segment, and `{offset}` is a
byte count. The sender MUST NOT interpret either field as another path.

| Operation | Method and path | Request body |
| --- | --- | --- |
| `limits` | `GET /limits` | None. |
| `inspectTarget` | `POST /inspect-target` | Argument object. |
| `begin` | `POST /stages` | Argument object. |
| `inspectStage` | `POST /inspect-stage` | Argument object. |
| `append` | `POST /stages/{stage}/chunks?offset={offset}` | Raw bytes. |
| `commit` | `POST /stages/{stage}/commit` | Argument object without `stage`. |
| `abort` | `POST /stages/{stage}/abort` | Argument object without `stage`. |

An `append` request's query MUST contain only a single `offset` parameter.
The receiver MUST split the query into parameters before percent-decoding
each name and value once. The decoded name is case-sensitive. The decoded
`offset` MUST be `0` or match `[1-9][0-9]*` in its entirety. Its value MUST
be at most 18446744073709551615. For example, `offset=%30` denotes zero.
The receiver rejects a missing or repeated `offset`, an unknown name,
malformed percent encoding, or an invalid offset value such as `00` or
`+0` with `400 Bad Request` and `invalid_request`, without appending bytes.

After validating the request and establishing an authorized live stage,
the receiver compares the decoded `offset` with the stage's `nextOffset`
in the order defined by
[Federation Deployment Operations](../federation/spec.md#deployment-operations).
On a mismatch, the receiver returns `409 Conflict` with `offset_mismatch`
and the current `nextOffset` without accepting bytes or advancing the
offset. The receiver MUST NOT disclose `nextOffset` to an unauthorized
caller.

Control request bodies and operation replies use `application/json`.
The receiver MUST apply `maxControlBytes` separately to each UTF-8 JSON
request body and each UTF-8 JSON response body, including `limits` and
error replies. The count excludes HTTP headers, framing and the raw
`append` request body. For `append`, the sender MUST use
`application/octet-stream` and MUST NOT apply a non-identity content
coding. `maxChunkBytes` bounds the raw chunk independently.

The receiver MUST enforce request body bounds as it reads. A declared
length alone does not establish that the sender supplied that many bytes.
The receiver MUST NOT send an oversized result. If a conforming error
does not fit, the transport failure rules in
[Deployment Errors](../federation/spec.md#deployment-errors) apply.
If the sender dispatched `commit` without receiving a usable result, it
MUST follow
[Recovery and Synchronization](../federation/spec.md#recovery-and-synchronization).

For a successful `commit` with `outcome: "created"`, the receiver MUST
return `200` or `201`. For all other successful operations the receiver
MUST return `200`. In both cases the body MUST be the corresponding
success object. The sender MUST accept either status for `created` when
the response otherwise conforms.
An operation error reply contains a JSON object with one `error` member
carrying the [shared error data](../federation/spec.md#deployment-errors).
The following table maps the error code to an HTTPS status. The receiver
MUST include `Cache-Control: no-store` in each operation response. A Core
`PUT` or a successful response outside this contract is not a deployment
result.

| Code | HTTPS status |
| --- | --- |
| `invalid_request` | `400 Bad Request` |
| `policy_denied` | `401 Unauthorized` for missing or invalid authentication; otherwise `403 Forbidden` |
| `not_found` | `404 Not Found` |
| `unavailable` | `503 Service Unavailable` |
| `stage_unavailable` | `404 Not Found` |
| `stale_precondition`, `conflict`, `offset_mismatch` | `409 Conflict` |
| `unsupported_operation` | `422 Unprocessable Content` |
| `integrity_error`, `validation_error` | `422 Unprocessable Content` |
| `limit_exceeded` | `413 Content Too Large` for a known applicable size violation, even when quota is also exceeded; `429 Too Many Requests` for quota-only rejection |

After deciding to reject a request, the receiver need not check remaining
limits. This rule does not change transport-level rejection before an
operation result can be sent.

For example, the following exchange appends the first two bytes of a
3-byte staged document. The request body is `ab`, without a newline.

```text
POST /deployment/v1/plant/stages/upload-2/chunks?offset=0 HTTP/1.1
Host: receiver.example.test
Content-Type: application/octet-stream
Content-Length: 2

ab

HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-store

{"nextOffset":"2"}
```

The example omits authentication. A repeat with offset `0` for the same
authorized, live stage returns `409 Conflict` with
`{"error":{"code":"offset_mismatch","nextOffset":"2"}}` and does not
append another `ab`.

## Concrete Read Sequences

After discovery of the catalog's Core version and model (omitted here), the
resolver reads the enabled capabilities. The empty `flags` array indicates
that the catalog supports neither `filter` nor `inline`. The capabilities
response shows only the fields used in this example. `specversions`
advertises supported versions; it is not the root's returned `specversion`.

```http
GET /catalog/capabilities HTTP/1.1
Host: catalog.example.com

HTTP/1.1 200 OK
Content-Type: application/json

{"flags":[],"pagination":false,"specversions":["1.0-rc4"]}
```

The resolver requests the unfiltered catalog collection:

```http
GET /catalog/categories/dev/registries HTTP/1.1
Host: catalog.example.com
```

The complete collection response contains entries `bridge` and `website`.
The literal selector `stage=PRODUCTION` selects `bridge`, whose label
value is `production`. The `website` entry does not have a matching label and
supplies a `weburl`. The resolver sends neither `filter` nor `inline`
and reads no domain document.

The collection fits on one page. In a paginated variant, a second distinct
visible match on a later page would make the selector ambiguous.

Assume the resolver cached a matching `200` response containing
`{"type":"string"}`. The following conditional request revalidates those
document bytes. Unrelated response headers are omitted.

```http
GET /services/xreg/documents/main/assets/item/versions/v1 HTTP/1.1
Host: first.example.com
If-None-Match: "document-v1"

HTTP/1.1 304 Not Modified
ETag: "document-v1"
Cache-Control: private, max-age=0
```

The resolver reuses the bytes from the cached `200` response.
A `200` response with `Content-Length: 0` would
instead represent an empty document. Neither response establishes a
Registry-wide snapshot.

## References

- [xRegistry Core][core], [xRegistry HTTP][core-http] and
  [xRegistry Pagination][pagination], revision
  `3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71`.
- [xRegistry Federation](../federation/spec.md).
- [RFC 9110, HTTP Semantics][http], particularly sections 8.8, 13.1, 14 and
  15.4.
- [RFC 9111, HTTP Caching][cache], particularly sections 3, 3.5, 4 and 4.3.4.

[rfc2119]: https://www.rfc-editor.org/rfc/rfc2119
[http]: https://www.rfc-editor.org/rfc/rfc9110
[cache]: https://www.rfc-editor.org/rfc/rfc9111
[core]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md
[core-http]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md
[http-paths]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#http-api-patterns
[http-views]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#resource-metadata-vs-resource-document
[http-modelsource]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#get-modelsource
[http-export]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#get-export
[http-filter]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#filter-flag
[http-standards]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#adherence-to-http-standards
[core-types]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#data-types
[core-document-input]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#resource-attribute-processing
[core-resource]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#resource-attribute
[core-flags]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#flags-capability
[core-xref]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#cross-referencing-resources
[core-doc]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#doc-flag
[core-documenturl]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#documenturl-attribute
[http-self]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#self-attribute
[http-document]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#serializing-resource-domain-specific-documents
[http-headers]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#http-header-processing
[http-get-resource]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#get-groupsgidresourcesrid
[http-get-version]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#get-groupsgidresourcesridversionsvid
[root-link]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#xregistry-root-http-header
[core-specversion]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#specversion-flag
[core-capabilities]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#registry-capabilities
[core-offered]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#offered-capabilities
[core-defaultversionid]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#defaultversionid-attribute
[core-filter]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#filter-flag
[core-dot]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#xregistry-dot--notation
[core-pagination-error]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#pagination_noncollection
[core-txid]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#xregistry-transaction-id
[http-txid]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#xregistry-txid-http-header
[http-api-not-found]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/http.md#api_not_found
[pagination]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/pagination/spec.md
[pagination-http]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/pagination/spec.md#http-binding
[pagination-count]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/pagination/spec.md#count
