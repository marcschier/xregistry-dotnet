# Descriptor Registry - Design

<!-- words: describedby entityid entitytype GenericRecord -->
<!-- words: OpenUSD opc ua opcua thingdescription usdasset -->
<!-- words: hasdocument matchversions -->

Expose the portable Descriptor fields as native xRegistry Version metadata.
CloudEvents defines the portable representation, and extensions define
properties. xRegistry stores and versions those fields alongside Core metadata.
An ordinary `GET` returns both sets of fields in one metadata object.

This rationale explains the [working draft](../spec.md). It does not add
requirements to the [portable CloudEvents contract][CE].

## 1. Why separate description from the event?

Several messages can use the same participant description, payload schema
and processing configuration. Listing every representation in every event
repeats that configuration and couples the envelope to its inventory.
An independently versioned description lets Consumers retrieve the inputs
selected by the event stream rules.

A catalog has the same need without messages: describe one entity through
several representations. Actor identity remains independent of conversation
roles. Processing descriptions do not become execution traces merely
because several actors use them.

## 2. Extension-owned properties

An extension defines its property at the root and chooses the shape that
fits its inputs. The telemetry example needs one writer identity, so
`opcua` is a single object. A Descriptor can describe several Things, so
`thingdescription` is keyed by name. Extensions define selection rules
where needed.

## 3. Native Version metadata

The Registry uses the same Core IDs in the Version response and in write
processing.

The `descriptor` Resource type sets `hasdocument: false`. Its Version
attributes include `*` of type `any` for otherwise undefined extension
properties. Core governs their names and writes in a Registry, while the
extension governs their values. A static server can publish the same
portable properties without Core metadata.

Core attributes describe the entity on which they appear. The Version's
`documentation` also serves as the event documentation when the Descriptor
is published for events. A single link has to satisfy both definitions.
Epochs, lineage and default-Version selection follow Core.
The Registry applies Core `matchversions` to `entityid`. The Publisher
checks exact identity across retained Versions before publication.
First publication fixes whether the Resource has an entity association
and, if so, its value. Pruning, deletion and updates to all retained
Versions do not release the published Resource URL for reassignment.

## 4. Publication and replay

A Publisher verifies the Version and the REQUIRED linked representations
before making the Descriptor available, including to catalog readers.
A Registry write alone cannot verify linked content. Semantic changes
require a new Version, and changing a published entity association
requires a new Resource.

Replay needs retained Descriptors and retained linked content. A Registry
Version URL alone cannot preserve content at another origin or establish
its authenticity. If a selected historical Version is unavailable, the
Consumer does not substitute another Version.

Metadata writes follow Core replacement and `PATCH` rules. A `PATCH` that
supplies a new `thingdescription` replaces the property rather than merging
its members. A root `null` follows Core deletion or reset semantics.

## 5. Linked representations

One `GET` returns the properties the Consumer needs to identify its inputs.
The Consumer uses the event stream rules to select inputs after checking
the Descriptor response. The Consumer applies access and outbound request
policies before retrieval and checks content before use. Reading the
Descriptor does not grant access to its links or establish that their
contents are unchanged.

## 6. Ownership and limits

The CloudEvents Descriptor Reference extension defines `describedby`, the
portable document, and its `documentation`, `endpoint` and `message`
properties. Other extensions define their own properties, interpretation
rules and JSON Schemas. This draft defines Registry storage, Core writes
and publication stability.

The [OpenUSD working draft](../../openusd/spec.md) provisions artifact
representations; the proposed [CloudEvents OpenUSD extension] defines the
Descriptor's `usdasset` map.

The generated formats describe the Registry model. Avro uses its existing
GenericRecord encoding and integer-width constraints for extensions.

Execution provenance, runtime admission, orchestration, cryptographic
attestation and transitive packaging are separate capabilities. A published
description is not evidence that a message was delivered or processed.

[CE]: https://github.com/cloudevents/spec/blob/71ff3feb715c1b4fec8ef2b7e647ae1fa4b13089/cloudevents/extensions/descriptor.md
[CloudEvents OpenUSD extension]: https://github.com/cloudevents/spec/blob/81a8b5152624766aef56264dcdc5a570ca55c333/cloudevents/extensions/openusd.md#asset-selection
