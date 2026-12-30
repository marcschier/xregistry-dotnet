# Registry-of-Registries Service - Version 1.0-rc1

<!-- words: applicationuri federationprofiles nodeid nsu opcua registryroot -->
<!-- words: registrytypes topicbase transportprofileuri weburl xregurl -->
<!-- words: categoryid curated docx mcp namespace nfc nodeset opc opcfoundation -->
<!-- words: opencontainers parametersreference publicschemas readme -->
<!-- words: registrygroups registryurl ssh ua uabinary uasc uatcp unversioned -->
<!-- words: website websites -->
<!-- words: compatibilityvalidated formatvalidated -->
<!-- words: registriesurl validators walkthrough -->
<!-- words: registryuri matchversions uriabsolute parametersapplicationuri modelcompatiblewith -->

## Abstract

This specification defines a Registry-of-Registries domain for xRegistry.
Its catalog stores versioned descriptions of independently administered
Registries and human-facing websites, with OPTIONAL federation advertisements.
A Consumer can discover an entry without fetching or copying the contents it
describes.

**Status:** Unreleased working draft, Version 1.0-rc1. This specification uses
[xRegistry Core][Core] and the [Core model language][Model] from the same
repository revision as this draft. The Core wire version is `1.0-rc4`;
that value does not identify a repository revision or override a binding's
explicit Core edition.

## Table of Contents

- [1. Overview](#1-overview)
  - [1.1. Scope](#11-scope)
- [2. Notations and Terminology](#2-notations-and-terminology)
- [3. Registry Model](#3-registry-model)
  - [3.1. Hierarchy](#31-hierarchy)
  - [3.2. Versions and References](#32-versions-and-references)
  - [3.3. Document View](#33-document-view)
  - [3.4. Base Catalog Entries](#34-base-catalog-entries)
- [4. Catalog Attributes](#4-catalog-attributes)
  - [4.1. `xregurl`](#41-xregurl)
  - [4.2. `weburl`](#42-weburl)
  - [4.3. `registrytypes`](#43-registrytypes)
  - [4.4. `authority`](#44-authority)
  - [4.5. `federationprofiles`](#45-federationprofiles)
  - [4.6. `relationships`](#46-relationships)
  - [4.7. Core Labels](#47-core-labels)
  - [4.8. `registryuri`](#48-registryuri)
- [5. Federation Advertisements](#5-federation-advertisements)
  - [5.1. Common Fields](#51-common-fields)
    - [5.1.5. `via`](#515-via)
  - [5.2. HTTP](#52-http)
  - [5.3. OCI](#53-oci)
  - [5.4. Git](#54-git)
  - [5.5. File](#55-file)
  - [5.6. OPC UA](#56-opc-ua)
  - [5.7. Extensions](#57-extensions)
  - [5.8. MQTT](#58-mqtt)
- [6. Discovery and Selection](#6-discovery-and-selection)
  - [6.1. Entry Selection](#61-entry-selection)
  - [6.2. Advertisement Selection](#62-advertisement-selection)
  - [6.3. Consistency and Failure](#63-consistency-and-failure)
  - [6.4. Identity Check](#64-identity-check)
  - [6.5. Federation-Resolvable Entry](#65-federation-resolvable-entry)
- [7. Descriptive Relationships](#7-descriptive-relationships)
- [8. Error Handling](#8-error-handling)
- [9. Security Considerations](#9-security-considerations)
- [10. Semantic Validation](#10-semantic-validation)
- [References](#references)

## 1. Overview

A Registry of Registries is a catalog implemented as an xRegistry Registry.
Its `category` Groups organize `registry` Resources. Each Resource describes
one independently administered Registry or a website listed for discovery.
Its Versions record successive descriptions, not copies of the described
Registry.

### 1.1. Scope

The catalog MAY advertise HTTP, OCI, Git, File, OPC UA, MQTT, or extension
bindings. [Shared federation][Federation] defines the read operations and
Registry context established after selection. A catalog does not have to
implement those bindings, serve an HTTP facade for them, proxy their
contents, or provide a materialized view.

A catalog's own `category` Groups and `registry` Resources MAY be federated
using the shared federation rules and a compatible catalog model. The resulting
view combines catalog descriptions; it does not combine the contents of every
Registry they describe. A Consumer needs an initial access context and
composition policy for the catalog view. An advertised Registry is not
automatically added to that view, nor does its advertisement authorize another
traversal. Federation policy and cycle limits apply.

This specification does not define replication, synchronization, automatic
dependency traversal, write-through, conflict resolution, or credential storage.
It does not change domain document formats or require remote Registries to
adopt the catalog's model.

## 2. Notations and Terminology

The key words "MUST", "MUST NOT", "REQUIRED", "SHALL", "SHALL NOT", "SHOULD",
"SHOULD NOT", "RECOMMENDED", "MAY", and "OPTIONAL" in this document are to be
interpreted as described in [RFC 2119][RFC2119].

Core defines Registry, Group, Resource, Meta, and Version. It also defines
XID, API view, and document view. This specification uses these additional
distinctions:

- **Producer:** A party that supplies catalog descriptions.
- **Consumer:** A party that reads catalog descriptions and acts as the
  [Federation resolver][Federation terms] during selection.
- **Catalog:** An xRegistry containing entries that describe independently
  administered Registries or discovery-only websites.
- **Category:** A Group organizing Registry entries in the catalog.
  A Category does not define a registry domain, transport, or authority.
- **Catalog entry:** A `registry` Resource within a Category.
- **Catalog-description Version:** A Version of that entry's description.
- **Target Registry:** The independently administered Registry described
  by a catalog entry. It has its own root, model, capabilities, and ID scopes.
- **Advertisement:** A metadata object describing one access method for the
  target Registry.
- **Registry context:** The selected logical Registry, model, and access
  context in which the Consumer interprets a target XID, as defined by
  [Federation][Federation terms].
- **Revision pin:** A binding-specific immutable snapshot reference,
  distinct from both catalog and target Resource Version IDs.
- **Registry identity:** A URI naming the logical target Registry
  independently of catalog entries and access methods. See
  [`registryuri`](#48-registryuri).
- **Intermediary:** A component that serves an access method for the
  target Registry without hosting it, such as a protocol bridge. See
  [`via`](#515-via).

The catalog root's `registryid`, the entry's `registryid`, and the target
Registry root's `registryid` are independently scoped and need not match.
A URI, Category membership, label, or equal XID in separate Registries does
not establish global entity identity.

Equal [`registryuri`](#48-registryuri) values in catalog-description Versions
assert the same logical target Registry. The Consumer compares the assertion
with the selected root's identity under [Section 6.4](#64-identity-check).

All attribute names introduced here are lowercase Core attribute names.
Profile identifiers and relationship types are string values, not new
Group or Resource type names.

## 3. Registry Model

The authoritative xRegistry extension model in [model.json](model.json)
defines the catalog as a compact `modelsource`. An implementation MUST apply
both that model and this specification's semantic constraints. Core is
authoritative for entity IDs, navigation, labels, Version management, and Meta
attributes.

All seven domain attributes describe a catalog-description Version. The model
therefore defines them in the Resource's `attributes` map, not Core's reserved
`resourceattributes` map. The model defines no `metaattributes`.
Resource-wide extensions belong in `metaattributes`, as defined by
[the model language][Model attributes].

The following schematic fragment omits Core attributes. Angle brackets
enclose placeholders for IDs or [Core data types][Core types]. A `?` marks
an OPTIONAL attribute, `*` permits zero or more occurrences, and `{ ... }`
stands for the binding-specific parameters.

```yaml
{
  "categories": {
    "<categoryid>": {
      "registries": {
        "<registryid>": {
          "versions": {
            "<versionid>": {
              "registryuri": "<URIABSOLUTE>", ?
              "xregurl": "<URL>", ?
              "weburl": "<URL>", ?
              "registrytypes": [ "<STRING>" * ], ?
              "authority": "<URI>", ?
              "federationprofiles": [
                {
                  "binding": "<STRING>",
                  "endpoint": "<URI>",
                  "priority": <UINTEGER>, ?
                  "parameters": { ... }, ?
                  "via": "<URIABSOLUTE>" ?
                } *
              ], ?
              "relationships": [
                {
                  "type": "<STRING>",
                  "target": "<URI>",
                  "labels": { "<STRING>": "<STRING>" * } ?
                } *
              ] ?
            } *
          }
        } *
      }
    } *
  }
}
```

### 3.1. Hierarchy

The Group singular name MUST be `category` and its collection name MUST
be `categories`. The Resource singular name MUST be `registry` and its
collection name MUST be `registries`. Canonical entry XIDs have the form:

```text
/categories/<categoryid>/registries/<registryid>
```

A catalog-description Version XID appends `/versions/<versionid>` to the
entry XID. The entry's Meta entity XID appends `/meta` instead.
Identifiers and lookups MUST follow [Core ID rules][Core IDs].

IDs MUST contain 1 to 128 ASCII characters. The first character MUST be a
letter, digit, or `_`. Subsequent characters MUST be letters, digits,
`_`, `.`, `~`, `:`, `@`, or `-`. Storage mappings MUST preserve the original
IDs and their scopes without weakening this grammar or introducing case-only
duplicate siblings. For example, `schema:main` is a valid Core ID even on a
platform that prohibits `:` in a filename: an ID is not a raw filesystem
name. Equal IDs in distinct parent or model-type scopes do not imply identity.

Every catalog entry MUST belong to a Category. Category IDs have no fixed set.
A Producer MUST NOT assume that a Category ID selects a protocol, grants
trust, or proves a target model. Empty Categories are valid. A catalog MAY
host other Group types in addition to this domain.

The model sets [`hasdocument: false`][Model hasdocument] on the `registry`
Resource type. Its entries are metadata-only Resources. This domain defines
no separate `registry` document, `registrybase64` content, or `registryurl`
document locator. The `xregurl` domain attribute does not replace a Core
document locator.

### 3.2. Versions and References

Each non-alias entry MUST have at least one catalog-description Version.
The entry's `meta.defaultversionid` identifies the
[Core default Version][Core default]. A Consumer MUST NOT select a
description by sorting Version IDs, endpoint tags, or timestamps instead.

An endpoint, authority, type assertion, or relationship is description data.
Core permits changing that data by updating a Version or creating another
Version. This domain requires neither immutable descriptions nor a target
snapshot for every catalog Version. When a Consumer needs a stable snapshot,
it MUST use the selected binding's revision rules.

The following values MUST NOT be substituted for one another:

- The `versionid` of a catalog-description Version.
- The [`versionid`][Core Version] of a Version of a target Resource.
- A Git commit or an OCI snapshot digest.
- The `modelversion` of a Group or Resource model.

An entry MAY use Core `meta.xref` to alias another same-typed Resource in the
same catalog. Core's [cross-reference rules][Core xref] for one-hop processing,
source-relative identity, document-view serialization, and dangling references
MUST remain unchanged. An absolute endpoint MUST NOT be placed in `meta.xref`.
When resolving an alias, Consumers MUST NOT follow a second `meta.xref`
on the target Resource.

Following an advertisement instead establishes a separate Registry context.
It does not make the remote document or Resource a Core alias.

### 3.3. Document View

Document-view serialization MUST follow Core's
[Multiple Document View][Core multiple document view] and the
[`doc` flag][Core doc]. An alias retains its own identity and `xref`
even when the target appears separately in the same response.

The server MUST retain the applicable absolute Core API URL if the response
does not include the referenced entity or collection.

This conversion MUST NOT rewrite `xid`, `meta.xref`, or catalog-root
`relationships.target` values as document-local pointers. Their catalog
scope remains unchanged. A storage filename is not a replacement base.

The following abbreviated document-view response is based on
[`multi-profile-catalog.json`](samples/multi-profile-catalog.json). The
`public` Category is the response root. The response includes the `schemas`
entry and its Meta entity, but not the entry's Versions. Unrelated Core
attributes are omitted from the example. The absolute URLs use the
illustrative catalog API root `https://catalog.example/xregistry`.

```json
{
  "categoryid": "public",
  "self": "#",
  "xid": "/categories/public",
  "registriesurl": "#/registries",
  "registries": {
    "schemas": {
      "registryid": "schemas",
      "self": "#/registries/schemas",
      "xid": "/categories/public/registries/schemas",
      "metaurl": "#/registries/schemas/meta",
      "meta": {
        "registryid": "schemas",
        "self": "#/registries/schemas/meta",
        "xid": "/categories/public/registries/schemas/meta",
        "defaultversionid": "2",
        "defaultversionurl": "https://catalog.example/xregistry/categories/public/registries/schemas/versions/2"
      },
      "versionsurl": "https://catalog.example/xregistry/categories/public/registries/schemas/versions"
    }
  }
}
```

The Category's `self` is `#` because it identifies the response root.
The other `self` values, `registriesurl`, and `metaurl` use document pointers
to included data. The Meta entity's `defaultversionurl` and the entry's
`versionsurl` target omitted data, so they remain absolute API URLs. `xid`
remains the catalog-scoped identity. If a relationship is present, its
`target` likewise remains a catalog reference even when the target entry
is included.

When a document-view request targets an alias's `versions` collection or
one of the alias's Versions, the server MUST report
[Core `cannot_doc_xref`][Core alias doc] rather than resolve the target or
follow an alias chain. Reading the alias Resource itself in document view
remains valid and MUST preserve Core's non-expanding serialization.

### 3.4. Base Catalog Entries

A base catalog implementation MUST conform to the [Core edition][Core]
used by this draft and apply the authoritative domain model, including
its hierarchy, metadata-only Resources, and Version semantics. It MUST
accept conforming entries without labels, `registrytypes`, `authority`,
`relationships`, `federationprofiles`, `xregurl`, `weburl`, or `registryuri`.

When a domain attribute is supplied, its types and semantic constraints
apply. Unknown `binding` values and relationship types MUST remain valid
catalog data if their common fields are valid. A base catalog is not
REQUIRED to implement any advertised transport or reachability check.

A base entry MAY describe only a website, or have no endpoint at all.
Failure to resolve such an entry MUST NOT invalidate it as catalog data.

## 4. Catalog Attributes

Unless stated otherwise, the attributes in this section are OPTIONAL,
Version-specific, and can change between catalog-description Versions.
The normal Core extension rules apply to additional attributes permitted
by the model.

### 4.1. `xregurl`

- Type: URL.
- Description: The xRegistry *HTTP* API root of the described Registry.
- Constraints:
  - OPTIONAL.
  - MUST be an absolute HTTP or HTTPS Registry root URL without user
    information, a query, or a fragment.
  - MUST NOT be interpreted as a catalog entry XID or a document URL.
  - When supplied with explicit `http` advertisements, at least one
    explicit endpoint MUST match it exactly, as specified in
    [advertisement selection](#62-advertisement-selection).
  - Producers MUST omit `xregurl` if a matching explicit HTTP
    advertisement declares [`via`](#515-via).
  - Its presence is not evidence that the target is reachable or supports
    the Consumer's Core version.
- Examples:
  - `https://schemas.example.com/xregistry`

### 4.2. `weburl`

- Type: URL.
- Description: A human-facing website associated with the entry.
- Constraints:
  - OPTIONAL.
  - MUST be a URL, not an instruction to discover an API automatically.
  - A relative URL MUST be resolved against the catalog Registry root URL,
    treated as a directory. The Consumer MUST NOT resolve `weburl` against
    the entry's Version URL, an advertised endpoint, or a storage path.
  - Without that external catalog URL context, a relative value MAY be
    retained and displayed as supplied. The Consumer MUST NOT guess a base
    URL to resolve it.
  - MUST NOT contribute a federation candidate, even if its scheme is
    HTTP or HTTPS.
- Examples:
  - `https://hub.docker.com/`
  - `about/registries`

### 4.3. `registrytypes`

- Type: Array of strings.
- Description: URI identifiers of domain specifications or models that
  the Producer advertises for the target Registry.
- Constraints:
  - OPTIONAL. An empty array makes no type assertion.
  - Each item MUST be a nonempty absolute URI that identifies a domain or a
    model, rather than a display name such as `schema`.
  - This specification defines no fixed set of domains. Multiple domain
    identifiers MAY be advertised for one target.
  - An identifier denotes only the specification or model it identifies.
    An unversioned URI MUST NOT imply a particular `modelversion`.
  - To identify a particular revision, Producers SHOULD use a URI that
    identifies that revision explicitly. When resolving a target Registry,
    Consumers MUST inspect the applicable [Group][Group version] and
    [Resource][Resource version] type definitions for their OPTIONAL
    `modelversion` and `modelcompatiblewith` declarations. A
    [compatibility declaration][Model compatibility] does not imply
    runtime validation.
    Reading the catalog description alone does not require that inspection.
  - Array order and duplicate identifiers MUST NOT affect binding
    selection. The list is not a target capability response or proof of
    model compatibility.
- Examples:
  - `https://xregistry.io/xreg/domains/schema/specs/model.json`
  - `https://models.example.com/events/1.0/model.json`

### 4.4. `authority`

- Type: URI.
- Description: An identifier for the target Registry's administrative
  authority, such as an organization responsible for its contents.
- Constraints:
  - OPTIONAL.
  - MUST identify an administrative party, not convey credentials.
  - An absolute URI is RECOMMENDED. A relative URI uses the catalog-root
    base and unavailable-base rules defined for `weburl`.
  - MUST NOT be treated as authentication, authorization, a certificate,
    a trust anchor, or proof that the named party endorsed the entry.
  - A shared value MUST NOT establish that two Registries are identical.
- Examples:
  - `urn:example:organization:platform-team`
  - `https://example.com/organizations/platform`

### 4.5. `federationprofiles`

- Type: Array of objects.
- Description: Ordered advertisements of access methods for the logical
  Registry the entry describes.
- Constraints:
  - OPTIONAL. An empty array advertises no explicit access methods.
  - Each object MUST satisfy [Section 5](#5-federation-advertisements).
  - Multiple advertisements MAY use the same `binding` value or endpoint.
  - Producers MUST preserve array order. It determines preference when
    priorities are equal.
  - Multiple advertisements assert access to the same logical Registry,
    which [`registryuri`](#48-registryuri) names when present. They do not
    guarantee identical state or interchangeable revision identifiers.
- Examples:
  - The advertisements in
    [multi-profile-catalog.json](samples/multi-profile-catalog.json).

### 4.6. `relationships`

- Type: Array of objects.
- Description: Typed, descriptive links from this entry to catalog entries.
- Constraints:
  - OPTIONAL. An empty array asserts no relationships.
  - Each object MUST satisfy [Section 7](#7-descriptive-relationships).
  - Relationship order MUST NOT control profile preference.
  - Relationships MUST NOT imply synchronization, automatic traversal,
    write propagation, or trust.
- Examples:
  - The relationships in
    [relationships-catalog.json](samples/relationships-catalog.json).

### 4.7. Core Labels

Labels retain their [Core definition][Core labels]. They are OPTIONAL maps
of ordinary key/value strings, not mandatory localized names. An absent
map, an empty map, and an empty string value are valid. Keys MUST follow
Core map-key rules. This specification assigns no language-tag meaning.

Version labels describe that catalog-description Version. Meta labels
describe the Resource. A Consumer MUST NOT silently substitute Meta labels
for Version labels during selection. An application MAY use language-like
keys by agreement without changing Core comparison rules.

### 4.8. `registryuri`

- Type: `uriabsolute`.
- Description: The
  [Registry identity](../../federation/spec.md#registry-identity) of the
  logical target that the entry describes.
- Constraints:
  - OPTIONAL. A present value MUST be an absolute URI without a fragment.
    Consumers MUST compare decoded `registryuri` strings exactly, without
    normalization.
  - The model sets [`matchversions`][Model matchversions] to `true`.
    Core requires the same value on all Versions or absence on all of
    them. The server reports
    [Core `mismatched_version_attribute`][Core mismatch] for a violation.
    In this domain, the decoded `registryuri` values MUST match exactly.
    Producers MUST create a new entry to name a different Registry or to
    supply an identity when earlier description Versions omitted it.
  - MUST NOT be used as an endpoint, an XID, or a retrieval instruction,
    and MUST NOT contribute an advertisement.
  - Supplies the expected value in the [identity check](#64-identity-check).
    Equal values in different entries assert the same Registry, not the
    same advertisements, `authority`, relationships, or state.
- Examples:
  - `urn:example:registry:supplier`

## 5. Federation Advertisements

### 5.1. Common Fields

An advertisement contains `binding`, `endpoint`, OPTIONAL `priority`,
OPTIONAL `parameters`, and OPTIONAL `via`. The object MUST NOT contain
other fields.
Parameter names MUST follow [Core's attribute-name rules][Core attributes].
Profile-specific extensions belong inside `parameters`.

#### 5.1.1. `binding`

- Type: String.
- Description: The binding discriminator.
- Constraints:
  - REQUIRED and MUST be nonempty.
  - MUST be compared case-sensitively, without normalization.
  - This specification defines `http`, `oci`, `git`, `file`, `opcua`, and
    `mqtt`. Other nonempty strings are valid catalog data.
  - An unknown value MUST NOT be executed as a known binding. For example,
    `HTTP` is not an alias for `http`.
- Examples:
  - `http`
  - `com.example.discovery`

#### 5.1.2. `endpoint`

- Type: URI.
- Description: The serving location interpreted by the selected binding.
- Constraints:
  - REQUIRED.
  - MUST be an absolute URI satisfying the advertised binding's endpoint
    rules. The Consumer checks the endpoint rules of built-in profiles
    before filtering, even for advertisements it does not select.
  - MUST NOT contain user information or embedded credentials.
  - MUST NOT be interpreted as a global entity identifier or an XID.
  - A snapshot selector belongs in the binding parameters when so defined.
    Consumers MUST NOT infer one from an unrelated URL component.
- Examples:
  - `https://schemas.example.com/xregistry`
  - `oci://artifacts.example.com/team/schemas`

#### 5.1.3. `priority`

- Type: Unsigned integer.
- Description: The Producer's preference among advertisements.
- Constraints:
  - OPTIONAL. The Consumer MUST use `0` if the advertisement omits `priority`.
  - MUST be an integer greater than or equal to zero, not a string,
    fractional number, or boolean.
    This is the mathematical value constraint of Core `uinteger`, not an
    unsigned-only JSON token grammar. Integer-valued decimal and exponent
    notation, such as `0.0` and `1e0`, are valid. Negative zero has value zero.
    These spellings do not require rewriting retained metadata.
  - Lower values MUST sort before higher values after caller selection
    and policy are applied. Equal values retain original array order.
  - The absence rule is a selection default, not a Core model `default`
    that mandates serialization of this attribute.
- Examples:
  - `0`
  - `20`

#### 5.1.4. `parameters`

- Type: Object.
- Description: Binding-specific access and revision parameters.
- Constraints:
  - OPTIONAL. The Consumer MUST use an empty object if the advertisement
    omits `parameters`.
  - Producers MUST supply the REQUIRED parameters of each built-in profile
    they advertise.
  - Unknown parameters MAY be retained in catalog metadata. Under
    [Section 6.2](#62-advertisement-selection), the Consumer filters and
    ranks candidates before checking the selected candidate's parameters.
  - For a selected built-in advertisement, the Consumer MUST check for
    unknown parameter names before validating recognized parameter values.
    If any name is unknown, the Consumer MUST report `unsupported_operation`
    without contacting the endpoint. It MUST NOT retry selection with the
    unknown parameter removed or try another advertisement in the same
    operation.
    Otherwise, the Consumer reports `invalid_package` for a missing
    REQUIRED parameter or a malformed parameter value unless the binding
    defines a more specific outcome.
  - Credentials, bearer tokens, passwords, and private keys MUST NOT be
    included. Authentication configuration is external to the catalog.
  - The empty-object default is a processing rule, not a non-scalar Core
    model default.
- Examples:
  - `{}`
  - `{"reference": "stable"}`

#### 5.1.5. `via`

- Type: `uriabsolute`.
- Description: The identity of an intermediary serving this access
  method, such as a protocol bridge.
- Constraints:
  - OPTIONAL. A Producer that omits `via` makes no assertion about
    intermediaries.
  - MUST be an absolute URI without a fragment, compared as an exact
    decoded string without normalization.
  - MUST NOT be used as an endpoint, the target Registry's identity,
    authentication, or authorization.
  - The enclosing description Version MUST supply
    [`registryuri`](#48-registryuri). The Consumer MUST apply the
    [identity check](#64-identity-check) if it selects this advertisement.
  - Caller choice and access policy MAY narrow candidates by `via` under
    [Section 6.2](#62-advertisement-selection). `via` does not change
    ranking.
  - A component serving its own combined view advertises that
    federating Registry. It reports the view's own identity if assigned,
    not a source's identity through `via`.
- Examples:
  - `urn:example:gateway:opcua-mqtt`

### 5.2. HTTP

The `http` profile provides access to the target Registry through the
[Core HTTP binding][HTTP]. Its endpoint MUST be an absolute HTTP or HTTPS URL
of that Registry's root, with no query or fragment. It MUST NOT point to a
Group, Resource, Version, website, or domain document in place of the root.
The `http` profile defines no parameters. A selected HTTP advertisement's
`parameters` object, if present, MUST be empty. Any member triggers the
[unknown-parameter rule](#514-parameters).

Before using the target Registry, the Consumer checks Core version support
and obtains the target's model and capabilities under
[HTTP Advertisement and Bootstrap][HTTP bootstrap].
The endpoint's URL scheme alone does not establish that support.

This advertisement selects the HTTP Registry root without supplying any
binding parameters:

```json
{
  "binding": "http",
  "endpoint": "https://schemas.example.com/xregistry"
}
```

### 5.3. OCI

The `oci` profile accesses Registry snapshots in an OCI Distribution
repository. Its endpoint MUST have the form `oci://host/repository`. A port
MAY be included in the authority. The endpoint MUST NOT embed a tag, digest,
query or fragment. The `oci` scheme is a binding locator defined by this draft,
not a new Core HTTP endpoint.

#### 5.3.1. `parameters.reference`

- Type: String.
- Description: The tag or SHA-256 digest selecting a Registry snapshot root.
- Constraints:
  - REQUIRED.
  - MUST be a tag under [OCI Distribution's manifest reference
    syntax][OCI manifest reference], or `sha256:` followed by 64 lowercase
    hexadecimal digits.
  - A tag is mutable. The Consumer MUST pin the resolved root digest for
    the operation under [OCI Distribution selection][OCI selection].
    The digest identifies exact published bytes.
  - MUST NOT replace a target XID or a target Version's `versionid`.
- Examples:
  - `stable`
  - The digest-pinned advertisement in
    [multi-profile-catalog.json](samples/multi-profile-catalog.json).

Native OCI access does not require an xRegistry HTTP facade. Packaging,
graph completeness, and content verification belong to the OCI federation
binding, not to the catalog. The [OCI image specification][OCI Image] alone
does not establish conformance to that binding.

### 5.4. Git

The `git` profile reads a Registry snapshot from a repository. Its endpoint
MUST be an absolute HTTPS repository URL without a query or fragment. It
MUST NOT be a hosting website's file-view URL. The `git` profile does not
advertise shell commands, SSH credentials, or arbitrary repository execution.

#### 5.4.1. `parameters.revision`

- Type: String.
- Description: The input revision from which the Registry snapshot is read.
- Constraints:
  - REQUIRED.
  - MUST be a complete `refs/...` reference satisfying the
    [Git binding's reference-name rules](../../bindings/git.md#advertisement),
    or a complete 40-digit SHA-1 or 64-digit SHA-256 hexadecimal object ID.
  - Abbreviated object IDs, unqualified branch names such as `main`,
    `HEAD`, and revision expressions MUST NOT be used.
  - The Consumer MUST follow the Git binding's
    [revision and object selection](../../bindings/git.md#revision-and-object-selection)
    rules to select and pin a commit before traversal. The binding's
    [error rules](../../bindings/git.md#errors-and-security) distinguish
    confirmed initial absence, incomplete acquisition before pinning,
    and an unreadable object the resolver needs after pinning.
  - A Git object ID MUST NOT be substituted for an OCI content digest or
    an xRegistry Version ID.
- Examples:
  - `refs/heads/main`
  - `refs/tags/catalog-2026-09`

#### 5.4.2. `parameters.path`

- Type: String.
- Description: The directory containing the Registry document-tree root
  within the selected commit.
- Constraints:
  - OPTIONAL. The Consumer MUST select `xregistry` if the advertisement
    omits `parameters.path`.
  - The Consumer MUST select the repository root for the empty string.
  - A nonempty value MUST meet the Git binding's
    [portable path component rules](../../bindings/git.md#advertisement).
  - The selected path MUST remain within the repository tree. Consumers
    MUST NOT reinterpret it as an operating-system command or a URL.
- Examples:
  - `xregistry`
  - `catalogs/public`
  - `""`

Git and File document-tree access use the same
[directory mapping](../../bindings/mapping.md). The repository path is
not an XID and does not remove Group or Resource type names from entity
identities.

### 5.5. File

The `file` profile reads a Registry representation from a directory. Its
endpoint MUST be an absolute [file URI][File syntax] that identifies that
directory, without a query or fragment. Under
[File advertisement rules][File advertisement], the Consumer reports
`invalid_package` for malformed endpoints, including embedded credentials,
before filtering. For an otherwise valid URI, the Consumer reports
`policy_denied` if the host, path, or root is disallowed.

#### 5.5.1. `parameters.layout`

- Type: String.
- Description: The representation found at the selected directory root.
- Constraints:
  - REQUIRED.
  - MUST be exactly `document-tree` or `oci-layout`.
  - `document-tree` selects a directory with the shared Registry document
    tree. `oci-layout` selects an OCI image layout.
  - A Consumer MUST NOT guess a layout by trying one interpretation after
    another fails.
- Examples:
  - `document-tree`
  - `oci-layout`

#### 5.5.2. `parameters.reference`

- Type: String.
- Description: The selected Registry snapshot root in an OCI image layout.
- Constraints:
  - REQUIRED when `parameters.layout` is `oci-layout`.
  - MUST be absent when `parameters.layout` is `document-tree`.
  - MUST use the tag or SHA-256 digest syntax defined for
    [OCI `reference`](#531-parametersreference).
  - The Consumer applies [File layout selection][File layout] and
    [OCI image layout selection][OCI layout]. For a tag, the Consumer
    reports `not_found` for zero eligible entries and `ambiguous` for
    multiple eligible entries, even when they identify the same digest.
    A digest can select a stored root not listed in `index.json`.
- Examples:
  - `stable`

This advertisement selects a document tree. It omits `parameters.reference`
because the directory contains the Registry root, not an OCI layout:

```json
{
  "binding": "file",
  "endpoint": "file:///C:/catalog-cache/schemas/",
  "parameters": {
    "layout": "document-tree"
  }
}
```

### 5.6. OPC UA

The `opcua` profile accesses a Registry through the [native binding][OPC UA].
Its endpoint MUST be a native OPC UA endpoint URL as defined by that binding.
It identifies a serving location, not the Server Application URI or Namespace
URI. The native binding defines supported transport profiles and endpoint
discovery, including
[advertisement and Registry selection][OPC UA selection] and
[structured reference resolution][OPC UA references].

#### 5.6.1. `parameters.registryroot`

- Type: String.
- Description: A portable NodeId string identifying the Registry root in
  the selected OPC UA Server.
- Constraints:
  - REQUIRED.
  - MUST use the [OPC 10000-6 v1.05.07 portable NodeId syntax][UA NodeId]
    (Section 5.1.12, Table 5). For namespace zero, Producers and Consumers
    MUST use only the identifier, for example `i=85`.
  - In this profile the Producer MUST use `nsu=` for a nonstandard
    namespace, not a persisted `ns=` index. The Consumer maps the
    Namespace URI to the selected Server's namespace table.
  - For a selected advertisement, the Consumer checks for
    [unknown parameters](#514-parameters) first. If all names are known,
    the Consumer reports `invalid_package` for an omitted or `null`
    `parameters.registryroot`.
  - A Server table index or an Application URI MUST NOT be substituted
    for the endpoint or the Registry root.
- Examples:
  - `nsu=urn:example:xregistry;s=Registries/PublicSchemas`

#### 5.6.2. `parameters.applicationuri`

- Type: URI.
- Description: The expected identity of the Server application.
- Constraints:
  - OPTIONAL.
  - MUST be an absolute Application URI, not an endpoint URL inferred
    from its spelling.
  - When present, the selected Server application MUST match this
    identity under [OPC UA application selection][OPC UA selection].
    The Consumer reports `integrity_error` for an identity mismatch under
    the [OPC UA resolver outcomes][OPC UA outcomes].
  - This assertion MUST NOT replace certificate and trust verification.
- Examples:
  - `urn:example:ua:catalog-server`

#### 5.6.3. `parameters.transportprofileuri`

- Type: URI.
- Description: The requested OPC UA transport profile.
- Constraints:
  - OPTIONAL.
  - MUST be an absolute URI identifying the requested OPC UA transport
    profile.
  - If the selected `opcua` advertisement requests an unrecognized or
    unsupported `parameters.transportprofileuri`, the Consumer MUST report
    `unsupported_operation`. It MUST NOT drop that constraint. The selected
    endpoint MUST match the requested profile under the
    [native binding's selection rules][OPC UA selection].
    If no supported binding matches the caller's choice, the Consumer
    reports `unsupported_binding` unless
    [Section 6.2](#62-advertisement-selection) requires `policy_denied`.
- Examples:
  - `http://opcfoundation.org/UA-Profile/Transport/uatcp-uasc-uabinary`

OPC 30460-1 RC2 is an unpublished companion draft. The
[informative OPC UA binding][OPC UA scope] summarizes its mapping.
[Section 10.7][OPC UA deployment] separately proposes `opcua-deploy/1` for
implementations claiming that OPTIONAL [Federation profile][Deployment].
This domain does not define a Cloud Library bridge, NodeSet export domain,
or additional OPC UA Services.

### 5.7. Extensions

The model's advisory `enum` permits extension `binding` values. An extension
SHOULD use a collision-resistant name under its publisher's control and
document its endpoint, parameters, version rules, security properties, and
conformance requirements.

Unknown profiles remain valid catalog descriptions when their common
fields are valid. A Consumer that does not implement their semantics MUST
exclude them from supported resolution candidates. It MUST NOT infer a
known binding from their endpoints. Parameters in an extension profile are
owned by that extension. Their names do not activate built-in semantics.

### 5.8. MQTT

The `mqtt` profile provides access to an exposed Registry view through the
[MQTT 5.0 RPC binding](../../bindings/mqtt.md). The endpoint MUST be a
broker URI of the form `mqtts://host[:port]`, with no credentials, path,
query, or fragment. `parameters.topicbase` is REQUIRED and MUST meet the
binding's topic-base rules. The broker and topic base select the view;
they do not identify an entity within it. No other parameters are defined.
See the binding's [advertisement rules](../../bindings/mqtt.md#advertisement)
for validation and port selection. The binding also defines a native
xRegistry API for clients that address the Registry directly; catalog
discovery does not grant authorization to write to it.

## 6. Discovery and Selection

A Consumer that declares catalog resolution conformance MUST implement this
selection procedure and conform to [shared Federation][Federation]. The
Consumer MUST conform to each binding for which it declares support. It
MUST preserve origin and revision context and report unsupported operations
and failures explicitly. It need not implement every built-in binding.

Read-only federation consumption does not prohibit independent,
authorized catalog editing under Core. Such editing MUST NOT cause
write-through to a target Registry.

The catalog and the Registry it describes have separate identity and
revision scopes. Selecting a catalog-description Version chooses
advertisement metadata. Resolving a target XID happens only after a
binding establishes the target Registry context.

**Figure 1 — Catalog selection establishes a separate target context.**
The diagram is informative. Selection and identity rules remain in this
section and the linked federation clauses.

```mermaid
flowchart TB
  subgraph Catalog["Catalog scope"]
    direction LR
    Entry["Catalog entry<br/>catalog XID"] --> Description["Selected description Version"]
    Description --> Ads["Advertisements and xregurl when present"]
  end
  subgraph Selection["Advertisement selection"]
    direction LR
    Caller["Caller choice, binding support and policy"] --> Eligible["Rank eligible candidates by priority,<br/>then array order"]
  end
  Ads --> Eligible
  subgraph Target["Target Registry scope"]
    direction LR
    Context["Binding context<br/>revision pin when defined"] --> Root["Registry root<br/>target registryid"]
    Root --> XID["Target XID"] --> Version["Target Resource Version"]
  end
  Eligible --> Context
```

Catalog-entry XIDs, catalog-description Version IDs, target Registry
identity, target XIDs, and binding revision pins are distinct values. A
target Resource Version is selected within the target Registry context.
It is not the catalog-description Version or a binding revision pin.

### 6.1. Entry Selection

A Consumer MUST select the containing catalog, Category, and catalog entry
before interpreting advertisements. It resolves entry XIDs within that
catalog only. When selecting by a label, the Consumer MUST name the
collection and apply the [Federation selector rules][Selectors]. It matches
the key exactly and compares literal values, including the empty string,
under [Core's string equality rule][Core filter] at this draft's revision.
An absent key does not match. This domain MUST NOT impose NFC normalization,
language-key selection, or a case-sensitive alternate default.

The Consumer MUST examine every necessary page before reporting a unique
match or `not_found` for zero matches. It reports `ambiguous` for multiple
matches under the [same visibility and completion rules][Selectors].

The Consumer MUST select an explicit catalog-description Version if the
caller supplied one. Otherwise it MUST use the
[Core default Version][Core default].
For a non-alias entry in document view, the Consumer obtains the selected
description Version through the entry's Meta entity and Versions collection.
For an alias entry, the server reports `cannot_doc_xref` for a document-view
request for the Versions collection or a Version under
[Section 3.3](#33-document-view). The Consumer applies the
[binding's resolver outcome][Federation representations] and MUST NOT
substitute API view for that request. It MUST NOT merge advertisements from
different description Versions.

### 6.2. Advertisement Selection

The Consumer MUST apply the following selection rules in order:

1. The Consumer validates the selected description Version's `registryuri`
   if present and reads that Version's `federationprofiles` array in
   original order. Only omission supplies an empty array by default.
   Before filtering, the Consumer validates every advertisement's
   [common fields](#51-common-fields), including `endpoint`. It preserves
   unknown `binding` values as catalog data. The Consumer reports
   `invalid_package` for a malformed `registryuri`, an invalid
   `federationprofiles` value, or malformed common fields. Examples include
   embedded credentials in any endpoint and `null` in `federationprofiles`,
   `priority`, or `parameters`. The Consumer also reports `invalid_package`
   if any advertisement declares `via` but the selected description Version
   omits `registryuri`.
2. If the selected description Version supplies `xregurl`, the Consumer
   validates it as an [HTTP root](#41-xregurl) and reports `invalid_package`
   for an invalid value. Only when that Version supplies both `xregurl`
   and explicit `http` advertisements does the Consumer compare their
   decoded `endpoint` strings with the decoded `xregurl` string exactly,
   without URI normalization. In that case the Consumer MUST report
   `invalid_package` if none matches or if any matching advertisement
   declares `via`.
3. If `xregurl` is present, the Consumer appends an implicit `http`
   candidate with that endpoint, priority `0`, and empty parameters after
   the explicit advertisements. The Consumer MUST NOT inherit the implicit
   candidate's defaults from an explicit candidate.
4. The Consumer applies the caller's choice, if any, such as a `binding`
   value or an advertisement by original array position. If policy denies
   an explicitly selected advertisement, the Consumer reports `policy_denied`.
5. From the matching advertisements (all when the caller did not narrow
   the choice), the Consumer excludes unsupported `binding` values. If
   none remain, it reports `unsupported_binding`. It applies access policy
   to the supported candidates, including any `via`. If policy denies them
   all, it reports `policy_denied`; otherwise it continues with the
   permitted candidates. The Consumer MUST NOT contact a denied target.
6. The Consumer orders eligible candidates by ascending priority, treating
   an omitted priority as `0`. It preserves original array order for equal
   priorities, including the appended implicit candidate.
7. The Consumer selects the first candidate and validates only that
   candidate's [binding parameters](#514-parameters) before contacting
   the endpoint or establishing the target Registry context. For built-in
   bindings, it checks unknown names before recognized values.

Repeated advertisements are permitted. Exact duplicates do not create
ambiguous Registry selection: the first equally ranked candidate wins.
Candidates with the same endpoint but different parameters or priorities
MUST retain those distinctions. In particular, a matching explicit HTTP
advertisement does not change the implicit candidate's zero priority.
Map iteration order MUST NOT be used to rank advertisements.

Caller choice and policy narrow the candidate set before ranking by priority.
Priority neither replaces an explicit choice nor bypasses access policy.

| Selection input | Result |
| --- | --- |
| Caller choice and policy leave multiple eligible candidates | Lower priority is preferred. Original array order breaks ties. |
| Caller choice leaves one eligible candidate | That candidate is selected, regardless of a different candidate's lower priority. |
| No caller choice | Priority and then original array order select among eligible candidates. |
| Caller explicitly selects a denied advertisement, or policy denies all otherwise supported matching candidates | The Consumer reports `policy_denied`. |
| No supported candidate matches the choice, or none is supported when there is no choice | The Consumer reports `unsupported_binding`, unless the caller explicitly selected a denied advertisement. |

The [multiple-profiles example](samples/multi-profile-catalog.json)
illustrates the candidate inputs.

After selection, the Consumer interprets target XIDs in the selected
[Registry context][Federation terms] and uses the
[Federation read operations][Federation read].

### 6.3. Consistency and Failure

An entry's advertisements assert access to one logical target Registry.
The target Registry's exposed contents can differ between access methods
at a given instant. A Consumer MUST record the chosen catalog entry,
description Version, advertisement, and binding revision separately from
target entity IDs. It MUST NOT equate two target snapshots solely because
their endpoint URLs, labels, or target Registry roots' `registryid` values
match.

The Consumer MUST apply the [shared Federation read procedure][Federation read]
to the selected Registry. Neither `registrytypes` nor a successful endpoint
connection replaces that procedure.

If evidence that the Consumer already has for the selected description
Version shows that its advertisements identify different logical
Registries, the Consumer MUST report `integrity_error`. This rule applies
even without an expected identity. It does not require the Consumer to
contact an unselected endpoint. The Consumer separately applies the
[expected-identity check](#64-identity-check) to the selected root.

Once a candidate has been selected, the Consumer MUST NOT fall back to
another candidate after a failure. A caller MAY initiate a new operation
with an explicit alternative after inspecting the failure. This specification
does not authorize automatic retries through weaker trust or integrity
mechanisms.

### 6.4. Identity Check

The Consumer MUST reconcile the selected description Version's
`registryuri` and any caller-supplied expectation under
[Federation Read Operations][Federation read] before contacting the target.
If an expected identity applies, the Consumer checks the selected
Registry root under [Federation Registry Identity][Federation root identity]
before resolving the requested XID or returning a result. The Consumer
reports a root read failure as that failure, not as an identity mismatch.

A match establishes that the selected context claims the described
Registry. It does not authenticate the claim, establish equal state, or
replace binding checks such as
[`applicationuri`](#562-parametersapplicationuri). For `via`, caller
policy MUST authorize the serving peer and configured route for the
target Registry.

When no expectation applies, the Consumer does not compare the selected root
against an expected value. This does not override the
[known-conflict rule](#63-consistency-and-failure). The Consumer reports a
source identity in origin information only when the source reports one and
policy permits disclosure.

### 6.5. Federation-Resolvable Entry

A federation-resolvable entry MUST first satisfy the
[base catalog requirements](#34-base-catalog-entries). The selected
description Version MUST provide at least one valid advertisement for a
binding supported by the Consumer, explicitly or through `xregurl`,
with all parameters needed to identify the target. When applicable, the
[HTTP consistency](#62-advertisement-selection) rules apply. If any
advertisement declares `via`, the Version MUST supply `registryuri`.

This classification depends on the Consumer's supported bindings, not on
the access policy for a particular operation. An entry can be resolvable
even when [selection](#62-advertisement-selection) reports `policy_denied`.
It does not guarantee a successful selection or current endpoint
availability. If the selected advertisement fails parameter validation,
another valid advertisement does not make that operation succeed.
A caller MAY start a new operation with an explicit alternative under
[Section 6.3](#63-consistency-and-failure).

A well-formed extension-only entry can be resolvable by an extension-aware
Consumer and unsupported by another. A website-only entry is not
federation-resolvable.

## 7. Descriptive Relationships

A relationship contains REQUIRED `type` and `target` fields and OPTIONAL
Core `labels`. No other fields are defined in the relationship object.

### 7.1. `type`

- Type: String.
- Description: The asserted relationship from this entry to the target.
- Constraints:
  - REQUIRED and MUST be nonempty.
  - Defined values MUST be recognized case-sensitively. Other values
    remain valid extensions and MUST NOT acquire a built-in meaning.
  - The following built-in meanings are descriptive assertions, not
    resolution or synchronization instructions.
- Examples:
  - `derived-from`
  - `com.example.curated-with`

| Value | Meaning |
| --- | --- |
| `depends-on` | Source contents can refer to target contents. |
| `derived-from` | The target is asserted to be a source of provenance. |
| `supersedes` | The source is the publisher's suggested replacement. |
| `mirrors` | The source is asserted to be a copy of target contents. |
| `federates-with` | Source and target are intended for a consuming view. |

`mirrors` MUST NOT be treated as proof of matching bytes, revision,
completeness, or freshness. `supersedes` MUST NOT automatically redirect
selection, and `depends-on` does not enumerate all transitive dependencies.

### 7.2. `target`

- Type: URI.
- Description: The catalog entry about which the relationship is asserted.
- Constraints:
  - REQUIRED.
  - A leading `/` MUST denote a catalog-root Resource XID of the form
    `/categories/<categoryid>/registries/<registryid>`. It MUST NOT be a
    network-path reference beginning `//`.
  - An absolute URI MUST identify a catalog entry in another catalog,
    not merely a target Registry's serving endpoint. This is a Producer
    assertion. Catalog validators can check URI syntax without fetching the
    entry; validation need not verify that assertion by dereferencing the
    URI. If the containing catalog's URL is unavailable, an offline
    validator might not be able to tell whether the target is in a different
    catalog.
  - Other relative references, including `../`, bare IDs, and document
    fragments, MUST NOT be used.
  - The local base remains the containing catalog Registry, even when
    the relationship is read from a stand-alone Version document.
  - The target need not be available or present in the serialized
    document. A dangling descriptive link is valid catalog data.
- Examples:
  - `/categories/public/registries/canonical`
  - `https://catalog.example.net/categories/shared/registries/events`

### 7.3. `labels`

- Type: Map of strings to strings.
- Description: Ordinary Core labels describing this relationship.
- Constraints:
  - OPTIONAL and MAY be empty.
  - Keys and values MUST follow [Core label rules][Core labels],
    including permitting an empty string value.
  - MUST NOT select an endpoint, imply a language-key comparison rule, or
    establish trust.
- Examples:
  - `{"purpose": "discovery", "note": ""}`

Relationships MAY contain cycles and duplicate assertions. Consumers
MUST NOT traverse them automatically as part of ordinary entry selection.
An application explicitly traversing them MUST apply access policy,
cycle detection, and finite depth and size limits, and MUST report limits
rather than presenting truncated results as complete.

## 8. Error Handling

Catalog writers and servers MUST apply Core model, attribute, and entity
errors. For example, the server reports
[`invalid_attribute`](../../../core/spec.md#invalid_attribute) when a value
violates an attribute constraint and
[`unknown_attribute`](../../../core/spec.md#unknown_attribute) when Core
disallows an unrecognized attribute. This domain adds no Core error codes.

During resolution, the Consumer reports `invalid_package` for malformed
catalog metadata and structural conflicts under
[Section 6.2](#62-advertisement-selection). That procedure distinguishes
`unsupported_binding` from `policy_denied`. The Consumer reports
`unsupported_operation` for [unknown parameters](#514-parameters) in the
selected built-in advertisement. If the Consumer cannot read the selected
endpoint, it MUST report the applicable [Federation error][Errors] rather
than return an empty Registry as success.

The Consumer reports `integrity_error` if
[available evidence](#63-consistency-and-failure) shows that advertisements
in the selected description Version identify different logical Registries,
even without an expected identity. Under the
[expected-identity check](#64-identity-check), the Consumer reports this code
for conflicting caller and catalog expectations or for a missing or different
valid root identity when one is expected. Malformed root identity data and
root read failures retain their distinct
[Federation outcomes][Federation root identity].

Normal dangling Core `xref` serialization is not a new federation error.
A dangling descriptive relationship also does not invalidate its source
entry. If a caller explicitly requests the missing target, the Consumer
reports `not_found` for that separate operation.

## 9. Security Considerations

A catalog is untrusted input unless independently authenticated. A URI,
`authority`, label, or relationship is an assertion, not authorization.
Consumers MUST establish endpoint trust and credentials independently.
Producers MUST NOT store credentials in URLs, parameters, labels, or other
catalog metadata.

Consumers MUST apply policy to the selected scheme, destination, and
operation before resolving an advertisement or explicitly following a
relationship. They MUST protect against requests to unintended local or
private services, filesystem escape, redirect loops, and resource
exhaustion. Consumers MUST NOT forward credentials to an unauthorized
destination when following a redirect.

Names, descriptions, labels, and websites MUST be treated as untrusted
display data. Consumers MUST NOT execute catalog strings, repository hooks,
or commands derived from them. Merely displaying `weburl` does not
authorize fetching it.

Digest and commit pins establish particular published bytes or repository
objects, not publisher authorization. Consumers MUST validate integrity
and publisher trust separately, including native OPC UA application and
certificate checks. Catalog mutation, mutable tags, and changing endpoints
can make previously observed descriptions stale.

Consumers MUST NOT treat `registryuri`, `via`, or an identity match as
authentication. Access through an intermediary requires authorization
of the serving peer and route, not just a matching relayed value.

## 10. Semantic Validation

On a catalog write, Producers and servers apply the
[catalog model](#3-registry-model) and
[base entry rules](#34-base-catalog-entries).
They check identifiers, Core metadata, URI bases, advertisement constraints
and [identity agreement across Versions](#48-registryuri). A catalog
write does not require the server to contact an advertised endpoint.
The server reports [Core errors](#8-error-handling).

During resolution, the Consumer applies
[Section 6.2](#62-advertisement-selection)
to the selected description Version. It checks `registryuri`, the common
fields of all advertisements, `via` dependencies and `xregurl` consistency
before filtering. It checks binding-specific parameters only after ranking
and only for the selected advertisement. JSON object order cannot encode
advertisement preference.

Core and this specification govern when a derived description omits or
conflicts with a constraint.

## References

Normative dependencies for this working draft are the repository's Core
1.0-rc4 specifications and the companion unreleased federation contract.
External references below provide the named URI and transport syntax.
They do not imply that this domain is a published transport standard.

- [xRegistry Core][Core]
- [xRegistry Service Model][Model]
- [xRegistry HTTP Binding][HTTP]
- [xRegistry Federation working draft][Federation]
- [OPC UA native binding working draft][OPC UA]
- [RFC 2119][RFC2119]
- [RFC 3986][RFC3986]
- [RFC 8089: File URI Scheme][File URI]
- [OCI Image Specification 1.1.1][OCI Image]
- [OCI Distribution Specification 1.1.1][OCI Distribution]

The [hub root][Hub] and [observed hub model][Hub model] are informative
deployment evidence.

[Core]: ../../../core/spec.md
[Model]: ../../../core/model.md
[HTTP]: ../../../core/http.md
[HTTP bootstrap]: ../../bindings/http-federation.md#advertisement-and-bootstrap
[Core IDs]: ../../../core/spec.md#singularid-id-attribute
[Core types]: ../../../core/spec.md#data-types
[Core attributes]: ../../../core/spec.md#attributes
[Core default]: ../../../core/spec.md#default-version-of-a-resource
[Core Version]: ../../../core/spec.md#version-entity
[Core mismatch]: ../../../core/spec.md#mismatched_version_attribute
[Core labels]: ../../../core/spec.md#labels-attribute
[Core xref]: ../../../core/spec.md#cross-referencing-resources
[Core doc]: ../../../core/spec.md#doc-flag
[Core multiple document view]: ../../../core/spec.md#multiple-document-view
[Core alias doc]: ../../../core/spec.md#cannot_doc_xref
[Core filter]: ../../../core/spec.md#filter-flag
[Model attributes]: ../../../core/model.md#groupsstringresourcesstringattributes
[Model hasdocument]: ../../../core/model.md#groupsstringresourcesstringhasdocument
[Model matchversions]: ../../../core/model.md#attributesstringmatchversions
[Group version]: ../../../core/model.md#groupsstringmodelversion
[Resource version]: ../../../core/model.md#groupsstringresourcesstringmodelversion
[Model compatibility]: ../../../core/model.md#groupsstringmodelcompatiblewith
[Federation]: ../../federation/spec.md
[Federation terms]: ../../federation/spec.md#notations-and-terminology
[Federation representations]: ../../federation/spec.md#representations
[Deployment]: ../../federation/spec.md#downstream-deployment
[Selectors]: ../../federation/spec.md#selectors
[Errors]: ../../federation/spec.md#errors
[Federation root identity]: ../../federation/spec.md#registry-identity
[Federation read]: ../../federation/spec.md#read-operations
[OPC UA]: ../../bindings/opcua.md
[OPC UA scope]: ../../bindings/opcua.md#1-scope
[OPC UA outcomes]: ../../bindings/opcua.md#111-federation-resolver-outcomes
[OPC UA deployment]: ../../bindings/opcua.md#107-downstream-deployment
[UA NodeId]: https://reference.opcfoundation.org/specs/OPC-10000-6/v1.05.07/5.1.12
[OPC UA selection]: ../../bindings/opcua.md#101-advertisement-and-registry-selection
[OPC UA references]: ../../bindings/opcua.md#102-structured-reference-resolution
[RFC2119]: https://www.rfc-editor.org/rfc/rfc2119
[RFC3986]: https://www.rfc-editor.org/rfc/rfc3986
[File URI]: https://www.rfc-editor.org/rfc/rfc8089
[File syntax]: https://www.rfc-editor.org/rfc/rfc8089#section-2
[File advertisement]: ../../bindings/file.md#advertisement-and-file-uri
[File layout]: ../../bindings/file.md#layout-selection-and-reads
[OCI layout]: ../../bindings/oci.md#22-image-layout-selection
[OCI selection]: ../../bindings/oci.md#21-distribution-selection
[OCI Image]: https://github.com/opencontainers/image-spec/tree/v1.1.1
[OCI Distribution]: https://github.com/opencontainers/distribution-spec/blob/v1.1.1/spec.md
[OCI manifest reference]: https://github.com/opencontainers/distribution-spec/blob/v1.1.1/spec.md#pulling-manifests
[Hub]: https://hub.xregistry.io/xreg/
[Hub model]: https://hub.xregistry.io/xreg/model
