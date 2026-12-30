# Descriptor Registry Service - Version 1.0-rc4

<!-- words: descriptorgroup descriptorgroups descriptorgroupid -->
<!-- words: descriptorgroupsurl descriptorgroupscount descriptorid -->
<!-- words: descriptorsurl descriptorscount entityid entitytype -->
<!-- words: describedby matchversions modelversion uriabsolute servicekind -->
<!-- words: thingdescription thingdescriptiongroups thingdescriptions -->
<!-- words: usdasset usdassetgroups usdassets opcua -->
<!-- words: opcuapublisherid opcuadatasetwriterid opcuadatasetwritername -->
<!-- words: UInt16 affordanceselector processData thingmodel PublisherId -->
<!-- words: DataSetWriter DataSetWriterId affordance planurl -->
<!-- words: OpenUSD -->
<!-- words: opc ua -->

## Abstract

This specification defines how Publishers store and publish Descriptors
as [xRegistry][Core] Version metadata and how Consumers retrieve them.
The CloudEvents [Descriptor Reference extension][Descriptor format] defines
the portable document and its `documentation`, `endpoint` and `message`
properties. This draft also maps properties from the proposed [WoT],
[OPC UA] and [OpenUSD] extensions.

## Table of Contents

- [Abstract](#abstract)
- [Table of Contents](#table-of-contents)
- [1. Overview](#1-overview)
- [2. Notations and Terminology](#2-notations-and-terminology)
- [3. Descriptor Registry Model](#3-descriptor-registry-model)
- [4. Descriptor Registry](#4-descriptor-registry)
  - [4.1. Descriptor Groups](#41-descriptor-groups)
  - [4.2. Descriptor Resources](#42-descriptor-resources)
  - [4.3. Descriptor Properties](#43-descriptor-properties)
  - [4.4. `entityid` and `entitytype` Attributes](#44-entityid-and-entitytype-attributes)
- [5. Retrieval and Publication](#5-retrieval-and-publication)
  - [5.1. Ordinary Retrieval](#51-ordinary-retrieval)
  - [5.2. Writes](#52-writes)
  - [5.3. Publication and Identity Stability](#53-publication-and-identity-stability)
  - [5.4. Publishing Descriptors and Linked Resources](#54-publishing-descriptors-and-linked-resources)
- [6. Examples](#6-examples)
- [7. Validation and Failure Handling](#7-validation-and-failure-handling)
- [8. Security](#8-security)

## 1. Overview

A Descriptor holds properties used to describe an entity or interpret
messages. A property can reference other resources by URL or carry
information inline. The extension that defines the property specifies its
value and any selection rules.

The CloudEvents [`describedby` attribute][describedby] identifies the
Descriptor document for an event. A server can expose that document without
xRegistry. In a Descriptor Registry an ordinary `GET` returns the portable
properties alongside Core metadata in one JSON object.

An actor description identifies a participant independently of the roles the
participant takes in a conversation. One participant can publish Descriptors,
produce CloudEvents and consume them. A Descriptor document can also supply
shared inputs for interpreting events.

CloudEvents defines the event's [`source`][CE source] and
[`subject`][CE subject]. [Section 4.4](#44-entityid-and-entitytype-attributes)
defines an opt-in comparison between `source` and the identity of the
described entity.

## 2. Notations and Terminology

The key words "MUST", "MUST NOT", "REQUIRED", "SHALL", "SHALL NOT", "SHOULD",
"SHOULD NOT", "RECOMMENDED", "MAY", and "OPTIONAL" are interpreted as
described in [RFC 2119](https://www.rfc-editor.org/rfc/rfc2119).

This specification uses Producer and Consumer for the roles below.
CloudEvents defines [producer][CE Producer] in terms of creating the
CloudEvent and [consumer][CE Consumer] in terms of receiving and acting
on it.

| Term | Meaning |
| --- | --- |
| Descriptor document | The JSON object defined by the [CloudEvents Descriptor Reference extension][Descriptor format]. |
| Descriptor Resource | A metadata-only `descriptor` Resource. Unless qualified, “Descriptor” in Registry operations means a Descriptor Resource. |
| Publisher | A client that stores and publishes Descriptors and provides the linked representations needed for their intended use. |
| Producer | A participant that emits CloudEvents. |
| Consumer | A client that retrieves a Descriptor or uses its properties. |
| Event stream rules | The applicable extension rules and the choices Producers and Consumers agree on for an event stream, including which named entries to use. |
| REQUIRED linked representation | A linked document or other representation that the applicable rules require for the intended use of the Descriptor. |

For an event stream, the event stream rules identify the properties and
linked representations needed to interpret events and the intended
processing and replay period. For catalog use outside an event stream,
the Publisher identifies those inputs and the period of use, subject to
the applicable extensions. A property is processing-significant if changing
it can change the interpretation of the Descriptor or an event for that use.

The pseudo-JSON follows [Core's Notational Conventions][Core notation].
`<...>` denotes a placeholder, `?` an OPTIONAL item, `*` zero or more
occurrences and `#` the start of a comment. Each `KEY` stands for the
enclosed Group's `descriptorgroupid` or Resource's `descriptorid`.
Ellipses denote omissions.

## 3. Descriptor Registry Model

In [model.json](model.json), the `descriptorgroup` [Group type][Group model]
and the `descriptor` [Resource type][Resource model] each declare
`modelversion` `0.1`, independent of the Registry's
[`specversion`][Core specversion]. The hierarchy is:

```text
Registry
  descriptorgroups/{descriptorgroupid}
    descriptors/{descriptorid}
      meta
      versions/{versionid}
```

The following abbreviated API-view response shows a Descriptor Resource
with its default Version's properties. Other Core attributes are omitted.
Core [collection rules][Core collections] govern inlining and counts.

```yaml
{
  "specversion": "<STRING>",
  "registryid": "<STRING>",
  "descriptorgroups": {
    "KEY": {
      "descriptorgroupid": "<STRING>",
      "descriptors": {
        "KEY": {
          "descriptorid": "<STRING>",
          "versionid": "<STRING>",
          "isdefault": true,
          "documentation": "<URL>", ?
          "entityid": "<URIABSOLUTE>", ?
          "entitytype": "<STRING>", ?
          # Other Descriptor properties appear at this level.
          "metaurl": "<URL>",
          "meta": { ... }, ?
          "versionsurl": "<URL>",
          "versionscount": <UINTEGER>, ?
          "versions": { ... } ?
        } *
      } ?
    } *
  } ?
}
```

## 4. Descriptor Registry

Descriptor Groups, Resources and [Versions][Core Version] follow
[xRegistry Core 1.0-rc4][Core]. Core attributes describe their owning
entities. Consumers MUST NOT substitute Core metadata for an input an
extension requires. The only shared property is `documentation`, which
serves both purposes under [Section 4.3](#43-descriptor-properties).

### 4.1. Descriptor Groups

The Group type is `descriptorgroup`, with collection name `descriptorgroups`.
Every Descriptor Resource MUST reside in a Descriptor Group.

Applications can organize Descriptors into Groups such as `devices`,
`actors` and `streams`. Consumers MUST NOT infer property semantics,
participant identity or permissions from Group or Resource names.

### 4.2. Descriptor Resources

The Resource type is `descriptor`, with collection name `descriptors`.
It sets [`hasdocument`][Core hasdocument] to `false`,
[`maxversions`][Core maxversions] to `0` and
[`setversionid`][Core setversionid] to `true`. The Registry applies
Core's [ID rules][Core ID] to the Resource's `descriptorid` and the
[`versionid` rules][Core versionid] to each Version's ID.

In API view a [Resource][Core Resource] exposes the properties of its
[default Version][Core default Version]. The Resource's `self` and `xid`
identify the Resource, not that Version. In [Core document view][Core doc]
the Resource omits the projected default Version attributes.

Consumers requiring a fixed interpretation SHOULD use a specific Version
URL. The proposed [OPC UA Descriptor Profile][OPC UA] requires a fixed
Descriptor version for OPC UA stream metadata. When the event's
`describedby` identifies a Descriptor in this Registry for that purpose,
the Producer MUST set `describedby` to a specific Descriptor Version URL.

### 4.3. Descriptor Properties

In the [portable format][Descriptor format] a property can have any JSON
value. In this Registry each property appears at the top level of the
Version metadata, beside `descriptorid`, `versionid`, `self` and `xid`.
The following table identifies the source and meaning of each property.
The applicable extension defines its presence and selection rules.

| Property | Defined by | Value |
| --- | --- | --- |
| `documentation` | [Descriptor Reference][CE documentation] and [Core][Core documentation] | One OPTIONAL link shared by both definitions for events. |
| `endpoint` | [Descriptor Reference][CE endpoint] | An OPTIONAL absolute, fragment-free HTTP(S) URI identifying xRegistry Endpoint Group metadata, not the messaging address. |
| `message` | [Descriptor Reference][CE message] | An OPTIONAL absolute, fragment-free HTTP(S) URI identifying the xRegistry Message Definition for the CloudEvent. |
| `opcua` | Proposed [OPC UA] extension | One object containing OPC UA stream metadata. |
| `thingdescription` | Proposed [WoT] extension | A map of local names to Thing Description links. |
| `thingmodel` | Proposed [WoT] extension | A map of local names to Thing Model links. |
| `usdasset` | Proposed [OpenUSD] extension | A map of local names to asset references. |

The Version's `documentation` is the existing Core attribute. If a
Descriptor published for events includes `documentation`, the Publisher
MUST use one absolute HTTP(S) URL that retrieves documentation about both
the Version and the events it describes. For catalog use alone, only the
Core definition applies.

Each named entry in `thingdescription`, `thingmodel` or `usdasset` is an
object. The entry's REQUIRED `url` is an absolute, fragment-free HTTP(S)
URL of the document or asset itself. Requiring `url` within an entry does
not make every linked representation necessary for interpretation.

The Resource type's [Version attributes][Version attributes] include
[`*`][Core wildcard] of type `any` for otherwise undefined extension
properties, for example `"age": 18`. [Core's attribute rules][Core attributes]
and [extension rules][Core extensions] apply. A top-level extension name
cannot contain a dot or conflict with a reserved attribute name.

When choosing a name for a producer-defined Descriptor property, the
Publisher SHOULD use a prefix that identifies the organization defining
the property, for example `acme_` in `acme_servicekind`. The complete name
has to satisfy Core's attribute rules.

For an attribute without a default, `null` and absence denote the same lack of a
value. The Registry can declare a concrete type for a property without
changing the shape defined by its extension. That extension defines the
meaning and validity of nested values.

### 4.4. `entityid` and `entitytype` Attributes

The Version's OPTIONAL `entityid` identifies the described entity. Its
Core type is [`uriabsolute`][Core types]. Its value MUST be a nonempty
[absolute URI][absolute URI] without a fragment. URNs are permitted.

The Version's OPTIONAL `entitytype` describes the entity's type under an
applicable vocabulary. If `entitytype` is present, the same Version MUST
have a non-null `entityid`. `entitytype` MUST be a string containing an
[RFC 3986 URI][URI syntax] with a scheme. A fragment MAY identify an
ontology class. When Publishers or Consumers compare `entitytype` values,
they MUST compare the complete decoded strings, including any fragments,
without normalization.

Examples of entity identity include `https://assets.example/devices/pump7`
and `urn:example:asset:pump7`. Type examples include
`https://models.example/ontologies/devices.owl#Device` and
`https://models.example/classes/software-actor`.

On a write, the Registry applies Core's [`matchversions`][Core matchversions]
check to `entityid`. Under the [Resource Processing Algorithm][Core processing],
the result is as if the Registry checked `entityid` before applying
`maxversions`.
[Section 5.2](#52-writes) describes write failures.

Before publication the Publisher MUST verify that either every retained
Version of the Resource lacks `entityid` or every retained Version has the
same decoded `entityid` string. The Publisher MUST NOT normalize the strings.
This check applies to the resulting Versions, not just the write request.

At first publication the presence and value of `entityid` establish the
Resource's entity association. After publication the Publisher MUST use a
new Resource to add, remove or change that association. The Publisher
MUST NOT reassign a published Resource URL to another Resource, even after
deletion. Updating the sole Version, updating all Versions together or
pruning Versions does not change these rules.

**Matching an event's `source`.** This comparison applies only when the
event stream rules explicitly declare that `source` identifies the
described entity. Those rules MUST identify which Descriptor supplies
`entityid`. The designated Descriptor can be the one at `describedby` or
a separate Descriptor. In either case, `describedby` identifies the
document used to interpret the event.

When the comparison applies, the event's `source` MUST match the
designated Descriptor Version's `entityid`. If both values are valid,
the Producer and Consumer MUST compare the decoded strings exactly,
without normalization. Only unequal valid values constitute a mismatch.
The comparison cannot be made if the designated Descriptor is unavailable
or invalid, if `entityid` is missing or invalid, or if `source` is invalid.

The applicable extension or the Consumer determines whether and how to
report the comparison result and whether to continue. When the Consumer
uses the same Descriptor to interpret the event, the validation rules
in [Section 7](#7-validation-and-failure-handling) also apply.

## 5. Retrieval and Publication

### 5.1. Ordinary Retrieval

A Consumer requests the selected Descriptor URL unchanged. For example,
this request selects Version `1` of `pump7-telemetry` in Group `streams`:

```http
GET /descriptorgroups/streams/descriptors/pump7-telemetry/versions/1 HTTP/1.1
Host: registry.example
Accept: application/json
```

Under the [HTTP metadata rules][HTTP metadata], the Registry returns
metadata without a `$details` suffix because `hasdocument` is `false`.
An ordinary [Resource `GET`][HTTP Resource] exposes the default Version's
properties. A [Version `GET`][HTTP Version] returns that Version's metadata.
For `describedby`, the successful response is one `application/json` object
as [Descriptor Reference specifies][describedby] and
[Section 6](#6-examples) illustrates.
[Section 7](#7-validation-and-failure-handling) defines the Consumer's checks.

For catalog discovery, assume that Version `1` of the `pump7` Resource
in Group `devices` in [the sample](samples/descriptor.json) is the default
Version. On a server that supports the [HTTP `filter` flag][HTTP filter],
the following requests search the default Version's `entityid` and the
`url` of a named entry in its `usdasset` map, respectively.

```http
GET /descriptorgroups/devices/descriptors?filter=entityid=urn%3Aexample%3Aasset%3Apump7 HTTP/1.1
Host: registry.example
Accept: application/json
```

```http
GET /descriptorgroups/devices/descriptors?filter=usdasset.*.url=https%3A%2F%2Fassets.example%2Fusdassetgroups%2Fline1%2Fusdassets%2Fpump7%2Fversions%2F2 HTTP/1.1
Host: registry.example
Accept: application/json
```

Both results include `pump7`. The second filter matches
`usdasset.geometry.url`. Under [Core's dot notation for filters][Core dot],
`.*` matches any named entry in the map.

[Core filter comparisons][Core filter] fold case for strings and URIs.
For each candidate the Consumer uses as a match, it MUST compare the
Version's decoded `entityid` or the relevant asset entry's decoded `url`
with the lookup value exactly, without normalization. For example, a
filter for `urn:example:asset:pump7` can also return a candidate with
`urn:example:asset:Pump7`. That candidate is not an exact match.
The Consumer MUST NOT infer uniqueness from a result's position. An
asset URL identifies a retrieval location, not the described entity.

If the Registry supports the `filter` flag, a Consumer MAY apply the
filter to the Descriptor Resource's `versionsurl` to search retained
Versions. A Consumer that already knows the Version MAY retrieve it
directly and compare the corresponding field in the Version metadata.
Catalog lookups do not replace the event's `describedby`.

### 5.2. Writes

Publishers create or update Descriptors under the
[HTTP write rules][HTTP processing]. On a [Version metadata write][HTTP write],
`PUT` requests deletion of omitted mutable attributes, subject to Core
defaults and attribute-specific rules. On `PATCH`, omitting a mutable
attribute requests that it remain unchanged. In either request, `null`
requests deletion or reset under the attribute's rules. If the Publisher
supplies `thingdescription`, the Registry replaces the entire map, even
on `PATCH`.

The following abbreviated `PUT` omits HTTP framing. It sets `age` to `18`
on the sole Version of an unpublished Resource. If that Version previously
had an `entityid`, omitting the attribute requests its removal.

```http
PUT /descriptorgroups/devices/descriptors/pump8/versions/1 HTTP/1.1
Host: registry.example
Content-Type: application/json

{
  "descriptorid": "pump8",
  "versionid": "1",
  "age": 18
}
```

On error, the Registry MUST undo the entire request under
[Core Error Processing][Core errors]. The following errors are RECOMMENDED
by Core for these conditions. The Registry MAY use a more appropriate error.

| Write error | Core error | Subject |
| --- | --- | --- |
| A supplied ID conflicts with the target ID. | [`mismatched_id`][ID mismatch] | The entity |
| A mutable attribute value violates its Core definition. | [`invalid_attribute`][Invalid attribute] | The entity |
| Only some Versions have `entityid`, or their values differ under `matchversions`. | [`mismatched_version_attribute`][Version mismatch] | The Resource |

When the Registry sends an error, [HTTP Error Processing][HTTP errors]
describes the response. A successful write does not establish that the
Publisher has performed the checks in
[Section 7](#7-validation-and-failure-handling).

### 5.3. Publication and Identity Stability

Publication for use occurs when the Publisher makes a Descriptor Version
available to Consumers. Making it available to catalog readers counts as
publication even if an event has never carried the Version's URL.

Under [Descriptor Reference][Descriptor guidance], it is STRONGLY RECOMMENDED
that the CloudEvents producer keep the Descriptor properties and linked
representations needed to interpret events unchanged for the processing
and replay period. This Registry mapping places the following obligations
on the Publisher:

- The Publisher MUST preserve each published Version's processing-significant
  properties. A semantic change requires a new Version.
- The Publisher MUST keep the [REQUIRED linked representations][terms]
  stable and available throughout the intended period of use, including
  processing and replay.

[Section 4.4](#44-entityid-and-entitytype-attributes) governs changes to
the entity association, which require a new Resource after publication.

Under Core's [`maxversions` rules][Core maxversions], `0` permits the
Registry to prune non-default Versions at any time. A fixed Version URL
does not guarantee availability. Consumers SHOULD bound cache freshness
when using a Descriptor Resource URL. The Consumer MUST NOT substitute
another Version if the selected historical Version is unavailable.

### 5.4. Publishing Descriptors and Linked Resources

The [publication checks](#7-validation-and-failure-handling) apply whether
the linked representations are in the same Registry, in other Registries
or outside xRegistry. Each Registry processes its writes independently.

If the Registry supports the operation and the relevant Group types, the
Publisher MAY include the Descriptor and its linked Resources in one
[`POST /`][HTTP root publication] containing the relevant Groups.
For example, the Publisher can stage the Groups, verify the linked
representations and then make the Descriptor available to catalog readers.
If the write immediately makes the Descriptor available, the Publisher
MUST complete the checks before the write.

## 6. Examples

The response to the Version `GET` in [Section 5.1](#51-ordinary-retrieval)
includes the following properties of `pump7-telemetry`. Other Core
metadata is omitted for brevity. The `documentation` URL identifies
documentation about this Version and the telemetry events it describes.

```json
{
  "descriptorid": "pump7-telemetry",
  "versionid": "1",
  "self": "https://registry.example/descriptorgroups/streams/descriptors/pump7-telemetry/versions/1",
  "xid": "/descriptorgroups/streams/descriptors/pump7-telemetry/versions/1",
  "documentation": "https://devices.example/pump7/telemetry/v1",
  "thingdescription": {
    "pump7": {
      "url": "https://devices.example/pump7/td.json",
      "planurl": "https://devices.example/pump7/plan.json",
      "affordanceselector": "/properties/processData"
    }
  },
  "opcua": {
    "opcuapublisherid": "UInt16:12",
    "opcuadatasetwriterid": 17
  }
}
```

The event stream rules do not specify a Thing Description entry name.
Under the proposed [WoT selection rules][WoT selection], the Consumer
selects `pump7`, the only entry in `thingdescription`. The entry's
[`affordanceselector`][WoT selector] identifies the `processData` property
in the linked Thing Description. For the proposed
[combined mapping][OPC UA mapping], the `opcua` object supplies the OPC UA
Publisher's `PublisherId` (`UInt16:12`) and the DataSetWriter's
`DataSetWriterId` (`17`).

The Consumer needs the selected Thing Description to interpret this event.
The entry's [`planurl`][WoT plan] identifies the projection plan that
produced that description. The plan is OPTIONAL provenance in this example.
If the plan is unavailable, the Consumer can still use the valid Thing
Description.

## 7. Validation and Failure Handling

Before [publication for use](#53-publication-and-identity-stability), the
Publisher MUST perform all of the following checks:

- Validate the resulting Version metadata, including the
  [identity rules](#44-entityid-and-entitytype-attributes).
- Check the Descriptor properties against the applicable extension rules
  and JSON Schemas. For the proposed [WoT schema], [OPC UA schema] and
  [OpenUSD schema], the input to each applicable schema is the whole
  Descriptor object, not the value of an individual property.
- Make each REQUIRED linked representation available and verify that it
  satisfies the applicable rules. For example, the WoT schema checks the
  syntax of a selector, but the Publisher also checks that the selector
  identifies an affordance in the selected Thing Description.

If any check fails or the Publisher cannot verify a REQUIRED linked
representation, the Publisher MUST NOT publish the Descriptor for use.

When using a Descriptor to interpret an event, the Consumer MUST perform
the following checks in order. Each check assumes the preceding checks
succeeded.

1. Check whether retrieval of the Descriptor succeeded.
2. Check that the media type is `application/json` and the body is a
   [Descriptor document][Descriptor format]: a JSON object with nonempty,
   unique top-level property names.
3. Apply the event stream rules to select the inputs needed for this event
   and validate the selected properties under the applicable extensions.
4. Check the availability and validity of each REQUIRED linked
   representation. The Consumer uses the supplied URLs subject to the
   [policies in Section 8](#8-security).

Successful interpretation using the Descriptor requires all four checks
to succeed. The application decides whether and how to report failures.
The following examples are informative.

| Failure | Example |
| --- | --- |
| Descriptor retrieval unsuccessful | The selected Descriptor Version is unavailable. |
| Retrieved Descriptor invalid | The media type, document shape or selected property is invalid, or the Consumer cannot select a REQUIRED input from the Descriptor. |
| REQUIRED linked representation unavailable | The Consumer cannot retrieve the selected Thing Description. |
| REQUIRED linked representation invalid | The Consumer retrieves the Thing Description but the selector does not identify an affordance in it. |

The opt-in comparison with the event's `source` follows
[Section 4.4](#44-entityid-and-entitytype-attributes).

## 8. Security

Deployments define [authentication and authorization policy][Core policy]
for Registry operations. On a Descriptor read, the Registry MUST return
only information the caller is authorized to read, including inline
properties and Core metadata. Both can disclose participant identities,
network locations and operational information.

Access to a Descriptor does not grant access to linked documents or
permission to invoke an operation. Entity identity and property names
do not establish authenticated origin or ownership.

Linked URLs and Descriptor property values are untrusted input. Before
requesting a linked representation, the Consumer MUST apply the caller's
authorization and outbound request policies. Before using the returned
representation, the Consumer MUST apply the caller's content-validation
policy.

[terms]: #2-notations-and-terminology
[Core]: ../../../core/spec.md
[Core notation]: ../../../core/spec.md#notational-conventions
[Core specversion]: ../../../core/spec.md#specversion-attribute
[Core collections]: ../../../core/spec.md#collections-in-api-view
[Core types]: ../../../core/spec.md#data-types
[Core attributes]: ../../../core/spec.md#attributes
[Core extensions]: ../../../core/spec.md#extensions
[Core documentation]: ../../../core/spec.md#documentation-attribute
[Core policy]: ../../../core/spec.md#implementation-customizations
[Group model]: ../../../core/model.md#groupsstringmodelversion
[Resource model]: ../../../core/model.md#groupsstringresourcesstringmodelversion
[Version attributes]: ../../../core/model.md#groupsstringresourcesstringattributes
[Core wildcard]: ../../../core/model.md#attributesstringname
[Core hasdocument]: ../../../core/model.md#groupsstringresourcesstringhasdocument
[Core maxversions]: ../../../core/model.md#groupsstringresourcesstringmaxversions
[Core setversionid]: ../../../core/model.md#groupsstringresourcesstringsetversionid
[Core ID]: ../../../core/spec.md#singularid-id-attribute
[Core versionid]: ../../../core/spec.md#versionid-attribute
[Core Resource]: ../../../core/spec.md#resource-entity
[Core default Version]: ../../../core/spec.md#default-version-of-a-resource
[Core doc]: ../../../core/spec.md#doc-flag
[Core matchversions]: ../../../core/model.md#attributesstringmatchversions
[Core processing]: ../../../core/spec.md#resource-processing-algorithm
[Core Version]: ../../../core/spec.md#version-entity
[Core filter]: ../../../core/spec.md#filter-flag
[Core dot]: ../../../core/spec.md#dot-notation-in-filters
[Core errors]: ../../../core/spec.md#error-processing
[ID mismatch]: ../../../core/spec.md#mismatched_id
[Invalid attribute]: ../../../core/spec.md#invalid_attribute
[Version mismatch]: ../../../core/spec.md#mismatched_version_attribute
[HTTP metadata]: ../../../core/http.md#resource-metadata-vs-resource-document
[HTTP Resource]: ../../../core/http.md#get-groupsgidresourcesrid
[HTTP Version]: ../../../core/http.md#get-groupsgidresourcesridversionsvid
[HTTP filter]: ../../../core/http.md#filter-flag
[HTTP processing]: ../../../core/http.md#creating-or-updating-entities
[HTTP write]: ../../../core/http.md#patch-and-put-groupsgidresourcesridversionsvid
[HTTP errors]: ../../../core/http.md#error-processing
[HTTP root publication]: ../../../core/http.md#post-
[absolute URI]: https://www.rfc-editor.org/rfc/rfc3986#section-4.3
[URI syntax]: https://www.rfc-editor.org/rfc/rfc3986#section-3
[CE Producer]: https://github.com/cloudevents/spec/blob/71ff3feb715c1b4fec8ef2b7e647ae1fa4b13089/cloudevents/spec.md#producer
[CE Consumer]: https://github.com/cloudevents/spec/blob/71ff3feb715c1b4fec8ef2b7e647ae1fa4b13089/cloudevents/spec.md#consumer
[CE source]: https://github.com/cloudevents/spec/blob/71ff3feb715c1b4fec8ef2b7e647ae1fa4b13089/cloudevents/spec.md#source-1
[CE subject]: https://github.com/cloudevents/spec/blob/71ff3feb715c1b4fec8ef2b7e647ae1fa4b13089/cloudevents/spec.md#subject
[describedby]: https://github.com/cloudevents/spec/blob/71ff3feb715c1b4fec8ef2b7e647ae1fa4b13089/cloudevents/extensions/descriptor.md#describedby
[Descriptor format]: https://github.com/cloudevents/spec/blob/71ff3feb715c1b4fec8ef2b7e647ae1fa4b13089/cloudevents/extensions/descriptor.md#descriptor-document
[CE documentation]: https://github.com/cloudevents/spec/blob/71ff3feb715c1b4fec8ef2b7e647ae1fa4b13089/cloudevents/extensions/descriptor.md#documentation-property
[CE endpoint]: https://github.com/cloudevents/spec/blob/71ff3feb715c1b4fec8ef2b7e647ae1fa4b13089/cloudevents/extensions/descriptor.md#endpoint-property
[CE message]: https://github.com/cloudevents/spec/blob/71ff3feb715c1b4fec8ef2b7e647ae1fa4b13089/cloudevents/extensions/descriptor.md#message-property
[Descriptor guidance]: https://github.com/cloudevents/spec/blob/71ff3feb715c1b4fec8ef2b7e647ae1fa4b13089/cloudevents/extensions/descriptor.md#descriptor-document-guidance
[WoT]: https://github.com/cloudevents/spec/blob/ded5f3472c5b15233865c2a16d71d670b24a7655/cloudevents/extensions/wot.md#wot-descriptor-properties
[WoT selection]: https://github.com/cloudevents/spec/blob/ded5f3472c5b15233865c2a16d71d670b24a7655/cloudevents/extensions/wot.md#description-selection
[WoT selector]: https://github.com/cloudevents/spec/blob/ded5f3472c5b15233865c2a16d71d670b24a7655/cloudevents/extensions/wot.md#affordanceselector
[WoT plan]: https://github.com/cloudevents/spec/blob/ded5f3472c5b15233865c2a16d71d670b24a7655/cloudevents/extensions/wot.md#planurl
[WoT schema]: https://github.com/cloudevents/spec/blob/ded5f3472c5b15233865c2a16d71d670b24a7655/cloudevents/extensions/wot.schema.json
[OPC UA]: https://github.com/cloudevents/spec/blob/abc050420383953faf487fe8e710aec6334e33a8/cloudevents/extensions/opcua.md#opc-ua-descriptor-profile
[OPC UA mapping]: https://github.com/cloudevents/spec/blob/abc050420383953faf487fe8e710aec6334e33a8/cloudevents/extensions/opcua.md#wot-mapping
[OPC UA schema]: https://github.com/cloudevents/spec/blob/abc050420383953faf487fe8e710aec6334e33a8/cloudevents/extensions/opcua.schema.json
[OpenUSD]: https://github.com/cloudevents/spec/blob/81a8b5152624766aef56264dcdc5a570ca55c333/cloudevents/extensions/openusd.md#asset-selection
[OpenUSD schema]: https://github.com/cloudevents/spec/blob/81a8b5152624766aef56264dcdc5a570ca55c333/cloudevents/extensions/openusd.schema.json
