# WoT Registry Service - Version 1.0-rc4

<!-- words: WoT JSON-LD Servient affordances affordance discoverability tm -->
<!-- words: td thingdescription thingdescriptionid thingdescriptionurl -->
<!-- words: thingdescriptions thingdescriptionsurl thingdescriptionscount -->
<!-- words: thingdescriptionbase thingmodel thingmodels thingmodelid -->
<!-- words: thingmodelurl thingmodelsurl thingmodelscount thingmodelbase -->
<!-- words: thingdescriptiongroup thingdescriptiongroups -->
<!-- words: thingdescriptiongroupid thingdescriptiongroupsurl -->
<!-- words: thingdescriptiongroupscount thingmodelgroup thingmodelgroups -->
<!-- words: thingmodelgroupid thingmodelgroupsurl thingmodelgroupscount -->
<!-- words: invokeaction readproperty writeproperty subscribeevent -->
<!-- words: securitydefinitions versionmode urn href workbench fabrikam -->
<!-- words: lamp lighting jwt tenantid deviceid formatvalidated -->
<!-- words: compatibilityvalidated formatvalidatedreason -->
<!-- words: compatibilityvalidatedreason coap describedby integrators -->
<!-- words: lifecycles modbus opc tds tms ua matchversions wotid wotids -->
<!-- words: derivedfrom canonicalurl standardsbody submodel spdx openusd -->
<!-- words: toolchain byom contoso maturity publisher nosniff validateformat -->
<!-- words: shortself documenturl REQUIREDEXTENSIONS -->
<!-- words: allowprerelease contentdigest minversion prereleases unversioned versionorigin -->
<!-- words: namespace sourcename uav viewversion iri jsonld -->
<!-- words: percent dereferenceable affordanceselector -->
<!-- words: compatibilityline wotversionprofile wotversion vn -->
<!-- words: curated observedat observerid sourcekey -->
<!-- words: modelname -->
<!-- words: originversion -->
<!-- words: datatypedefinitions opcfoundation originregistry sourcedigest -->
<!-- words: strictvalidation subthing validatecompatibility wotproj -->
<!-- words: detailsurl registryuri versioninfo -->

## Abstract

This specification extends the xRegistry document format and API
[specification][xRegistry Core] with a WoT (Web of Things) Registry for
storing, managing, and discovering W3C
[WoT Thing Description (WoT-TD)][WoT-TD-1.1] and
[WoT Thing Model (WoT-TM)][WoT-TM-1.1] documents.

This draft uses xRegistry Core and its HTTP binding at revision `4966096b`,
which defines `documenturl` for HTTP document retrieval.

## Table of Contents

- [WoT Registry Service - Version 1.0-rc4](#wot-registry-service---version-10-rc4)
  - [Abstract](#abstract)
  - [Table of Contents](#table-of-contents)
  - [1. Overview](#1-overview)
    - [1.1. Thing Descriptions and Thing Models](#11-thing-descriptions-and-thing-models)
    - [1.2. Relationship to Other xRegistry Specs](#12-relationship-to-other-xregistry-specs)
    - [1.3. Versioning](#13-versioning)
    - [1.4. Document Store](#14-document-store)
  - [2. Notations and Terminology](#2-notations-and-terminology)
    - [2.1. Notational Conventions](#21-notational-conventions)
    - [2.2. Terminology](#22-terminology)
      - [2.2.1. Thing Description](#221-thing-description)
      - [2.2.2. Thing Model](#222-thing-model)
      - [2.2.3. WoT Identifier](#223-wot-identifier)
    - [2.3. Thing Description Group](#23-thing-description-group)
    - [2.4. Thing Model Group](#24-thing-model-group)
  - [3. WoT Registry Model](#3-wot-registry-model)
  - [4. WoT Registry](#4-wot-registry)
    - [4.1. Thing Description Groups](#41-thing-description-groups)
    - [4.2. Thing Description Resources](#42-thing-description-resources)
    - [4.3. Thing Model Groups](#43-thing-model-groups)
    - [4.4. Thing Model Resources](#44-thing-model-resources)
    - [4.5. Formats](#45-formats)
      - [4.5.1. WoT Thing Description](#451-wot-thing-description)
      - [4.5.2. WoT Thing Model](#452-wot-thing-model)
    - [4.6. Provenance and Selection Metadata](#46-provenance-and-selection-metadata)
    - [4.7. Discovery Provenance](#47-discovery-provenance)
  - [5. Identity and Resolution](#5-identity-and-resolution)
    - [5.1. WoT Identifiers and Registry Ids](#51-wot-identifiers-and-registry-ids)
      - [5.1.1. Breaking Changes and Successor Identifiers](#511-breaking-changes-and-successor-identifiers)
    - [5.2. Preserving Customer Documents](#52-preserving-customer-documents)
    - [5.3. Lookup](#53-lookup)
      - [5.3.1. CloudEvents WoT Source Resolution](#531-cloudevents-wot-source-resolution)
      - [5.3.2. Retention of Descriptor-Linked Versions](#532-retention-of-descriptor-linked-versions)
    - [5.4. Versioned Reference Resolution](#54-versioned-reference-resolution)
      - [5.4.1. Floors and Pins](#541-floors-and-pins)
      - [5.4.2. Resolver Algorithm](#542-resolver-algorithm)
      - [5.4.3. Errors](#543-errors)
      - [5.4.4. Publication closure](#544-publication-closure)
      - [5.4.5. Payload Schema Capture](#545-payload-schema-capture)
    - [5.5. Incremental Profile](#55-incremental-profile)
      - [5.5.1. Publication](#551-publication)
      - [5.5.2. Compatibility Line](#552-compatibility-line)
  - [6. Relationships and Cross-References](#6-relationships-and-cross-references)
    - [6.1. Thing Description to Thing Model](#61-thing-description-to-thing-model)
    - [6.2. Thing Description to Thing Description](#62-thing-description-to-thing-description)
    - [6.3. Thing Description to Endpoint Registry](#63-thing-description-to-endpoint-registry)
    - [6.4. Thing Description to Schema Registry](#64-thing-description-to-schema-registry)
    - [6.5. Affordance Grouping](#65-affordance-grouping)
  - [7. Security](#7-security)

## 1. Overview

A WoT Registry stores and manages two W3C Web of Things document classes.
Thing Descriptions (TDs) describe concrete, network-facing Things. Thing Models
(TMs) define reusable, abstract templates for classes of Things.

Device fleets, gateways, integrators, and consuming applications use the
Registry to share Thing metadata. W3C [WoT Discovery][WoT-Discovery]
describes how to obtain TDs. This Registry also supports discovery of TMs.
TDs and TMs can also be cross-referenced from xRegistry
[Endpoint][xRegistry Endpoint],
[Message][xRegistry Message], and [Schema][xRegistry Schema] entries.

### 1.1. Thing Descriptions and Thing Models

A Thing Description (TD) is a [JSON-LD 1.1][JSON-LD] document conforming to
[WoT-TD 1.1][WoT-TD-1.1]. It identifies a deployed Thing, declares its
properties, actions, and events, and provides `forms` that bind those
interaction affordances to network endpoints over protocols such as HTTP,
MQTT, CoAP, OPC-UA, or Modbus.

A JSON-LD document is JSON whose context defines the meaning of its terms.
WoT document semantics come from the WoT specifications. A resolver uses
the applicable JSON-LD context where this draft calls for expanded terms.

A Thing Model (TM) is a JSON-LD 1.1 document conforming to
[WoT-TM 1.1][WoT-TM-1.1]. It describes an abstract class of Things and
typically omits the network target (`href`) from its forms. A TD can
identify the TM it derives from with a `type` link under
[Section 6.1](#61-thing-description-to-thing-model). That TM can reuse
other TMs under the W3C [Extension and Import][WoT-TM import] rules.
JSON-LD `@type` declares a type; it does not instruct a processor to merge
documents and is not the `type` link relation.

Although both document classes use JSON-LD and share part of its vocabulary,
a WoT Registry MUST treat them as distinct Resource types. Their intended use,
validation rules and lifecycles differ.

### 1.2. Relationship to Other xRegistry Specs

A WoT Registry is complementary to the xRegistry [Endpoint][xRegistry Endpoint],
[Message][xRegistry Message], and [Schema][xRegistry Schema] registries:

- An implementation MAY correlate a TD Form's `href` with a network address
  described by an [`endpoint` Group][Endpoint Groups]. See
  [Section 6.3](#63-thing-description-to-endpoint-registry).
- A TD MAY link to an external schema in the Schema Registry. The link
  does not require the Consumer to import or validate that schema. See
  [Section 6.4](#64-thing-description-to-schema-registry).
- A Thing Description MAY link to the Thing Model it derives from. See
  [Section 6.1](#61-thing-description-to-thing-model).

The [xRegistry Publication working draft](../../publication/spec.md) defines
immutable snapshots and domain-closure requirements. WoT closure records
exact Versions for entry documents and recognized, reachable in-scope
references. [Section 5.4.4](#544-publication-closure) defines the binding
coverage claim. That claim does not establish that a Consumer can
reconstruct a published resolved TD.

For ordinary storage, this specification does not require the Registry to
resolve or validate the cross-references listed above. An implementation
MAY check that a referent exists, but it still stores and serves the document
when a referent is absent. The requirements for a publication claiming
closure are separate. A Consumer composing a TD from Thing Models or
binding an affordance to an endpoint depends on those references independently
of the Registry's checks.

### 1.3. Versioning

A Registry exposes either the [Semantic Versioning][SemVer] (SemVer)
[model](model.json) or the [Incremental model](model-incremental.json).
The SemVer profile uses semantic precedence. The Incremental profile uses
increasing integer IDs within one Resource sequence. The read-only Registry
attribute `wotversionprofile` identifies the model as `semver` or
`incremental`. If a trusted source omits `wotversionprofile`, the Consumer
interprets the omission as `semver` only if it already knows the source
uses the legacy SemVer model. The Consumer MUST NOT infer SemVer from
omission alone. Neither a Version ID nor an authored document field
identifies the profile.

The resolver reports `unknown-profile` if trusted metadata does not
establish the target profile for live selection, snapshot acceptance, or
ranking multiple replay digest matches. Raw exact replay otherwise does
not require a known profile.

The Producer supplies the document and its Version metadata. Before
publishing a Version under either profile, the publishing authority MUST
inspect the authored fields in the actual document to establish the
assignment and identity under that profile. An opaque store or a
store that only redirects requests cannot establish conformance on its own.
The Incremental profile uses [Section 5.5](#55-incremental-profile) in place
of the SemVer assignment, compatibility and successor rules below. Both
profiles share the document, identity and retrieval rules.

Each Version of a `thingdescription` or `thingmodel` Resource holds a complete
WoT document, stored according to the byte-preservation rules in
[Section 5.2](#52-preserving-customer-documents). The Resource ID and the
`wotid` in Version metadata remain stable across compatible revisions.
The models declare `wotid` with Core's
[`matchversions`][xRegistry matchversions]. The Registry reports
`mismatched_version_attribute` if that case-insensitive comparison fails.
In both WoT profiles, the Registry MUST also compare
the decoded `wotid` strings exactly across Versions of the same
Resource and reject a Version whose value differs, including a
case-only difference. In the SemVer profile, a Thing Model's major
version MUST be part of its `wotid`.
[Section 5.1.1](#511-breaking-changes-and-successor-identifiers) defines how a
Producer publishes a breaking Thing Model change.

In the SemVer profile, Thing Model and Thing Description Resources MUST use Core
[`versionmode`][Core versionmode] `semver` and
[`singleversionroot`][Core singleversionroot] `true`. Core orders each
Resource's [`ancestorid`][Core ancestorid] lineage by SemVer precedence and
forbids multiple roots with these aspects. [TD VersionInfo][WoT-TD version]
and [TM Versioning][WoT-TM version] define the authored fields. This
profile assigns Version IDs as follows:

| Resource | Authored field | SemVer without build metadata that fits a Core ID | Missing or non-SemVer |
| --- | --- | --- | --- |
| TM | `version.model` | `versionid` MUST equal the decoded authored string exactly. | The Registry MUST assign `0.0.0-N`. |
| TD | `version.instance` | `versionid` MUST equal the decoded authored string exactly. | The Registry MUST assign `0.0.0-N`. |

For either Resource type, the Registry MUST inspect the authored field
without modifying the stored document. It MUST NOT add a missing field or
rewrite a non-SemVer value.

The Registry MUST reject publication as `invalid-version` if an authored
SemVer value includes build metadata (`+build`) or exceeds Core's
128-character limit. Core's [ID constraints][Core id constraints] exclude
`+`. Neither case selects a generated ID.

`N` is the lowest positive integer whose complete id is not already used
in the Resource. If the generated ID does not fit Core's ID length limit,
the Registry MUST reject publication as `version-exhausted` without creating
a Version. The Registry MUST assign an omitted `versionid`. Before comparing
a supplied `versionid` with the assignment, the Registry MUST reject an ID
that violates Core's ID grammar as `invalid-version`. The Registry MUST
reject a valid ID that differs from the assignment as `version-mismatch`.
Core requires an immutable, unique [`versionid`][Core versionid]. This extension
defines the assignment in place of its default
[Version ID algorithm][Core Version IDs].

The Registry MUST perform assignment and creation atomically with respect to
concurrent writes, so it cannot assign the same generated id to two writes.

Each Thing Model Version and each Thing Description Version MUST have a
server-set, read-only `versionorigin`. In the SemVer profile its value MUST
be `authored` when the ID comes from a SemVer authored field, and `generated`
otherwise. [Section 5.5.1](#551-publication) defines the Incremental values.

The Registry MUST ignore client-supplied `versionorigin` under the
[Core Model `readonly` rules][Core read-only rules]. The model initializes
the attribute to `authored`. When the Registry assigns a generated ID, it
MUST replace that initial value with `generated`. The model default does
not replace the assignment rules above.

Generated SemVer IDs are prereleases. They MUST NOT be used as minimum-version
floors, even when the target Version is absent. Generated Incremental IDs
MAY be used as floors under [Section 5.4.1](#541-floors-and-pins).

A TD's `version.model` describes a model dependency, not the TD's instance
version. [Section 5.4](#54-versioned-reference-resolution) defines when it
sets an implicit floor and how floors apply to TD and TM references.

These pseudo-JSON fragments show the authored version and the Version
attributes the Registry assigns. Ellipses mark omitted members. The TM
reference's `tm:minVersion` constrains the dependency, not the TM's own
`versionid`.

```yaml
{
  "id": "urn:example:pump:v1",
  "version": { "model": "1.4.0" },
  "properties": {
    "pressure": {
      "tm:ref": "./base.tm.json#/properties/pressure",
      "tm:minVersion": "1.2.0"
    }
  },
  ...
}
```

```yaml
{
  "versionid": "1.4.0",
  "versionorigin": "authored",
  ...
}
```

A TD's `version.instance` determines its own Version ID independently of
the floor on a TD it extends. In this example the Version gets
`versionid: "2.0.0"` and `versionorigin: "authored"`:

```yaml
{
  "@context": [...],
  "id": "urn:example:pump:42",
  "version": { "instance": "2.0.0" },
  "links": [
    {
      "rel": "td:extends",
      "href": "urn:example:pump:base",
      "td:minVersion": "1.4.0"
    }
  ],
  ...
}
```

For SemVer Thing Models, the Resource's `meta.compatibility` MUST default
to `backward`. Core defines the scope of that value and of
`backward_transitive` in its
[Compatibility Attribute clause][Core compatibility].

The Producer has a separate WoT publication requirement. For a compatible
TM revision in the same Resource, the Producer MUST check every earlier
Version in that Resource's Core [`ancestorid`][Core ancestorid] lineage.
The revision MUST NOT remove or narrow an affordance, a data schema, or
an `@type`, or introduce a new mandatory member. Narrowing includes
reducing the accepted values or operations of an existing member.
The Producer MUST use a successor Resource for a breaking change even
when the Registry does not check compatibility.

The Registry checks Versions against their Resource's `meta.compatibility`
under Core's [`validatecompatibility`][Core validatecompatibility] and
[`strictvalidation`][Core strictvalidation] rules. The Producer's check
against every earlier Version is independent of this validation. A
deployment can select `backward_transitive` for transitive Core validation.

In the SemVer profile, when the Resource's
[`meta.defaultversionsticky`][Core defaultversionsticky] is `false`,
Core's [`versionmode`][Core versionmode] determines the default. The
Registry MUST NOT replace the default `1.1.0` with a late
`1.0.1`. It MUST honor a sticky default.

Reference resolution additionally applies floors and prerelease eligibility in
[Section 5.4](#54-versioned-reference-resolution). An ordinary unversioned
Resource retrieval serves [Core's default Version][Core defaults].

For migration, an operator SHOULD inventory every Version and root of a
legacy Resource before enabling this model. Compatible TM roots SHOULD be
imported into one SemVer-ordered lineage with ids assigned by the rules above.
Incompatible roots MUST be placed in distinct Resources with distinct
major-version `wotid`s.

The operator SHOULD inventory legacy TD Resources with manually assigned
`versionid`s and re-import them with ids assigned from `version.instance` or
generated by these rules.

Where changing an old immutable id or authored document would be necessary,
the operator SHOULD preserve the legacy Resource outside the conforming
collection and import a copy under a new Resource ID.

The operator MUST preserve authored bytes, record old-to-new Registry paths
for callers holding pins, and establish a valid default before enabling
`singleversionroot`. The path mapping records the migration; it does not
redirect an exact pin or guarantee that the old path remains available.
An operator MUST NOT claim that an unresolved multiple-root Resource
conforms to this model.

`tm:minVersion` and `td:minVersion` are proposed extensions to the W3C WoT
Thing Description. They are not part of the published WoT 1.1 Recommendation.
[Sections 5.4](#54-versioned-reference-resolution) and
[6.2](#62-thing-description-to-thing-description) define their use in
Registry selection, not a document composition algorithm.

### 1.4. Document Store

The WoT Registry is a document store. The `thingdescription` and `thingmodel`
Resource types use the xRegistry Core default of
[`hasdocument`][xRegistry hasdocument] `true`; [model.json](model.json)
therefore does not declare it.

Clients can read the Resource metadata or retrieve its domain document.
The applicable protocol binding defines how clients request each
representation. For Resource and Version metadata in the HTTP API view,
the [xRegistry HTTP binding][Core HTTP views] uses these URL forms:

| URL form | Target | Representation |
| --- | --- | --- |
| [`self`][xRegistry self] | Metadata | xRegistry attributes. |
| [`documenturl`][xRegistry documenturl] | Document | Location of the local or external document. |
| [`shortself`][xRegistry shortself], when enabled | Document | Alternative document URL. |

The Core [`doc` flag][Core document view] selects document-view metadata.
This view uses `self` pointers and omits `documenturl`, `shortself`, and
the default Version attributes projected onto a Resource.

When the Registry serves stored bytes, the response media type follows
[Section 4.2](#42-thing-description-resources) for TDs or
[Section 4.4](#44-thing-model-resources) for TMs. For external documents,
Core's HTTP [Resource][Core HTTP get Resource] and
[Version][Core HTTP get Version] operations also allow a redirect to the
Version's `thingdescriptionurl` or `thingmodelurl`. A redirect does not
guarantee the external bytes or their media type.

An xRegistry-unaware WoT Consumer MAY use a Version's `documenturl` or
`shortself` URL as a regular WoT TD or TM URL. In the HTTP API metadata
body, [`self`][Core HTTP self] ends in `$details`. On a document response,
[`xRegistry-self`][Core HTTP document headers] omits that suffix and
`xRegistry-detailsurl` identifies the metadata.

Addressing a `thingdescription` or `thingmodel` Resource without naming a
Version serves that Resource's [Core default Version][Core defaults].
[Section 5.3](#53-lookup) describes both forms of retrieval.

## 2. Notations and Terminology

### 2.1. Notational Conventions

The key words "MUST", "MUST NOT", "REQUIRED", "SHALL", "SHALL NOT", "SHOULD",
"SHOULD NOT", "RECOMMENDED", "MAY", and "OPTIONAL" in this document are to be
interpreted as described in [RFC 2119](https://www.rfc-editor.org/rfc/rfc2119).

Clients can omit OPTIONAL attributes.
[Core's attribute and extension rules][Core attributes] govern when the
server stores supplied attributes or rejects the write.

In the pseudo JSON format snippets `?` means the preceding attribute is
OPTIONAL, `*` means the preceding attribute MAY appear zero or more times,
and `+` means the preceding attribute MUST appear at least once. An
unquoted `#` starts a comment in these pseudo-JSON snippets.
Whitespace characters in the JSON snippets are used for readability and are
not normative.

### 2.2. Terminology

#### 2.2.1. Thing Description

The Thing Description is the WoT-TD 1.1 JSON-LD document. A
`thingdescription` Resource groups one or more Versions for the same Thing
instance, each holding one such document. Addressing the Resource without
naming a Version serves its [default Version][Core defaults].

The TD's [`version.instance`][WoT-TD version], when present, carries its
revision, including breaking major revisions. A major revision keeps the
same `wotid` and Resource, and the same `id` if the document supplies one.
If a Resource declares [`meta.compatibility`][Core compatibility],
all its Versions MUST adhere to that policy. A TD that identifies a different
Thing MUST use a distinct `wotid` and a corresponding Resource. See
[Section 1.3](#13-versioning).

#### 2.2.2. Thing Model

The Thing Model is the WoT-TM 1.1 JSON-LD document. A `thingmodel`
Resource groups its Versions, each holding one such document. The
Resource's `meta.compatibility`, when specified, governs compatibility.

A Thing Model describes a class of Things and typically lacks concrete `href`
values in its forms. A Thing Description instead describes a specific deployed
Thing instance.

#### 2.2.3. WoT Identifier

A WoT document can carry its identifier as a URI in the `id` member, as
defined by [WoT TD 1.1 §5.3.1.1][WoT-TD base], for example
`urn:fabrikam:lamp:42`.
Other WoT documents and tools use it to identify what the document
describes, independently of its storage location.

The Version's `wotid` holds the WoT identifier. The Resource's
`thingdescriptionid` or `thingmodelid` identifies the Resource within its
Group's collection. The two attributes MAY hold the same string when the
WoT identifier satisfies [Core's ID grammar][Core id constraints]. For
example, `https://fabrikam.example/things/lamp-42` is not a legal Resource ID.
[Section 5.1](#51-wot-identifiers-and-registry-ids) defines how the two
relate.

### 2.3. Thing Description Group

A Thing Description Group contains Thing Descriptions related in an
application-defined way, for example all TDs for a tenant, fleet, or physical
site. This specification places no restriction on which Thing Descriptions a
Group contains.

### 2.4. Thing Model Group

A Thing Model Group contains Thing Models related in an application-defined
way, for example all TMs published by one vendor or for one product family.
This specification places no restriction on which Thing Models a Group
contains.

## 3. WoT Registry Model

The authoritative xRegistry extension models for the WoT Registry are
[model.json](model.json) for SemVer and
[model-incremental.json](model-incremental.json) for Incremental.
Each Group type and Resource type declares `modelversion` as `0.1` while
this specification is a working draft. It identifies the WoT model version
independently of the Core specification version in a Registry's `specversion`.

This abbreviated example shows SemVer HTTP API-view metadata, including
the [default Version attributes][Core Resource entity] on each Resource.
It omits some Core attributes, including `shortself`, and uses ellipses
for nested content. For document view, see [Section 1.4](#14-document-store).
An Incremental Registry uses the same collections and additionally exposes
the OPTIONAL Version attribute
[`compatibilityline`](#552-compatibility-line).

```yaml
{
  "specversion": "<STRING>",                       # xRegistry core attributes
  "wotversionprofile": "semver",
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

  "thingdescriptiongroups": {                      # ThingDescriptionGroups collection
    "KEY": {                                       # thingdescriptiongroupid
      "thingdescriptiongroupid": "<STRING>",                  # xRegistry core attributes
      "self": "<URL>",
      "xid": "<XID>",
      "epoch": <UINTEGER>,
      "name": "<STRING>", ?
      "description": "<STRING>", ?
      "documentation": "<URL>", ?
      "labels": { "<STRING>": "<STRING>" * }, ?
      "createdat": "<TIMESTAMP>",
      "modifiedat": "<TIMESTAMP>",
      "deprecated": { ... }, ?

      "thingdescriptions": {                       # ThingDescriptions collection
        "KEY": {                                   # thingdescriptionid
          "thingdescriptionid": "<STRING>",                   # xRegistry core attributes
          "versionid": "<STRING>",
          "self": "<URL>",
          "xid": "<XID>",

          #  Start of default Version's attributes
          "epoch": <UINTEGER>,
          "isdefault": true,
          "name": "<STRING>", ?
          "description": "<STRING>", ?
          "documentation": "<URL>", ?
          "labels": { "<STRING>": "<STRING>" * }, ?
          "createdat": "<TIMESTAMP>",
          "modifiedat": "<TIMESTAMP>",
          "ancestorid": "<STRING>",
          "versionorigin": "<STRING>",              # authored or generated; server-set
          "contenttype": "<STRING>", ?             # local response default: application/td+json
          "format": "<STRING>",                    # MUST be "JSON-LD/1.1"
          "wotid": "<STRING>",                     # Producer supplies it; equals TD id when present
          "derivedfrom": [ "<STRING>" * ], ?       # advisory index of referenced TM wotids
          "manufacturer": "<STRING>", ?           # name from the TD
          "modelname": "<STRING>", ?              # textual model from the TD
          "discovery": {                           # discovery provenance
            "url": "<URL>",
            "observedat": "<TIMESTAMP>",
            "observerid": "<STRING>", ?
            "sourcekey": "<STRING>" ?
          }, ?
          "license": "<STRING>", ?                 # provenance metadata
          "publisher": "<STRING>", ?
          "standardsbody": "<STRING>", ?
          "canonicalurl": "<URL>", ?
          "maturity": "<STRING>", ?
          "formatvalidated": <BOOLEAN>, ?
          "formatvalidatedreason": "<STRING>", ?
          "compatibilityvalidated": <BOOLEAN>, ?
          "compatibilityvalidatedreason": "<STRING>", ?

          "thingdescriptionurl": "<URL>", ?
          "thingdescription": <ANY>, ?                        # the WoT-TD JSON-LD document
          "thingdescriptionbase64": "<STRING>", ?
          "documenturl": "<URL>",
          #  End of default Version's attributes

          "metaurl": "<URL>",
          "meta": { ... }, ?

          "versions": { ... }, ?
          "versionsurl": "<URL>",
          "versionscount": <UINTEGER>
        } *
      }, ?
      "thingdescriptionsurl": "<URL>",
      "thingdescriptionscount": <UINTEGER>
    } *
  }, ?
  "thingdescriptiongroupsurl": "<URL>",
  "thingdescriptiongroupscount": <UINTEGER>,

  "thingmodelgroups": {                            # ThingModelGroups collection
    "KEY": {                                       # thingmodelgroupid
      "thingmodelgroupid": "<STRING>",                        # xRegistry core attributes
      "self": "<URL>",
      "xid": "<XID>",
      "epoch": <UINTEGER>,
      "name": "<STRING>", ?
      "description": "<STRING>", ?
      "documentation": "<URL>", ?
      "labels": { "<STRING>": "<STRING>" * }, ?
      "createdat": "<TIMESTAMP>",
      "modifiedat": "<TIMESTAMP>",
      "deprecated": { ... }, ?

      "thingmodels": {                             # ThingModels collection
        "KEY": {                                   # thingmodelid
          "thingmodelid": "<STRING>",                         # xRegistry core attributes
          "versionid": "<STRING>",
          "self": "<URL>",
          "xid": "<XID>",

          #  Start of default Version's attributes
          "epoch": <UINTEGER>,
          "isdefault": true,
          "name": "<STRING>", ?
          "description": "<STRING>", ?
          "documentation": "<URL>", ?
          "labels": { "<STRING>": "<STRING>" * }, ?
          "createdat": "<TIMESTAMP>",
          "modifiedat": "<TIMESTAMP>",
          "ancestorid": "<STRING>",
          "versionorigin": "<STRING>",              # authored or generated; server-set
          "contenttype": "<STRING>", ?             # local response default: application/tm+json
          "format": "<STRING>",                    # MUST be "JSON-LD/1.1"
          "wotid": "<STRING>",                     # Producer supplies it; equals TM id when present
          "derivedfrom": [ "<STRING>" * ], ?       # advisory index of referenced TM wotids
          "license": "<STRING>", ?                 # provenance metadata
          "publisher": "<STRING>", ?
          "standardsbody": "<STRING>", ?
          "canonicalurl": "<URL>", ?
          "maturity": "<STRING>", ?
          "formatvalidated": <BOOLEAN>, ?
          "formatvalidatedreason": "<STRING>", ?
          "compatibilityvalidated": <BOOLEAN>, ?
          "compatibilityvalidatedreason": "<STRING>", ?

          "thingmodelurl": "<URL>", ?
          "thingmodel": <ANY>, ?                              # the WoT-TM JSON-LD document
          "thingmodelbase64": "<STRING>", ?
          "documenturl": "<URL>",
          #  End of default Version's attributes

          "metaurl": "<URL>",
          "meta": { ... }, ?

          "versions": { ... }, ?
          "versionsurl": "<URL>",
          "versionscount": <UINTEGER>
        } *
      }, ?
      "thingmodelsurl": "<URL>",
      "thingmodelscount": <UINTEGER>
    } *
  }, ?
  "thingmodelgroupsurl": "<URL>",
  "thingmodelgroupscount": <UINTEGER>
}
```

## 4. WoT Registry

The WoT Registry organizes Thing Descriptions, Thing Models, and their Versions.
It stores both their metadata and their documents.

Implementations of this specification MAY include additional extension
attributes, including the `*` attribute of type `any`.

Groups, Resources, and Versions inherit their Core attributes from the
[xRegistry specification][xRegistry Core].

### 4.1. Thing Description Groups

A Thing Description Group collects Thing Descriptions related in an
application-defined way, without restricting the contained Thing Descriptions.
Its Group Type (`<GROUP>`) name is `thingdescriptiongroup` (singular), and
its collection name is `thingdescriptiongroups`. It has no specific extension
attributes.

Every `thingdescription` Resource MUST reside inside a Thing Description
Group.

This example shows one Thing Description Group with 12 Resources. The
Group's `thingdescriptions` collection is not inlined:

```yaml
{
  # xRegistry top-level attributes excluded for brevity

  "thingdescriptiongroups": {
    "fabrikam.factory-floor-01": {
      "thingdescriptiongroupid": "fabrikam.factory-floor-01",
      # other xRegistry Group-level attributes excluded for brevity

      "thingdescriptionsurl": "https://example.com/thingdescriptiongroups/fabrikam.factory-floor-01/thingdescriptions",
      "thingdescriptionscount": 12
    }
  },
  "thingdescriptiongroupsurl": "https://example.com/thingdescriptiongroups",
  "thingdescriptiongroupscount": 1
}
```

### 4.2. Thing Description Resources

A Thing Description Resource contains one or more Versions, each holding a
complete WoT-TD 1.1 JSON-LD document. Inside Thing Description Groups, its
Resource Type (`<RESOURCE>`) name is `thingdescription` and its collection
name is `thingdescriptions`.

The Version-level `versionorigin` attribute is REQUIRED, read-only, and uses
the strict enumeration `authored` or `generated`. In the SemVer profile,
the Registry assigns `versionid` from the TD's `version.instance` when
valid. [Section 1.3](#13-versioning) distinguishes generated IDs from
rejected values. For Incremental assignment, see
[Section 5.5](#55-incremental-profile). Both profiles follow
[Section 5.2](#52-preserving-customer-documents) for document preservation.

The `format` attribute of a `thingdescription` Resource Version MUST be
`"JSON-LD/1.1"`. [model.json](model.json) declares a
[`strict` enumeration][Core strict enum]. The Registry rejects any other
value with `invalid_attribute`.

The Version's [`contenttype`][Core contenttype] is OPTIONAL. When present,
it MUST be [`application/td+json`][WoT-TD media] or another media type
explicitly registered by the deployment for WoT documents. The Registry
uses that media type when serving the stored bytes. If the Version does
not have `contenttype`, the Registry MUST serve local TD bytes as
`application/td+json`. The Registry MUST NOT populate Version metadata
from this default. [Core's HTTP rules][Core HTTP contenttype] govern
updates, including removal of `contenttype` when a client omits the
`Content-Type` header on an update with metadata in HTTP headers.

The Registry MUST NOT serve a stored document under a media type that
would interpret it as active content, such as `text/html`, `image/svg+xml`,
or `application/xhtml+xml`.
The Registry MUST either reject such a write or serve the document under
a permitted media type. [Section 1.4](#14-document-store) distinguishes
serving stored bytes from redirecting to an external document.

WoT tooling dereferences a Version's document URL directly. When serving
a document it did not author over HTTP, a Registry SHOULD return
`X-Content-Type-Options: nosniff` or serve that document from an HTTP origin
separate from any Registry user interface. See [Section 7](#7-security).

The Version's `wotid` attribute is REQUIRED and holds the WoT identifier
supplied under [Section 5.1](#51-wot-identifiers-and-registry-ids). It is
distinct from the Resource's `thingdescriptionid`. The OPTIONAL
Version attribute `derivedfrom` can index the `wotid` of the Thing Model
identified by the TD's `type` link. The link is authoritative, as
[Section 5.2](#52-preserving-customer-documents) describes.

All Versions of a Thing Description Resource MUST adhere to that Resource's
[`meta.compatibility`][Core compatibility] policy, if specified.

If the request does not name a Version, the Registry MUST serve the
[Core default Version][Core defaults]. A deployment MAY use the Resource's
[`meta.defaultversionsticky`][Core defaultversionsticky] setting to pin the
default to a Version other than the newest.

A Registry MAY expose the following read-only string attributes on a
Thing Description Version. Both are OPTIONAL and describe the stored TD:

| Attribute | Source on the TD's root Thing |
| --- | --- |
| `manufacturer` | One inline Organization under [`https://schema.org/manufacturer`][Schema.org manufacturer], with one plain string value for `https://schema.org/name`. |
| `modelname` | One plain string value for [`https://schema.org/model`][Schema.org model]. |

The Registry matches the expanded terms under the applicable JSON-LD
context. The manufacturer object MUST explicitly have the type
`https://schema.org/Organization`. A Registry that exposes these attributes
MUST copy each decoded string from that Version without normalization.
It MUST omit the corresponding attribute if the source is missing, empty
or ambiguous, is an identifier or object instead of a string, or needs a
language choice. It MUST NOT dereference an Organization or model identifier,
read an affordance, or infer a value from a publisher, title or Thing Model.
If the Registry needs to fetch the context to interpret it, the Registry
MUST omit the affected attributes rather than fetch the context for indexing.
If a permitted write replaces the Version's document, the Registry MUST
recompute or omit these attributes. Extraction does not change the TD.

These attributes use Core [filter comparisons][Core filters]. For example,
`GET /thingdescriptiongroups/shop/thingdescriptions/pump/versions?filter=manufacturer=Fabrikam`
filters the Version collection. On a Resource collection, the same filter
inspects the exposed default Version, not all historical Versions.

### 4.3. Thing Model Groups

A Thing Model Group is a collection of Thing Models related in some
application-defined way, typically by vendor or product family. Its Group Type
name is `thingmodelgroup` (singular), and its collection name is
`thingmodelgroups`. It has no specific extension attributes.

Every `thingmodel` Resource MUST reside inside a Thing Model Group.

### 4.4. Thing Model Resources

Each `thingmodel` Resource groups one or more Versions, each holding a
concrete WoT-TM 1.1 JSON-LD document. Within Thing Model Groups, its Resource
Type name is `thingmodel` and its collection name is `thingmodels`.

The `format` attribute of a `thingmodel` Resource Version MUST be
`"JSON-LD/1.1"`. The same strict enumeration and error as in
[Section 4.2](#42-thing-description-resources) apply.

The Version's `contenttype` is OPTIONAL. When present, it MUST be
[`application/tm+json`][WoT-TM media] or another media type explicitly
registered by the deployment for WoT documents. The Registry uses that
media type when serving the stored bytes. If the Version does not have
`contenttype`, the Registry MUST serve local TM bytes as `application/tm+json`
without populating Version metadata. The HTTP update and active content
rules in [Section 4.2](#42-thing-description-resources) apply with the TM
media type.

For SemVer, [Section 1.3](#13-versioning) defines Version assignment,
lineage and compatibility. For Incremental Versions,
[Section 5.5](#55-incremental-profile) applies. In both profiles, the
Version's `versionorigin` is a REQUIRED read-only string with the strict
enumeration `authored` or `generated`. Only the SemVer model declares a
default of `backward` for the Resource's `meta.compatibility`. It sets
`required` to `true` under [Core's default rules][Core model default].

The `wotid` attribute is REQUIRED on a `thingmodel` Version and holds the
WoT identifier supplied under
[Section 5.1](#51-wot-identifiers-and-registry-ids). It is distinct from
the Resource's `thingmodelid`. A TM can
[extend or import][WoT-TM import] other TMs through `tm:extends` or `tm:ref`
and [compose][WoT-TM composition] them through `tm:submodel`. The Producer
SHOULD list those target TMs' `wotid` values in the Version's `derivedfrom`.

### 4.5. Formats

Both Thing Descriptions and Thing Models are serialized as JSON-LD 1.1
documents, so both use the [Core `format`][Core format] identifier
`JSON-LD/1.1`. The Resource type (`thingdescription` versus `thingmodel`) and
the default response media types distinguish the two document classes;
`format` does not.

#### 4.5.1. WoT Thing Description

- Format identifier: `JSON-LD/1.1`
- Local response media type if `contenttype` is absent:
  [`application/td+json`][WoT-TD media], under
  [Section 4.2](#42-thing-description-resources).
- Document: a JSON-LD 1.1 document conformant with
  [W3C WoT Thing Description 1.1][WoT-TD-1.1].
- The document's [`@context`][WoT-TD root] MUST include
  `https://www.w3.org/2022/wot/td/v1.1`.
- In this profile, a URI-reference pointing to a TD MAY use a
  [JSON Pointer fragment][JSON Pointer fragment] to deep-link
  into a particular property, action, or event affordance, for example,
  `…/thingdescriptions/lamp-42#/properties/status`.

#### 4.5.2. WoT Thing Model

- Format identifier: `JSON-LD/1.1`
- Local response media type if `contenttype` is absent:
  [`application/tm+json`][WoT-TM media], under
  [Section 4.4](#44-thing-model-resources).
- Document: a JSON-LD 1.1 document conformant with
  [W3C WoT Thing Model 1.1][WoT-TM-1.1].
- Under [Thing Model Declaration][WoT-TM declaration], `@context` MUST include
  `https://www.w3.org/2022/wot/td/v1.1` and the document's top-level
  `@type` MUST include `tm:ThingModel`.
- The [TM media type registration][WoT-TM media] specifies JSON Pointer
  fragments. [Section 5.4.2](#542-resolver-algorithm) describes how a
  resolver checks the pointer in a W3C `tm:ref`.

### 4.6. Provenance and Selection Metadata

Tools and autonomous agents need explicit metadata to choose among documents
describing similar Things rather than inferring their provenance from titles
or naming conventions. Each Version of a `thingdescription` or `thingmodel`
Resource can carry the following OPTIONAL attributes:

| Attribute | Type | Meaning |
|---|---|---|
| `license` | string | The license the document is offered under, as an [SPDX][SPDX] license expression or a URL |
| `publisher` | string | The organization that published the document |
| `standardsbody` | string | The standards organization that defines or endorses the document, where one does |
| `canonicalurl` | url | The canonical upstream location of the document, where it is also published outside this Registry |
| `maturity` | string | One of `Standard`, `Vendor`, `Community`, or `Experimental` |

A Consumer choosing between candidate Thing Models SHOULD prefer, in order:

1. `maturity` of `Standard` accompanied by a `standardsbody`.
2. `maturity` of `Vendor`, or `maturity` of `Standard` if the Version does
   not specify `standardsbody`.
   The two rank equally: marking a document `Standard` does not make it an
   interoperable standard.
3. `maturity` of `Community`.
4. `maturity` of `Experimental`.
5. A Version that does not specify `maturity`.

If the choice remains open, the Consumer SHOULD prefer the document whose
`canonicalurl` it already trusts. [model.json](model.json) declares the
`maturity` enumeration as [`strict`][Core strict enum], so the Registry rejects
other values with `invalid_attribute`. A Consumer that encounters an
unrecognized value, for example from a federated Registry, MUST NOT rank
it above `Experimental`. This specification defines no precedence for it.

These attributes are advisory and unverified assertions by the Version's
writer about the document's origin and maturity. This specification defines
no mechanism for a Registry to validate a `publisher` or `standardsbody`
claim. A Consumer MUST NOT assume the Registry has validated either claim.

A Consumer MUST NOT treat these attributes as authenticated provenance. The
preference order only breaks ties among documents the Consumer already trusts,
whether by Group, writer identity, or an out-of-band signature. The Consumer
MUST NOT use the order to establish trust in a document from an untrusted
writer.

One `wotid` MAY legitimately match several Resources written by different
parties ([Section 5.3](#53-lookup)), so a Consumer can face this choice.
See also [Section 7](#7-security).

These attributes do not determine WoT identity. A Registry MUST NOT infer
that two documents share a WoT identity because their provenance attributes
agree, or that their WoT identities differ because those attributes differ.
`wotid` identifies the Thing or model, not an exact Version's bytes or
a unique Resource across Groups.

A Version MAY carry these attributes alongside the document they describe.
The xRegistry Core rules for writing and updating Version attributes apply.

### 4.7. Discovery Provenance

A Registry MAY expose `discovery`, a read-only object on a Thing Description
Version. It records an observation of the stored TD bytes, not the identity
of the document's publisher or a claim about who owns the Thing.

| Member | Type | Presence | Meaning |
| --- | --- | --- | --- |
| `url` | URL | REQUIRED | The absolute HTTP(S) URL from which the observer obtained these TD bytes, after any permitted redirects. It has no user information or fragment. |
| `observedat` | Timestamp | REQUIRED | When the observer obtained the bytes, using the Core timestamp type. |
| `observerid` | String | OPTIONAL | A nonempty deployment-assigned identifier for the observing service or system, not a person's identity. |
| `sourcekey` | String | OPTIONAL | A nonempty opaque key the observer assigns to the discovered source. The key stays the same across observations of that source by that observer. |

The Registry MUST omit the object if either REQUIRED value is unknown or
not authorized for disclosure to the reader, or if the URL discloses
credentials. It MUST omit either OPTIONAL value when unknown or not
authorized for disclosure, and MUST omit `sourcekey` unless it also
exposes `observerid`. The same restrictions apply to collection views
and filters. A Consumer compares `discovery.sourcekey` only within the
assigning deployment and the observer identified by `discovery.observerid`.
Equal values across deployments do not identify the same observer or
source. Neither field identifies the Thing or its Registry Version.

The observation does not make the URL an exact Version address or a
retrieval instruction. It does not grant read or write access. If the
stored bytes are replaced, the Registry MUST remove the observation unless
it has an observation of the replacement bytes.

**Example (informative).** A discovery service reads a TD from an authorized
[WoT Discovery][WoT-Discovery] service and stores it in an intake Group with
the observed URL and time, the discovery service's `observerid`, and the
`sourcekey` that service assigned. A curator in the same deployment reviews
that Version and uses an authorized publishing process to copy the
Version's bytes and the observation fields
that the curated audience is authorized to see. The copy keeps the
original observer and key when both can be disclosed, not the curator's
identity. The copied TD has the same `id`, and the new Version has the same
`wotid` but its own Registry path and Version identity. If the intake
Version came from a federated Registry, the curator can also preserve the
exact source identity and byte digest using the
[Publication document association](../../publication/spec.md#registry-json-and-document-associations).
The curated Group applies its own access policy. Later discoveries do not
automatically change a curated Version or its Resource's default Version.

## 5. Identity and Resolution

### 5.1. WoT Identifiers and Registry Ids

xRegistry Resource IDs (`thingdescriptionid` and `thingmodelid`) follow
[Core's ID rules][Core id constraints] and are components of the
Registry-scoped [`xid`][Core XID]. A WoT identifier is a URI, such as
`urn:fabrikam:lamp:42` or `https://fabrikam.example/things/lamp-42`. It comes
from the TD or TM's `id` when present. Otherwise, the Producer supplies
`wotid` at write time as described below.

These identifiers serve a similar purpose but follow different grammars.
`https://fabrikam.example/things/lamp-42` is not a valid entity id or `xid`
component. The Resource's `xid` is separate from the WoT identifier. Where
an authored identifier satisfies the id grammar, a client MAY use it as
the Resource id. A Registry cannot rely on that choice.

The Resource's ID follows [Core's `<SINGULAR>id` rules][Core id constraints]
and the applicable creation operation. For example, the HTTP binding uses
the [collection map key][Core HTTP write collection] or the ID in the
[individual Resource path][Core HTTP write Resource].
This draft does not derive `thingdescriptionid` or `thingmodelid` from
`wotid`. Later resolution does not depend on how the ID was assigned.
A Consumer holding a WoT identifier uses the `wotid` lookup in
[Section 5.3](#53-lookup), not a reconstructed Resource path.

A deployment MAY derive its Resource ids from `wotid` values by a convention
of its own. The [OpenUSD Artifact Registry][OpenUSD Draft] working draft
defines one such construction. No convention is mandated by this
specification, and a Consumer MUST NOT assume that an id it did not assign
was produced by one.

A `wotid` MUST NOT encode a compatible revision of the document it names. In
the SemVer profile a Thing Model's major version MUST be included in that
stable identity, for example `urn:fabrikam:lamp:v1` or
`https://fabrikam.example/tm/lamp/v1`. Minor and patch revisions are carried by
`versionid` and `version.model`, not appended to the identifier. No particular
spelling of the major-version token is mandated.

When a document is revised compatibly, the Registry creates a new Version
under the same Resource. The Resource ID and the `wotid` in Version
metadata MUST remain unchanged. A SemVer Thing Model breaking revision
uses a distinct major-version `wotid` as specified in
[Section 5.1.1](#511-breaking-changes-and-successor-identifiers).
A major Thing Description revision preserves the `wotid` in Version
metadata and the TD's authored `id`, if present. A new TD identifier
names a different concrete Thing.

The Producer MUST supply the Version's `wotid` on creation. If the
document contains `id`, the Producer MUST set `wotid` to that member's
decoded string without normalization. Otherwise the Producer supplies
the stable WoT identifier as `wotid`. The Registry MUST reject creation
without a supplied `wotid`, even when the document contains `id`. This
input requirement is specific to WoT. Under the Core Model's
`attributes.<STRING>.required` rule the Registry reports
[`invalid_attribute`][Core invalid attribute] if the resulting Version
does not have a non-null `wotid`.

A Registry that parses the resulting document MUST reject the write if
that document contains `id` and its decoded value differs from the
resulting Version's `wotid`. The Registry MUST NOT rewrite either value
to resolve a disagreement. See
[Section 5.2](#52-preserving-customer-documents).

#### 5.1.1. Breaking Changes and Successor Identifiers

This subsection applies to SemVer. Incremental compatibility boundaries
follow [Section 5.5.2](#552-compatibility-line).

A Producer publishing a breaking Thing Model change MUST use a new
major-version `wotid` and a distinct Resource. The predecessor's `wotid`
MUST NOT be modified. A major Thing Description revision remains a Version
of the same concrete Thing under the same `wotid` and Resource. If the
document carries an `id`, it matches that `wotid`. A different `wotid`
identifies a different concrete Thing, not a breaking revision of the
existing one.

The Producer publishing the breaking Thing Model successor MUST mark the
predecessor Resource as [deprecated][xRegistry deprecated] and MUST set
the predecessor's `meta.deprecated.alternative` to the successor Resource's
URL. The Registry MUST keep the predecessor Resource's Versions retrievable.
The resolver MUST NOT redirect a reference to the successor on the basis
of deprecation alone. A Consumer MAY inspect the successor and explicitly
choose to adopt its different identity.

In this example the `v1` Resource points to its successor, but references
to the `v1` identity continue to select Versions of the predecessor:

| | Predecessor | Successor |
|---|---|---|
| `wotid` | `urn:fabrikam:lamp:v1` | `urn:fabrikam:lamp:v2` |
| `thingmodelid` | `urn.fabrikam.lamp.v1` | `urn.fabrikam.lamp.v2` |
| Versions | `1.0.0`, `1.1.0`, `1.1.1` | `2.0.0` |
| `meta.deprecated` | `alternative` names the successor URL | absent |

### 5.2. Preserving Customer Documents

By default, Registries store Thing Models and Thing Descriptions as authored.
A vendor, standards body, or toolchain can supply a document, and artifacts
outside the Registry can already reference it.

- The Registry MUST store the supplied document byte-for-byte unless the
  client explicitly requests a transformation. If the Registry applies a
  requested transformation, it stores the resulting bytes in the Version.
  The prohibition on rewriting identifiers below applies in either case.
- The Registry MUST NOT rewrite the document's `id` member, its `links[].href`
  values, its `tm:extends` or `tm:ref` targets, or any other identifier
  internal to the document, into Registry-specific identifiers.
- When the Registry serves the Version's stored document, it MUST return
  the exact stored bytes. An [external redirect](#14-document-store) does
  not serve those bytes. Re-serializing on retrieval —
  reordering members, re-indenting, or normalizing its JSON-LD — is not
  permitted.

Rewriting is incompatible with these documents for three reasons:

- Rewriting a standards body's TM `id` would break references from
  artifacts outside the Registry.
- Rewriting the `href` of a TD's `type` link could change which TM it
  identifies.
- Rewriting the same document's `id` differently in two Registries would
  give the Thing or model two identities.

The Registry identifies the Resource through its `thingdescriptionid` or
`thingmodelid` and the resulting `xid`. An exact Version address identifies
a particular document revision. The Version's metadata carries its WoT
identity in `wotid`, which preserves the authored `id` when present, and
can index WoT references in `derivedfrom`. Keeping the identifier spaces
separate lets the document round-trip unchanged.

The Producer can index the target TMs' `wotid` values in the referring
Version's `derivedfrom` attribute. A TD identifies its TM with a `type`
link. A TM can extend, import or compose other TMs through `tm:extends`,
`tm:ref` or `tm:submodel`. A Consumer identifies the target TM under the
applicable reference rules before comparing the target's `wotid` with
the index. Neither the target's `xid` nor a relative reference is a
substitute for that value.

The Registry MAY verify the index against the stored document's references
to TMs. If the Registry checks the index and finds a disagreement, it
SHOULD reject the write. The document is authoritative even if the
Registry does not check the index.

When making a trust, allow-list, or compliance decision about a document's
lineage, a Consumer MUST derive that lineage from the document itself and
MUST NOT rely on `derivedfrom` alone.

### 5.3. Lookup

A Consumer can resolve a WoT identifier to a stored document in two ways. The
identifier typically comes from a `tm:extends` link, a `tm:ref`, another
`links[].href`, or a message attribute.

**By path.** If the Consumer knows the Resource's HTTP path, it can
request the document directly:

```
/thingmodelgroups/<thingmodelgroupid>/thingmodels/<thingmodelid>
```

**By `wotid`.** Otherwise, the Consumer queries the `wotid` attribute. This is
the usual case because WoT documents reference one another by authored
identifier rather than by Registry path:

```
GET /thingmodelgroups/Fabrikam.Lighting/thingmodels?filter=wotid=urn:fabrikam:lamp:v1
```

The Consumer uses [Core's filter comparisons][Core filters] to gather
candidates, then MUST compare decoded `wotid` strings exactly without URI
normalization. A case-only filter hit does not establish a match.

An implementation SHOULD avoid a full scan for each lookup, for example by
indexing `wotid` on `thingdescriptions` and `thingmodels`.

A `wotid` SHOULD be unique within a Group, so that a Group-scoped query for
one identifies a single Resource. Across Groups a `wotid` MAY repeat — the
same vendor TM legitimately appears in two tenants' Groups. A
Registry-wide query MAY therefore match more than one Resource. Naming a
Group narrows the query but does not guarantee a unique match.

The Registry MUST return every matching Resource for a Registry-wide
query. A Consumer can query the relevant Groups using Core
operations; the Group-scoped example does not define a root `thingmodels`
collection. [Section 4.6](#46-provenance-and-selection-metadata) governs
how a Consumer chooses among candidate TMs.

Version selection is separate from the *identifier*. The URL carries the
selection through the `versions` collection:

| Intent | Request |
|---|---|
| Default Version | `<resource-url>`, which serves its default Version |
| A specific Version | `<resource-url>/versions/<versionid>` |
| Enumerate Versions | `<resource-url>/versions` |

`<resource-url>` above is the Resource's HTTP document access path. A
Consumer with only the Resource's or exact Version's API-view
[`self`][xRegistry self] reads the metadata and follows the returned
[`documenturl`][xRegistry documenturl] for the document it describes.
For example, `<resource-url>/versions/2$details` requests metadata, and
`<resource-url>/versions/2` is the document access path for that Version.
The [Core HTTP views][Core HTTP views] rules govern both.

If a document request does not name a Version, the Registry MUST use the
[Core default][Core defaults], including when the Resource's
[`meta.defaultversionsticky`][Core defaultversionsticky] is `true`.

For WoT document reference resolution, a resolver MUST use
[Section 5.4](#54-versioned-reference-resolution), not lexical id order,
publication time or an assumption that the default satisfies the reference.

Callers SHOULD NOT fold the identifier and version into one opaque string.
When carrying both through a transport, such as message headers, a caller
SHOULD use separate values, for example a
`wotid` header and a `versionid` header, rather than a single compound token
like `urn:fabrikam:lamp@3` that every recipient has to take apart. The
identifier stays a WoT identifier, and the version stays a `versionid` the
recipient can put straight into a URL.

#### 5.3.1. CloudEvents WoT Source Resolution

CloudEvents for a TD in this Registry MUST follow the proposed
[CloudEvents WoT profile][CE WoT profile]. Its
[description selection rules][CE WoT selection] require
`describedby` to identify a Descriptor document under the
[Descriptor Reference extension][CE Descriptor reference]. The event
stream rules can select a name in the Descriptor's `thingdescription`
map. If they do not, the map MUST contain exactly one entry. Names match
exactly. The selected entry MUST supply an absolute, fragment-free
HTTP(S) `url` for the resolved TD document. `source` and `subject`
retain their CloudEvents Core meanings; neither a `wotid` nor a
`wotversion` source query selects the TD or provides a fallback.

For a TD in this Registry, the Descriptor Publisher SHOULD use the document
URL of an explicit Thing Description Version as the entry's `url`. A Resource
URL returns the current Core default Version, including a sticky default, and
therefore does not identify a stable view.

The document bytes of the referenced Version MUST be the resolved TD view.
Producing or publishing the view MUST NOT overwrite or rewrite stored authored
source bytes ([Section 5.2](#52-preserving-customer-documents)). When the
resolved view differs from the authored source, the Producer MUST publish the
resolved bytes as a publication Version with its own exact document address.
It MUST retain the authored source bytes separately. The Descriptor Publisher
MUST NOT reference an authored source Version whose bytes do not represent
the resolved view.

The Producer MUST use a separate Thing Description Resource sequence for
generated resolved views, distinct from the authored source sequence.
When the resolved view or its source closure changes, the Producer MUST
publish a new Version containing a generated TD with a fresh
`version.instance` valid for the publication sequence's profile.
The Registry assigns the new publication Version's
`versionid` from that value under the
[SemVer](#13-versioning) or [Incremental](#55-incremental-profile) rules.
The Producer leaves the stored authored TD and its `version.instance`
unchanged. The Descriptor Publisher MUST publish a new Descriptor Version
that points to the exact new resolved TD Version. Bytes at previously
published Version URLs remain unchanged.

If the selected Descriptor entry omits
[`affordanceselector`][CE WoT selector], the Consumer selects the whole
Thing. A supplied selector is a plain JSON Pointer of the form
`/properties/<name>`, `/actions/<name>`, or `/events/<name>`. It selects
an existing affordance in the resolved TD, not in Registry metadata or the
authored source.

The Consumer MUST report failure if the Descriptor or TD is missing,
invalid, ambiguous or unavailable. It MUST also report failure if a
supplied selector is invalid, ambiguous or unavailable, or its target does
not exist. In either case the Consumer MUST NOT substitute another
description.

A Consumer MAY retrieve the exact published resolved TD. It MAY instead
reconstruct the same logical view when the verified pinned closure and a
supported profile establish that result. A reconstructed view uses the
published Version's `versionid` for `version.instance`, not the source
TD's version. If the Consumer cannot establish the same view, it MUST
obtain the exact published resolved TD or report failure. It MUST NOT
substitute live dependencies, another Version, or a pointer into an
unresolved source document. The
[closure coverage claim](#544-publication-closure) does not by itself
establish that reconstruction is possible.

The [Publication byte checks](../../publication/spec.md#byte-descriptors)
apply to captured document bytes and both WoT closure artifacts.

The CloudEvents [`type`][CE WoT type] identifies the payload contract, not
the Registry Resource or TD Version. The contract revision is independent
of `version.instance`, `version.model`, `versionid`, and the Descriptor
Version.

**Example (informative).** A site keeps the pump's authored TD at
`version.instance: "2.0.0"`. It publishes the resolved view in a separate
Resource sequence for an authorized audience. A changed dependency leads
the site to generate a TD with `version.instance: "2.1.0"` in that
sequence. The event's `describedby` selects the new Descriptor Version.
The selected Descriptor Version's `thingdescription` entry uses this
document URL:

```text
https://site.example/thingdescriptiongroups/shared/thingdescriptions/pump/versions/2.1.0
```

A Consumer can read the document directly from the site or use the
[HTTP Federation binding](../../bindings/http-federation.md#metadata-documents-and-versions)
to read that exact Version from the same authorized source. Both paths
return the same published bytes and identify the same supplying Registry,
Resource and Version. The TD keeps its `id`, and the Version metadata keeps
its `wotid`. The Descriptor, TD and exposed Registry metadata omit private
source names. A Core [`xref`][xRegistry xref] is a same-Registry Resource
alias; it does not bring a remote Version's bytes into the Consumer's Registry.

The [CloudEvents samples](samples/cloudevents.json) address an affordance and
the whole TD through Descriptors that reference an explicit Version.

#### 5.3.2. Retention of Descriptor-Linked Versions

A deployment MAY enable a retention policy for Descriptor-linked WoT
Versions outside Publication snapshots. This policy does not change the
[Publication retention rules](../../publication/spec.md#workflows-and-lifecycle)
for current channel heads or retained snapshots.

The deployment MUST declare which published Descriptor Versions it retains
under this policy and the scope of the WoT Versions it controls. For each
retained Descriptor Version, the policy protects the WoT document Versions
in that scope named by exact Version document URLs in the Descriptor
Version's entries. It also protects in-scope Thing Model Versions pinned
as direct or transitive dependencies of those documents. The publisher
that pins a dependency MUST record the pin outside the authored documents
and identify the supplying Registry, Resource and exact Version.
A Resource URL, including one with a sticky default, does not pin a Version.
The policy does not select unpinned dependencies or fetch remote documents.
A remote Version whose bytes the deployment does not control is outside
the policy, even if it is visible through Federation.

While any retained Descriptor Version protects a Version, the server
MUST NOT delete that Version or remove or replace its document bytes
through ordinary operations. The server MUST reject an entire ordinary
delete request that would remove a protected Version, including a request
that names its owning Resource or Group or deletes multiple entities at once.
See [Core's rules for deleting entities][Core delete].

Retention does not grant discovery or read access and does not prevent an
authorized emergency revocation. If a protected Version becomes
unavailable, the server reports the applicable exact-read failure
without substituting another Version. This policy
does not impose Registry-wide referential integrity or require reference
checks during ordinary storage. Enrollment, release, retention periods and
emergency revocation procedures are deployment policy; this section defines
no configuration or error format.

### 5.4. Versioned Reference Resolution

When a profile is needed, the resolver uses the target's trusted profile,
not the referring document's profile or the spelling of a version.
[Section 1.3](#13-versioning) defines
SemVer Version assignment; [Section 5.5](#55-incremental-profile) defines
Incremental assignment and compatibility-line claims.

The following four records are informative descriptions of the resolver's
inputs and outputs. They do not define new document or Registry fields:

- **Revision:** a TD or TM revision in an authorized Resource sequence, with
  its logical identity, stored `versionid`, authored version, profile,
  `versionorigin`, compatibility line when applicable, and byte digest.
  The authored version and the stored id can differ.
- **Requirement:** what one reference asks for: its operator, target and
  any fragment, effective minimum version (floor), and explicit line if
  applicable.
- **Request:** how the caller wants to resolve the target: live selection,
  raw exact replay, or snapshot composition. Source authorization,
  prerelease policy, replay pins, and publication selection are caller inputs,
  not part of the authored requirement.
- **Result:** the exact target and the evidence used to identify it. A
  snapshot binding identifies the captured occurrence; the manifest identifies
  the publication in which the binding was verified.

#### 5.4.1. Floors and Pins

The table gives the permitted requirements for each authored occurrence.
In snapshot composition, the scope column applies to captured URI
matches. A `wotid` match has Resource scope, not Version scope.
An author MAY supply a floor, but MUST NOT supply a version range. In the
Incremental column, the line selector is `uav:compatibilityLine` and the only
permitted floor term is `uav:minVersion`.

| Authored occurrence | Target kind | Allowed target scope in snapshot composition | SemVer requirement | Incremental requirement for live selection or snapshot composition |
|---|---|---|---|---|
| TM link with `rel: "tm:extends"` or `rel: "tm:submodel"`, or TM object containing an ordinary `tm:ref` | TM | Resource or exact Version | OPTIONAL `tm:minVersion` or `uav:minVersion`; no major cap. | Explicit line; OPTIONAL numeric floor. |
| TD link with `rel: "type"` | TM | Resource or exact Version | OPTIONAL `tm:minVersion` or `uav:minVersion`, combined with the TD's `version.model` as specified below; no major cap. | Explicit line; OPTIONAL numeric floor. `version.model` supplies no implicit floor. |
| `td:extends` or `td:subthing` link, or object containing an ordinary `td:ref` | TD | Resource or exact Version | OPTIONAL `td:minVersion` or `uav:minVersion`; the TD major cap applies only if there is a floor. | Explicit line; OPTIONAL numeric floor. |

When validating or composing a TD, the resolver MUST apply the
[`type` link limit in Section 6.1](#61-thing-description-to-thing-model)
before evaluating individual floors. The resolver reports `invalid-type-link`
for more than one `type` link, even when every link has an explicit floor.

Consumers MUST recognize floor and line members by expanded IRI under the
active [JSON-LD context][JSON-LD], including any term-scoped context.
This profile uses the following IRIs:

| Member | Expanded IRI |
| --- | --- |
| `tm:minVersion` | `https://www.w3.org/2019/wot/tm#minVersion` |
| `td:minVersion` | `https://www.w3.org/2019/wot/td#minVersion` |
| `uav:minVersion` | `http://opcfoundation.org/UA/WoT-Binding/minVersion` |
| `uav:compatibilityLine` | `http://opcfoundation.org/UA/WoT-Binding/compatibilityLine` |

The [TD 1.1 context][WoT-TD context] maps `tm` to the 2019 namespace,
whereas [WoT TD 1.1 Table 2][WoT-TM namespace] lists the 2022 TM
namespace. This profile uses the context's `https://www.w3.org/2019/wot/tm#ref`
for `tm:ref` and the 2019 IRIs above for the two proposed WoT floor terms.
Alternative prefixes for the same expanded IRIs are equivalent. Distinct
2022 IRIs are not aliases for these terms.

These terms do not add operators or change the allowed locations of links
and reference members. A root line describes the containing Incremental
revision under [Section 5.5.2](#552-compatibility-line). Dependencies do
not inherit that line. The root is not a reference and does not take an
explicit floor. Values inside opaque payloads such as `default` and
`examples` are not reference occurrences.

A floor MUST be a string and a line MUST be an absolute URI string.
`null` is not omission. For live selection and snapshot composition, the
resolver reports `invalid-floor` for a misplaced floor (including one at
the root), a term for the wrong target kind or profile, or multiple
explicit floor terms on one occurrence, even when their values agree.
It reports `invalid-version` for an invalid floor value and `invalid-line`
for an invalid or misplaced line. The resolver reports
`compatibility-required` if an Incremental reference omits its line.

- A SemVer floor MUST be a SemVer 2.0.0 string without build metadata
  and MUST NOT have the generated `0.0.0-N` form. Core's 128-character
  [id limit][Core id constraints] does not apply to floors. A line is
  not valid on a reference to a SemVer target.
- An Incremental floor MUST be a canonical positive decimal integer string
  (`[1-9][0-9]*`) in the target sequence. A generated integer is a normal
  candidate and MAY be used as a floor. An Incremental target has no
  implicit floor, major cap, or prerelease filter. A portable SemVer floor
  term is not valid for an Incremental target.

For SemVer, a Version MUST be at or above the effective floor if one is
present. A TD floor additionally requires the Version's major to equal the
floor's major, even for major zero. For example, a TD floor of `0.3.0`
admits `0.4.0` but excludes `1.0.0-rc.1` even if prereleases are allowed.
A TD reference with no floor can cross majors. A TM floor has no such cap:
a breaking TM major has a different `wotid`, not another candidate for the
same reference. Neither version field of a referring TD supplies a floor
for TD-to-TD references.

For one `type` link, the resolver determines the target profile before
interpreting the TD's `version.model`. With a SemVer target, it uses the greater
of the implicit `version.model` floor and any explicit floor by SemVer
precedence, or the only floor present. An Incremental type link requires
its own line and does not use `version.model` as a floor.

A Consumer MAY retain the resolution result outside the document and later
supply a replay pin. A raw replay request takes exactly one selector:

- A string satisfying [Core's `versionid` constraints][Core versionid],
  including the [ID grammar][Core id constraints] and the exclusion of
  `null` and `request` as ID strings. A selector need not be a valid
  version number under the target profile.
- A digest of the stored bytes, written as `sha256:` followed by 64
  lowercase hexadecimal digits.

Authored references MUST NOT carry Registry replay pins.

When the resolver derives an implicit floor for a SemVer-target link from
`version.model`, a present value MUST satisfy the SemVer floor rules above.
The resolver MUST report `invalid-version` for an invalid value. Core's
128-character ID limit does not apply to this floor.

<a id="553-reference-selection-and-replay"></a>

#### 5.4.2. Resolver Algorithm

For an external live or raw replay request, the caller MUST select an
authorized Registry and Group scope for [lookup by `wotid`](#53-lookup).
Live selection requires an independently established target `wotid` and
Resource scope. A document URL alone supports direct retrieval, not live
selection. The resolver MUST NOT discard an exact Version target to
perform a new selection.

The resolver MUST return `not-found` if it does not find a matching
Resource. It MUST report `ambiguous-resource` if several Resources match
and the caller has not selected one. The resolver MUST NOT process a pin
or derive requirements until it has identified one Resource. For raw
replay, it then MUST report `invalid-pin` unless the caller supplies
exactly one valid [selector](#541-floors-and-pins). For example, `abc`
is a valid Core selector. If the selected SemVer Resource does not contain
that Version, the resolver reports `not-found`, not `invalid-pin`.

A deprecated Resource remains eligible. The resolver MUST NOT substitute
the Resource's [`meta.deprecated.alternative`][xRegistry deprecated]. It
compares Versions only within the selected authoritative sequence. Live
candidates MUST be Versions of a conforming Resource of the expected kind.

| Request | How it selects a Version | What the resolver MUST check |
|---|---|---|
| Live selection | The resolver derives the requirement and uses the selected Resource's `meta.defaultversionid` when `meta.defaultversionsticky` is `true`. Otherwise it selects the highest eligible Version by SemVer precedence or Incremental numeric order. | It applies the target-kind and profile rules in [Section 5.4.1](#541-floors-and-pins). A sticky choice bypasses only SemVer prerelease filtering. The resolver reports `not-found` for a missing sticky Version and `unsatisfied` for an incompatible one. If the default is not sticky and no Version is eligible, it reports `unsatisfied`. It MUST NOT retry with another Resource or Version. |
| Raw exact replay | The resolver uses the caller's `versionid` or digest pin in the authorized Resource. Only if several Versions match the digest does it require a known profile to select the highest matching Version, irrespective of line. | It verifies identity, authority, bytes, and any retained expectations for replay. It does not derive or apply the authored floor or line, TD major cap, prerelease filter, or sticky default. It reports `not-found` for a missing named Version and `pin-mismatch` for a valid digest with no match. If the selected bytes fail verification, it reports the integrity failure (`integrity_error` for a [federated read](../../federation/spec.md#errors)). It MUST NOT try another match or retry as live selection. |
| Snapshot composition | The resolver opens the supplied channel once or verifies the exact snapshot and manifest. For an external occurrence it obtains the exact captured binding under [Section 5.4.4](#544-publication-closure) before testing acceptance. | It verifies the bound revision's identity, authority and bytes and checks the authored requirement and caller acceptance policy. It reports `unsatisfied` if the revision fails the floor, line, major cap, or applicable prerelease policy. It MUST NOT retry with a live target, another bound revision or digest match, or another snapshot. It rejects incomplete closure under Section 5.4.4. |

Ordinary Resource retrieval uses the [Core default][Core defaults].
The resolver uses the Resource's
[`meta.defaultversionsticky`][Core defaultversionsticky] for
live selection only. In manual mode the Core default need not be the highest
numeric Version. For live selection and snapshot composition, a SemVer
prerelease, including a generated id, is ineligible unless the caller sets
`allowPrerelease` or the effective floor is a prerelease. Only a sticky
default in live selection bypasses this filter. The filter does not weaken
the floor or TD major cap. An Incremental candidate MUST have an accepted claim
for the requested line and meet any numeric floor.

For `tm:ref` and `td:ref`, the resolver resolves the URI-reference
against the containing document's base URI under [RFC 3986][RFC3986].
In snapshot composition, the resolver uses the captured source base
as selected under [Section 5.4.4](#544-publication-closure), not the URI of
a local copy.
To identify a [same-document reference][RFC3986 same document], the
resolver MUST compare the resolved URI and the selected base URI as
exact strings, excluding fragments and without further normalization.
If the strings match, the resolver selects the containing revision
without a Resource lookup, pin, or substitution. For SemVer and a local
floor, the resolver uses that revision's authored `version.model` for
`tm:ref` or `version.instance` for `td:ref`. The resolver reports
`unsatisfied` if the authored value is missing and `invalid-version`
if the value is invalid.
The TD major cap still applies. For the Incremental profile, the resolver
uses the containing Version's trusted line and Version ID.

For composition, the resolver evaluates the original reference's fragment
after selecting the Version. [WoT TD 1.1 §9.3.2][WoT-TM import] requires
a W3C `tm:ref` to contain a URI part (possibly empty), `#`, and a JSON
Pointer. If that form is missing, the resolver MUST report
`invalid-fragment` without trying another Version. This requirement does
not apply to links or to the proposed `td:ref` operator.

For a JSON Pointer fragment on `tm:ref` or `td:ref`, the resolver applies
[RFC 6901's fragment representation][JSON Pointer fragment] and
[evaluation rules][JSON Pointer evaluation]. If a supplied fragment is
invalid or does not identify a target in the selected Version's document,
the resolver MUST report `invalid-fragment` without trying another Version.

For example, if the base is `https://example.com/models/%7E`,
`#/properties/speed` selects the containing revision. The reference
`https://example.com/models/~#/properties/speed` instead requires
external matching; the resolver does not percent-decode `%7E` for the
same-document comparison. If the selected document does not contain a
`speed` property, the resolver reports `invalid-fragment` even if another
Version has that property.

On success the resolver MUST return `(wotid, versionid, contentdigest, origin)`.
The tuple identifies a Version and its stored bytes within the selected
authoritative Resource sequence, not an affordance selected by a fragment.
Two Groups in the same Registry can supply identical tuples.
`contentdigest` is the SHA-256 digest of the exact stored bytes in the
replay digest format in [Section 5.4.1](#541-floors-and-pins). It is not a
manifest or closure digest. `origin` identifies the supplying Registry in
the resolver's verified source context. For a federated document read,
[Federation origin information](../../federation/spec.md#read-operations)
identifies the selected source context and the exact supplying Version
XID. It includes `registryuri` only when the source reports it and policy
permits disclosure. For a captured Version, the checked
[document association](../../publication/spec.md#registry-json-and-document-associations)
maps `viewVersion` to `originRegistry` and `originVersion`.
The `origin` result reports provenance without authorizing endpoint
access or identifying a document location. It is distinct from the
Version's `versionorigin` attribute.
This result definition does not prescribe a wire encoding for `origin`.

Raw replay does not validate the referring document. When the resolver
uses retrieved content for validation or composition, it MUST apply the
document and reference rules for that operation. A pin cannot make invalid
authored syntax valid. Core-only storage does not establish that a document's
references are valid.

For example, a TD with `version.model: "2.3.0"` has a type link to the TM
`urn:example:pump-model:v2`. With revisions `2.2.0`, `2.3.0`, and `2.4.0`
available and no sticky default, live selection chooses `2.4.0`. A raw
pin for `2.2.0` returns that revision. Composition with a snapshot that
binds `2.2.0` rejects it as `unsatisfied`; a snapshot that binds `2.3.0`
can satisfy the requirement without replacing it with `2.4.0`.

#### 5.4.3. Errors

| Error | Meaning |
|---|---|
| `not-found` | Resource, pinned Version, or sticky default is absent. |
| `ambiguous-resource` | More than one exact Resource match remains in the authorized scope and the caller did not select one. |
| `invalid-pin` | After Resource selection, raw replay does not supply exactly one selector satisfying [Section 5.4.1](#541-floors-and-pins). |
| `pin-mismatch` | No Version matches the caller's well-formed replay digest. |
| `unsatisfied` | No live candidate is eligible, or the selected, containing, or bound revision fails an applicable floor, line, major cap, or prerelease check. |
| `invalid-type-link` | A TD being validated or composed has more than one `type` link. |
| `invalid-fragment` | A W3C `tm:ref` lacks the `#` and JSON Pointer form specified in [Section 5.4.2](#542-resolver-algorithm), or a composition fragment is malformed or does not identify a target in the selected document. |
| `invalid-floor` | Competing floor terms appear on one occurrence, or a floor term is invalid for its location, target kind or profile. |
| `invalid-line` | A line is not a valid absolute URI string, is not valid at that location, or is supplied for SemVer. |
| `compatibility-required` | An Incremental reference checked by live selection or snapshot composition lacks an explicit line. |
| `unknown-profile` | Trusted metadata does not establish a recognized target profile for live selection, snapshot acceptance, or ranking multiple replay digest matches. |
| `version-mismatch` | A valid supplied publication `versionid` disagrees with the authored or generated assignment. |
| `invalid-version` | A floor, local authored version, or publication version violates the applicable version rules. |
| `version-exhausted` | No generated Version ID fits the Core ID length limit. |
| `inconsistent-publication` | Valid root and metadata lines disagree, a write would change the fixed line (including absence), or trusted publication data identifies conflicting bytes or fixed metadata for the same source revision. |
| `closure-incomplete` | Closure coverage is incomplete or invalid under [Section 5.4.4](#544-publication-closure). More specific domain, retrieval and integrity failures take precedence. |
| `composition-cycle` | Applying the composition operators needed for the request would recurse without termination. |

These names identify domain outcomes, not replacements for Core's protocol
error envelopes or its [`versionid`][Core versionid] constraints.

#### 5.4.4. Publication closure

The requirements below define WoT closure data and its reference mapping.
The xRegistry Publication working draft defines
[opening a channel](../../publication/spec.md#opening-a-channel),
[manifest and byte integrity](../../publication/spec.md#manifest-and-integrity),
and the
[domain-closure rules](../../publication/spec.md#domain-closure-and-compatibility).
The [publication design](../../publication/design/design.md#a-complete-wot-publication)
is informative. A domain-complete claim covers recognized, reachable
in-profile references from the entry documents. It does not show that the
Consumer can reconstruct a resolved TD.

For a domain-complete WoT publication, the Producer prepares the manifest
as the [Publication publisher](../../publication/spec.md#overview).
The Producer MUST include the closure document as a Version document.
The Producer MUST put the closure document's
[byte descriptor](../../publication/spec.md#byte-descriptors) in the
manifest's `extensions` object under
`http://opcfoundation.org/UA/WoT-Binding/publication-closure/1` and list
that URI in the manifest's `requiredExtensions` array. The closure
document's `format` is `wot-publication-closure/1`, as defined by the
[closure schema](schemas/publication-closure.schema.json). The extension
does not change the authored WoT documents or their reference semantics.

The Consumer MUST reject a domain-complete claim if either the closure
extension or the [document identity extension](#wot-document-identities)
lacks a byte descriptor in the manifest's `extensions` or is not listed
in the manifest's `requiredExtensions`. Before matching references, the
Consumer MUST verify the document identity artifact against its descriptor,
validate its shape and check that each target exists at its recorded scope
in the captured graph. Before accepting closure, the Consumer MUST also
verify the closure document against its descriptor and validate its shape.

The Producer MUST NOT claim domain-complete closure if coverage is
incomplete or invalid. The Consumer MUST reject such a claim and report
`closure-incomplete` unless a more specific failure applies. Coverage is
incomplete or invalid in any of these cases:

- An artifact needed for closure is missing or unsupported, or a marker
  or bound content is missing.
- A binding is missing, duplicated or inconsistent with its occurrence,
  operator, scope or Resource kind.
- An occurrence or target match is ambiguous, or a reference needs a
  base that is absent or invalid.

The Consumer MUST preserve specific domain failures and
[Publication read failures](../../publication/spec.md#byte-descriptors).
For example, a manifest digest mismatch prevents acceptance of closure;
on a [federated read](../../federation/spec.md#errors) the Consumer reports
`integrity_error`, not `closure-incomplete`.

The closure's `entries` array identifies the starting Version documents.
The Producer follows the domain closure rules above to check reference
occurrences reachable from those entries. Each `entries` item, binding
`source`, and binding `target` MUST be an exact Version XID in the
captured Registry view. A target MUST identify one associated Version
document, not a Resource XID, default-Version alias, WoT identifier or URL.
The closure document does not add a target-kind field or authorize a
substitute for the bound Version.

A Producer MUST derive the closure from the captured source document bytes,
not from the binding list. Each in-scope external reference occurrence in the
closure MUST have exactly one binding to its exact target Version. The binding's
`source`, `pointer`, `operator`, and `href` MUST identify that occurrence and
preserve its authored reference. A Consumer MUST verify those values against
the captured source bytes and MUST NOT resolve a missing binding against a
live Registry, select a default Version, or replace the target with a newer
Version.

The binding key MUST be `(source, pointer)`. Source identity follows
[Core's XID rules][Core XID]; pointer comparison MUST be case-sensitive.
`pointer` MUST be an RFC 6901 JSON Pointer into the original captured
JSON document, not a URI-fragment pointer or a pointer into expanded
or resolved JSON-LD.
For a `links` occurrence it MUST identify the link object. For an ordinary
`tm:ref` or `td:ref` it MUST identify the object containing that member.
[RFC 6901 syntax][JSON Pointer syntax] and
[evaluation][JSON Pointer evaluation] apply to the authored JSON, including
member names with an alternative JSON-LD prefix.

A Consumer MUST reject duplicate binding keys, including duplicates with the
same target, and MUST reject bindings to local, unreachable, or nonexistent
occurrences. Two different occurrences referring to the same target remain
distinct bindings. If one pointed-to object contains several in-scope
reference members, including aliases for the same expanded member, a
Consumer MUST reject it as an ambiguous occurrence.

For a link, the source reference is the link's `href`. For an ordinary
reference member, it is the value of `tm:ref` or `td:ref`, including a
member with an equivalent expanded IRI. The binding's `href` MUST equal
that decoded JSON string, including its fragment, without URI resolution
or percent decoding.

`operator` MUST use the canonical string in the following table. These
strings are closure labels, not terms expanded through a context on the
closure document:

| Source occurrence | Canonical `operator` |
| --- | --- |
| Link with `rel: "tm:extends"` | `tm:extends` |
| Link with `rel: "tm:submodel"` | `tm:submodel` |
| Ordinary member expanding to `https://www.w3.org/2019/wot/tm#ref` | `tm:ref` |
| Link with `rel: "td:extends"` | `td:extends` |
| Link with `rel: "td:subthing"` | `td:subthing` |
| Ordinary member expanding to `https://www.w3.org/2019/wot/td#ref` | `td:ref` |
| TD link with `rel: "type"` | `type` |

A Consumer MUST compare canonical operators as exact strings and MUST reject
unknown or mismatched operators. Member names MUST be interpreted under
their captured effective JSON-LD contexts; the literal prefix alone does not
establish a member's meaning. Link relations in the table are literal `rel`
values. A prefix declaration MUST NOT turn another relation string into one
of these values. In particular, `type` is a link relation, not `@type` or an
IRI formed by appending `type` to the TD namespace. These representation rules
do not change the composition semantics of the named operators.

For example, `/properties/a~1b~0c` identifies the object under the authored
property name `a/b~c`. If that object contains an ordinary reference spelled
`model:ref`, expanding to `https://www.w3.org/2019/wot/tm#ref`, its binding
records `operator: "tm:ref"` and retains the pointer's authored spelling.
Recording `model:ref` as the binding operator is invalid. Binding `/links/0`
twice is also invalid even if both records name the same Version. Omitting
`/links/1` because it references that same Version leaves closure incomplete.

Consumers MUST use captured contexts or a supported immutable context set.
They MUST NOT fetch live contexts when opening a publication.

The Producer and Consumer visit each reachable exact Version once while
processing every reference occurrence in that Version. A cycle can be
represented by finite bindings when evaluating it does not require
nonterminating expansion. This does not allow recursive TM extension
forbidden by [WoT TD 1.1 §9.3.2][WoT-TM import]. If composition
would recurse without termination, the Producer MUST NOT claim complete
closure, and the Consumer MUST report `composition-cycle`. The Consumer
MUST NOT use live content to break a cycle.

Before validating closure bindings, the Producer and Consumer MUST
establish each candidate's identity, Resource kind, and any `wotid` from
the captured Registry graph and model. When an occurrence needs a base
for resolution, the Producer and Consumer use the captured TD's embedded
`base` if present under [WoT TD 1.1 §5.3.1.1][WoT-TD base] and
[RFC 3986 §5.1.1][RFC3986 embedded base]. If the TD omits `base`, or the
source is a TM, they use `base` from the source Version's
[document association](../../publication/spec.md#registry-json-and-document-associations)
instead. They MUST reject a reference that needs an effective base if
that base is absent or invalid; an invalid embedded base does not permit
fallback to the association. The snapshot retrieval URI is not an
effective base. A base does not establish a target document URI.
The Producer and Consumer MUST NOT use the association's `originRegistry`
to match a reference target. [Section 5.4.5](#545-payload-schema-capture)
uses `originRegistry` separately to select an authorized source context.

<a id="wot-document-identities"></a>

Core document-view metadata omits [`documenturl`][xRegistry documenturl].
For every domain-complete WoT closure claim, the Producer MUST store the
document identity artifact as a separate exact Version document. The
Producer MUST put the artifact's byte descriptor in the manifest's `extensions`
object under the key
`http://opcfoundation.org/UA/WoT-Binding/publication-document-identities/1`.
The Producer MUST also list the extension URI in the manifest's
`requiredExtensions` array.

The artifact's `format` is `wot-publication-document-identities/1`.
If the captured view does not have applicable URI mappings, the Producer
supplies an empty `identities` array. Each record contains a fragment-free
absolute document `uri` and exactly one of these target fields:

| Field | Target in the captured Registry view |
| --- | --- |
| `resource` | Resource XID. The URI identifies the Resource, not a specific Version. |
| `version` | Exact Version XID. The URI identifies that Version. |

The Producer MUST obtain each original document URI and its scope from
the source's document access mapping, then record the corresponding XID
in the captured Registry view. For every resolved URI used to classify a
reachable occurrence, the Producer MUST capture all applicable document
URI mappings in that view, including mappings needed to recognize
out-of-profile targets. The Producer and Consumer MUST NOT establish
candidate identities from closure binding targets, unrecorded retrieval
locations, or live lookups during closure validation.

The [document identity schema](schemas/publication-document-identities.schema.json)
governs the artifact's shape. The Consumer needs the artifact and its
`requiredExtensions` entry even if every occurrence matches by `wotid`.
The [identity example](samples/publication-document-identities.json)
maps the Resource URL to `base`, while the exact Version URL identifies
only Version `7` of that Resource. Neither record authorizes retrieval
from its URI.

Before matching references from a TD, the Producer and Consumer MUST
check the TD's `type` link cardinality under
[Section 5.4.1](#541-floors-and-pins). They apply the same-document check
in [Section 5.4.2](#542-resolver-algorithm) to `tm:ref` and `td:ref` before
external matching. For each external occurrence, they MUST resolve the
source reference (the link's `href` or the reference member's value)
against the selected effective base when needed. They remove the fragment
before comparing URI strings exactly, without further normalization.

The matched identity establishes whether the target is a Resource or an
exact Version. For an exact Version, the Producer and Consumer use its
owning Resource's type to classify the reference without changing its
Version scope. The Producer MUST bind only targets whose scope and
Resource type are allowed by [Section 5.4.1](#541-floors-and-pins).
The Consumer MUST reject a binding with a scope or type the operator
does not permit.
For a Resource-level match, the bound Version MUST belong to that Resource.
For an exact-Version match, the binding MUST name that Version. The
Consumer MUST reject the binding if this profile does not define a mapping
for the reference kind. Having established the bound Version, the Consumer MUST
check it under the snapshot composition row of
[Section 5.4.2](#542-resolver-algorithm). Neither a Resource-level match
nor an exact-Version URI waives this check.

For an ordinary `tm:ref`, one unique identity match to a Thing Model
Resource or an exact Version of that type identifies an in-scope dependency.
One unique match to a Schema Resource or an exact Version of that type
identifies an out-of-profile Schema reference. That occurrence MUST NOT
have a WoT closure binding. A match to another Resource type is invalid.
This classification uses captured model and URI identities, not the
binding target. It does not validate the Schema document or enable the
[Schema import extension](#64-thing-description-to-schema-registry).

A `links` occurrence with `rel: "describedby"` that identifies a Schema
Resource or exact Schema Version is also outside this profile. The
Producer MUST NOT bind that occurrence. The Consumer MUST reject a
binding for an out-of-profile occurrence.

For example, a `type` link can identify a Thing Model Resource by
`wotid` or its captured document URI, or identify an exact Thing Model
Version by that Version's captured document URI. A captured document
URI is usable only at its recorded Resource or Version scope. If the
resolved URI matches multiple distinct targets, the mapping is ambiguous.
A Resource and one of its Versions are distinct targets even if they
share a URI. Duplicate records for the same target do not create ambiguity.

If a reference does not match a captured identity or the match is ambiguous,
the Producer MUST NOT claim domain-complete closure. The Consumer MUST
reject such a claim.
The binding list cannot resolve the ambiguity. This profile does not include
Schema Resource documents or OPC UA `uav:dataTypeDefinitions` materialization
references; another closure profile is needed to cover those dependencies.

The [closure schema](schemas/publication-closure.schema.json) checks
closure-record structure. Reference coverage and correct Version binding
are subject to the semantic validation rules above.

#### 5.4.5. Payload Schema Capture

The Publication publisher MAY include a payload schema in a WoT snapshot for
replay under an accepted publication profile. This option uses the
[captured Registry JSON and document associations](../../publication/spec.md#registry-json-and-document-associations).
It does not extend the [closure bindings](#544-publication-closure) or
make payload schemas part of baseline WoT closure.

The publisher and Consumer MUST apply the same supported, immutable
profile. WoT TD 1.1 does not define a default Form member for this capture.
The profile MUST identify the supported schema format and the authorized
source Registry contexts. It identifies a Form for the operation in one
exact captured TD Version and names the schema URI member by its expanded
IRI. For example, a binding profile can recognize a message schema URI in
a Form for subscribing to one event. The profile MUST define how to select
exactly one Form in the original TD, whether the member is REQUIRED, and
how to determine its reference base.

The publisher and Consumer read the selected Form's schema URI member
from the verified TD bytes using captured or supported immutable contexts.
The member's value MUST be a single URI-reference string. For a relative
reference, they use the effective TD base under
[Section 5.4.4](#544-publication-closure). If the profile defines a
Form-specific base derived from captured data, they use that base instead.
They resolve the URI-reference under
[RFC 3986][RFC3986].
A Form's `href` is not the reference base unless the profile says to use
it. The publisher and Consumer MUST NOT use the snapshot's retrieval URL
as the reference base.

The [CloudEvents WoT profile][CE WoT schema selection] requires the
schema used for validation to describe the actual event payload,
including its encoding and envelope. A TD or selected affordance alone
does not identify that schema. This capture option does not interpret
Descriptor properties or capture an event's `dataschema` reference.

The resulting URL MUST be fragment-free and identify the exact
[HTTP document URL][Core HTTP get Version] of a non-alias
[Schema Resource Version][Schema Resources].
No default Version URL or metadata URL qualifies. In the captured Registry
view, the publisher and Consumer MUST find exactly one Schema Version
whose document association identifies that source. They compare the
resolved URL string exactly with the explicit Version document URL string.
That Version URL uses the association's `originVersion` at the authorized
HTTP Registry root named in the profile for the association's
`originRegistry`. Neither an origin identifier nor a reference occurrence
is an instruction to fetch content.

The publisher MUST include the schema's exact bytes through that
association's [byte descriptor](../../publication/spec.md#byte-descriptors).
The Consumer MUST verify those bytes and use the association's `base` for
relative references. This option supports only schemas whose references
can be resolved within the verified schema document under the selected
format. It does not cover other Descriptor classes, unrecognized TD
members, or chains of references to other schema documents.

The Consumer MUST reject replay if any of the following applies:

- The selected Form or the reference base needed to resolve the Form's
  schema URI is unavailable.
- Selection is invalid or ambiguous.
- The profile requires a schema and the Consumer cannot select one.
- A schema is selected but the captured view does not contain exactly one
  matching Version, the Version's bytes fail verification, or the Consumer
  does not support the profile's interpretation of the schema.

The Consumer reports the applicable
[Publication read failure](../../publication/spec.md#byte-descriptors) for
retrieval or verification failures. It MUST NOT fetch a live reference URL,
use a bundled substitute, or fall back to a default Version. Authorization
and retrieval limits apply to captured content.

### 5.5. Incremental Profile

#### 5.5.1. Publication

The Incremental model uses Core [`versionmode`][Core versionmode] `manual`
and [`singleversionroot`][Core singleversionroot] `false`. Core lineage
and default retrieval do not define compatibility or numeric ordering.
A Registry MUST NOT change its versioning profile in place after
publishing Versions.

A Version ID is a string matching `[1-9][0-9]*` and fitting
[Core's 128-character limit][Core id constraints]. The publishing authority
MUST maintain a durable high-water mark for each authoritative Resource
sequence, including deleted Versions. It MUST use the following procedure
and reject publication with the indicated error if a check fails:

1. The publishing authority inspects the TM's `version.model` or the TD's
   `version.instance` without changing the authored field or its absence.
   If the value is a canonical positive integer string, the authority
   rejects an oversized value or one not greater than the mark as
   `invalid-version`. Only after these checks succeed does it assign the
   authored value and set the Version's `versionorigin` to `authored`.
2. If the field is absent or is not a canonical positive integer string,
   the authority uses the mark plus one. If the result exceeds Core's
   ID length limit, it rejects publication as `version-exhausted`.
   Otherwise it assigns the result and sets `versionorigin` to `generated`.
3. If the caller supplies a Version ID, the authority rejects an invalid
   ID as `invalid-version` or a valid ID that differs from the assignment
   as `version-mismatch`.
4. The publishing authority commits the bytes, metadata, and new mark
   atomically only if every check succeeds, including the
   [compatibility line checks](#552-compatibility-line).

A failed write MUST NOT expose a Version or change the mark.

The mark starts at zero for a fresh sequence. Deleting a Resource or
restoring a backup MUST NOT permit reuse under the same authoritative
sequence identity. Migration uses a separate endpoint, with explicit
old-to-new mappings if numbering changes. A resolver MUST NOT compare
numbers from independent sequences. It MAY compare replica results
only against verified original sequence identity and numbering.

#### 5.5.2. Compatibility Line

A compatibility line is an absolute URI compared exactly. A publisher that
assigns a later Version to a line asserts that the Version can substitute for
every earlier Version of that Resource in the same line under the publisher's
documented public interface. Neither shared ancestry nor a larger ID
proves compatibility. The SemVer rule requiring a TM major in `wotid`
does not apply. A breaking update to the same logical document can
start a different line without changing `wotid`.

An authorized Producer MAY author `uav:compatibilityLine` at the document
root or supply `compatibilityline` separately as Version metadata.
Supplying metadata does not change the document bytes. The publishing
authority MUST check each supplied value before comparing the two. It
MUST reject a value that is not an absolute URI string as `invalid-line`,
including `null` or an empty string. If both values are valid but their
decoded strings differ, it MUST reject publication as
`inconsistent-publication`. A floor at the document root is misplaced;
the authority MUST reject it as `invalid-floor`.

At Version creation the publishing authority MUST fix the effective line
to the supplied value, or fix its absence if neither source supplies a
value. This is a rule of the Incremental profile. Core's
[`immutable` aspect][Core immutable] does not apply to extension attributes.
The authority MUST reject a write that would change, add or remove the
fixed line as `inconsistent-publication`. Changing the line or replacing
the document bytes requires a new Version. The authority MUST NOT infer a
missing line from `wotid`, a digest or the Version ID.

The publisher MUST bind a claim to the profile, authoritative Resource
sequence, exact Version and content digest. A Consumer MUST accept it
only from an authorized publisher or configured trusted provider acting
for that sequence. A Version without an accepted claim MAY be fetched
directly but MUST NOT satisfy compatibility-line selection. The
Incremental model does not assert Core Resource-wide backward
compatibility across different lines.

## 6. Relationships and Cross-References

Sections [6.1](#61-thing-description-to-thing-model),
[6.3](#63-thing-description-to-endpoint-registry), and
[6.4](#64-thing-description-to-schema-registry) describe relationships
informatively. [Section 6.2](#62-thing-description-to-thing-description)
identifies the proposed TD-to-TD mechanisms covered by the resolution
rules in [Section 5.4](#54-versioned-reference-resolution). Those rules do
not require a Registry to resolve references during ordinary storage.
[Section 6.5](#65-affordance-grouping) is normative.

### 6.1. Thing Description to Thing Model

The [WoT TD 1.1 derivation clause][WoT-TD derivation] governs the
`rel: "type"` link and permits at most one such link in a TD. A resolver
validating or composing the TD reports `invalid-type-link` for a
second link, as specified in [Section 5.4.1](#541-floors-and-pins).

When the referenced Thing Model resides in the same WoT Registry, the
link's `href` can use the Resource's or exact Version's
[`documenturl`][xRegistry documenturl] or, when enabled, its
[`shortself`][xRegistry shortself]. A link carrying
`"type": "application/tm+json"` is expected to dereference to the TM
document itself and not to xRegistry metadata
([Section 1.4](#14-document-store)). The URL supports direct retrieval.
[Live selection](#542-resolver-algorithm) requires independent knowledge
of the target `wotid` and Resource scope. In a snapshot,
[captured mappings](#544-publication-closure) distinguish a Resource URL
from an exact Version URL.

Under [Section 5.2](#52-preserving-customer-documents), the Registry does
not rewrite a link's `href` into a Registry-specific identifier. The
Producer can record the target TM's `wotid` in the TD Version's `derivedfrom`
without modifying the link.

An absolute document URL in `href` keeps the target unchanged if the TD
is copied to another Registry. A Registry-relative path can resolve to
a different target after the copy. The Registry preserves existing links
as authored under [Section 5.2](#52-preserving-customer-documents).

The following TD excerpt shows the derivation link. It omits the mandatory
security declarations and is not a complete TD.

```json
{
  "@context": "https://www.w3.org/2022/wot/td/v1.1",
  "@type": "Thing",
  "title": "Lamp #42",
  "links": [
    {
      "rel": "type",
      "href": "https://example.com/thingmodelgroups/Fabrikam.Lighting/thingmodels/urn.fabrikam.lamp.v1",
      "type": "application/tm+json"
    }
  ]
}
```

A Thing Description and the Thing Model it derives from are two distinct
Resources with independent lifecycles, so this relationship is expressed
through the TD document's `links` member rather than through the xRegistry
[`xref`][xRegistry xref] attribute, which exists to surface the *same*
Resource under more than one Group.

### 6.2. Thing Description to Thing Description

`td:extends`, `td:subthing`, and `td:ref` are proposed local extensions,
not operators defined by WoT TD 1.1.
[Section 5.4](#54-versioned-reference-resolution) defines how a resolver
selects and binds their target Versions. It does not define how to
compose or merge TDs. A Consumer needs a supported profile defining that
behavior before claiming that it reconstructed a resolved TD from these
operators. Other TD links are outside this rule.

### 6.3. Thing Description to Endpoint Registry

A [Form][WoT-TD Form] can describe an operation on one affordance or a
[Thing-level operation][WoT-TD top forms] on several affordances. An
implementation can correlate a TD Form's `href` with a
[network address][Endpoint addresses] described by an
[`endpoint` Group][Endpoint Groups]. The `href` identifies the Thing
interface, not that Group. This specification does not require an
`endpoint` Group for each Form or prescribe a correlation mechanism.

### 6.4. Thing Description to Schema Registry

The Schema Registry import extension can interpret `tm:ref` to an
xRegistry [Schema Registry][xRegistry Schema] document only when an
applicable profile explicitly enables that extension. It is not the
standard [Thing Model import][WoT-TM import] mechanism for reusing a TM.
A TD's `rel: "describedby"` link can identify a Schema Version's
[`documenturl`][xRegistry documenturl] without requiring a Consumer to
import or validate the schema. Neither usage includes Schema documents
in the [baseline WoT closure](#544-publication-closure).

### 6.5. Affordance Grouping

A TD declares affordances in the `properties`, `actions`, and `events`
members defined by [WoT TD 1.1 §5.3.1.1][WoT-TD base]. The Registry
MUST accept and serve an otherwise valid TD without requiring affordance
grouping. It MUST NOT require an affordance to belong to a group before
storing, retrieving, or referencing it.

An affordance grouping member such as the proposed `td:submodel` belongs
to the document, not to the Registry model. Interpreting such a grouping
is OPTIONAL. A Registry that does not understand the grouping MUST store
and serve the document under [Section 5.2](#52-preserving-customer-documents).
Only an explicitly requested transformation permits changing the supplied
bytes. The identifier protections apply even then.

## 7. Security

Like [xRegistry Core][xRegistry Core], this specification does not specify how
to authenticate users, what access levels to grant them, or how to secure the
APIs.

Implementations are expected to use authentication and authorization
suited to the application domain and deployment environment. These
mechanisms MAY include OAuth 2.0, OpenID Connect, API keys, or other options
suited to the use case.

A deployment can use `thingdescriptiongroup` and `thingmodelgroup` as
authorization boundaries, granting users access to specific Groups and the
Things or Thing Models they contain. It can also restrict access to specific
Versions of `thingdescription` and `thingmodel` Resources.

Thing Descriptions can expose detailed information about deployed devices,
including network locations, operational endpoints, and security schemes.
The [WoT Security and Privacy Guidelines][WoT-Security] provide additional
guidance.

The document-preservation and selection rules introduce the following risks:

- **Composition can retrieve external documents.** A TM can reference
  other TMs through `tm:extends`, `tm:ref`, and `tm:submodel`. A TD names
  link targets and network endpoints through `links[].href` and
  `forms[].href`. The Registry preserves these authored strings under
  [Section 5.2](#52-preserving-customer-documents). Looking up a
  Registry identity is not the same as fetching an authored URL or invoking
  the Thing operation named by a form. When a resolver fetches a URL, it
  uses its own network position and credentials, not the author's.

  A Consumer or Registry that resolves authored references or follows
  `thingdescriptionurl` or `thingmodelurl` SHOULD confine resolution to the
  Registry and its declared federation links. When it dereferences one of
  these URLs, it SHOULD restrict the scheme to `https`, reject targets that
  resolve to loopback, link-local, or other internal address ranges, decline
  cross-origin redirects, and bound the depth and total size of the
  composition closure.

  A document retrieved through `thingdescriptionurl` or `thingmodelurl`
  can come from a location outside the Registry's control. This specification
  defines no integrity check for those bytes.

- **Provenance metadata is self-asserted.** `license`, `publisher`,
  `standardsbody`, `canonicalurl`, and `maturity` are supplied by the
  writer of each Version. This specification mandates no verification of
  these claims
  ([Section 4.6](#46-provenance-and-selection-metadata)).

  The same `wotid` MAY appear in more than one Group
  ([Section 5.3](#53-lookup)). A writer with access to any Group within a
  Registry-wide query's scope can therefore publish a document carrying another
  party's `wotid` and use `maturity` or `standardsbody` to raise its rank. A
  Consumer selecting on those attributes alone would compose the attacker's
  Thing Model and bind its affordances to that model's endpoints.

  The Consumer MUST restrict selection to writers it already trusts.

- **Serving stored documents from the Registry UI's origin adds risk.** The
  Registry serves stored bytes under a permitted media type as specified
  in [Section 4.2](#42-thing-description-resources) and
  [Section 4.4](#44-thing-model-resources). A valid JSON-LD 1.1 document
  can execute as script if served as `text/html`.

---

[Core versionmode]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/model.md#groupsstringresourcesstringversionmode
[Core singleversionroot]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/model.md#groupsstringresourcesstringsingleversionroot
[Core ancestorid]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#ancestorid-attribute
[Core id constraints]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#singularid-id-attribute
[Core XID]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#xid-attribute
[Core versionid]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#versionid-attribute
[Core Version IDs]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#version-ids
[Core read-only rules]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/model.md#attributesstringreadonly
[Core immutable]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/model.md#attributesstringimmutable
[Core invalid attribute]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#invalid_attribute
[Core strict enum]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/model.md#attributesstringstrict
[Core model default]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/model.md#attributesstringdefault
[Core Resource entity]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#resource-entity
[Core contenttype]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#contenttype-attribute
[Core compatibility]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#compatibility-attribute
[Core validatecompatibility]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/model.md#groupsstringresourcesstringvalidatecompatibility
[Core strictvalidation]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/model.md#groupsstringresourcesstringstrictvalidation
[Core defaultversionsticky]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#defaultversionsticky-attribute
[Core defaults]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#default-version-of-a-resource
[Core filters]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#filter-flag
[Core attributes]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#notational-conventions
[Core delete]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#deleting-entities
[Core document view]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#doc-flag
[Core format]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#format-attribute
[Core HTTP views]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/http.md#resource-metadata-vs-resource-document
[Core HTTP self]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/http.md#self-attribute
[Core HTTP contenttype]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/http.md#contenttype-attribute
[Core HTTP document headers]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/http.md#serializing-resource-domain-specific-documents
[Core HTTP get Resource]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/http.md#get-groupsgidresourcesrid
[Core HTTP get Version]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/http.md#get-groupsgidresourcesridversionsvid
[Core HTTP write collection]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/http.md#patch-and-post-groupsgidresources
[Core HTTP write Resource]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/http.md#patch-and-put-groupsgidresourcesrid
[WoT-TD-1.1]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205/
[WoT-TM-1.1]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#thing-model
[WoT-TD media]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#media-type-section
[WoT-TM media]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#media-type-section-tm
[WoT-TD derivation]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#x9-4-derivation-of-thing-description-instances
[WoT-TD base]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#thing
[WoT-TD context]: https://www.w3.org/2022/wot/td/v1.1
[WoT-TD root]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#sec-thing-as-a-whole-json
[WoT-TD version]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#versioninfo
[WoT-TD Form]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#form
[WoT-TD top forms]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#form-top-level
[WoT-TM declaration]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#thing-model-declaration
[WoT-TM namespace]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#table-namespaces-used-in-tms
[WoT-TM version]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#thing-model-versioning
[WoT-TM import]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#thing-model-extension-import
[WoT-TM composition]: https://www.w3.org/TR/2023/REC-wot-thing-description11-20231205#thing-model-composition
[JSON-LD]: https://www.w3.org/TR/json-ld11/
[SemVer]: https://semver.org/spec/v2.0.0.html
[Schema.org manufacturer]: https://schema.org/manufacturer
[Schema.org model]: https://schema.org/model
[CE Descriptor reference]: https://github.com/cloudevents/spec/blob/b386698b3a65f10ddc3b5c065620750bde578d50/cloudevents/extensions/descriptor.md#describedby
[CE WoT profile]: https://github.com/cloudevents/spec/blob/2bc1e1364075e4342bf44d56b498b1109993e97c/cloudevents/extensions/wot.md
[CE WoT selection]: https://github.com/cloudevents/spec/blob/2bc1e1364075e4342bf44d56b498b1109993e97c/cloudevents/extensions/wot.md#description-selection
[CE WoT selector]: https://github.com/cloudevents/spec/blob/2bc1e1364075e4342bf44d56b498b1109993e97c/cloudevents/extensions/wot.md#affordanceselector
[CE WoT type]: https://github.com/cloudevents/spec/blob/2bc1e1364075e4342bf44d56b498b1109993e97c/cloudevents/extensions/wot.md#type
[CE WoT schema selection]: https://github.com/cloudevents/spec/blob/2bc1e1364075e4342bf44d56b498b1109993e97c/cloudevents/extensions/wot.md#dataschema-and-datacontenttype
[WoT-Discovery]: https://www.w3.org/TR/2023/REC-wot-discovery-20231205#exploration-mech
[WoT-Security]: https://www.w3.org/TR/wot-security/
[RFC3986]: https://www.rfc-editor.org/rfc/rfc3986
[RFC3986 same document]: https://www.rfc-editor.org/rfc/rfc3986.html#section-4.4
[RFC3986 embedded base]: https://www.rfc-editor.org/rfc/rfc3986.html#section-5.1.1
[JSON Pointer syntax]: https://www.rfc-editor.org/rfc/rfc6901.html#section-3
[JSON Pointer evaluation]: https://www.rfc-editor.org/rfc/rfc6901.html#section-4
[JSON Pointer fragment]: https://www.rfc-editor.org/rfc/rfc6901.html#section-6
[SPDX]: https://spdx.org/licenses/
[OpenUSD Draft]: ../openusd/spec.md
[xRegistry Core]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md
[xRegistry Endpoint]: https://xregistry.io/xreg/xregistryspecs/endpoint-v1/docs/spec.html
[Endpoint Groups]: https://xregistry.io/xreg/xregistryspecs/endpoint-v1/docs/spec.html#endpoints-groups
[Endpoint addresses]: https://xregistry.io/xreg/xregistryspecs/endpoint-v1/docs/spec.html#protocoloptionsendpoints
[xRegistry Message]: https://xregistry.io/xreg/xregistryspecs/message-v1/docs/spec.html
[xRegistry Schema]: https://xregistry.io/xreg/xregistryspecs/schema-v1/docs/spec.html
[Schema Resources]: https://xregistry.io/xreg/xregistryspecs/schema-v1/docs/spec.html#42-schema-resources
[xRegistry self]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#self-attribute
[xRegistry documenturl]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#documenturl-attribute
[xRegistry shortself]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#shortself-attribute
[xRegistry deprecated]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#deprecated-attribute
[xRegistry matchversions]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/model.md#attributesstringmatchversions
[xRegistry hasdocument]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/model.md#groupsstringresourcesstringhasdocument
[xRegistry xref]: https://github.com/xregistry/spec/blob/4966096b16828f590ac3b3b8cb4c07515a796a88/core/spec.md#xref-attribute
