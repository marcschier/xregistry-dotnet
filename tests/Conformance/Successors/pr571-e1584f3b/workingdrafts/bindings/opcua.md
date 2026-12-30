# xRegistry OPC UA API - Version 1.0-rc4

<!-- words: capabilitiesdatatype capabilitiessnapshotdatatype metadatadatatype numbervaluedatatype origindatatype -->
<!-- words: structuredaccesstype structureddocuments readregistrystate readrequestdatatype readresultdatatype -->
<!-- words: authorizationview -->
<!-- words: writemetadata writerequestdatatype changerequestdatatype mutationresultdatatype iregistryentitytype -->
<!-- words: opensnapshot readsnapshotpart closesnapshot snapshotopenrequestdatatype snapshotopenresultdatatype -->
<!-- words: snapshotreadrequestdatatype snapshotreadresultdatatype snapshotcloseresultdatatype -->

<!-- words: bytestrings compatibilityvalidated firstregistry formatvalidated identifiertype methodid modellingrules namespaces namespaceversion objectid qualifiedname readme referencetype reserializing standalone -->
<!-- words: baseobjecttype federationdeploymenttype getlimits inspectstage inspecttarget nextoffset registryfederation stageid targetxid -->

<!-- words: xregistry addressspace browsename browsenames browsepath -->
<!-- words: browsepaths nodeid nodeids nodeclass typedefinition opc ua -->
<!-- words: filetransfer versionid versionids groupid resourceid registryid -->
<!-- words: xid xids epoch labels createdat modifiedat defaultversionid -->
<!-- words: specversion capabilitiesinfo contenttype mimetype resourceurl -->
<!-- words: hasdocument modelsource capabilitiesoffered statuscode -->
<!-- words: statuscodes attributestype propertytype foldertype filetype -->
<!-- words: registrytype grouptype resourcetype expandednodeid namespaceuri -->
<!-- words: accesslevel addattribute breaklock browsenameduplicated -->
<!-- words: browsenameinvalid browsenext bytestring communicationerror -->
<!-- words: continuationpointinvalid creategroup createresource -->
<!-- words: diagnosticinfo displayname encodinglimitsexceeded -->
<!-- words: enforcecompatibility exitlock expectedepoch externalreference -->
<!-- words: filehandle filternotallowed getorcreategroup getorcreateresource -->
<!-- words: getposition groupnodeid identitychangenotsupported indexrange -->
<!-- words: initlock invalidargument invalidstate lastmodifiedtime -->
<!-- words: callmethodresult lockingservicestype methodinvalid namespace -->
<!-- words: nodeidexists nodeidunknown nodeset notfound notreadable -->
<!-- words: notsupported notwritable opcfoundation opcua outofmemory -->
<!-- words: outofrange registrycapabilitiesdatatype removeattribute -->
<!-- words: renewlock requestfileopen resourcenodeid resourceunavailable -->
<!-- words: securitychecksfailed serveruri serveruriinvalid setposition -->
<!-- words: stickyversions toomanyoperations translatebrowsepathstonodeids -->
<!-- words: typedefinitions typemismatch useraccessdenied useraccesslevel -->
<!-- words: userwritable eventsourceurl txid xregtxid transactionid metaepoch -->
<!-- words: eventnotifier eventtype eventtypes generatesEvent republish -->
<!-- words: monitoreditems modelsource undeprecated reconciliation -->
<!-- words: baseeventtype capabilitiesupdatedeventtype contentfilter -->
<!-- words: createmonitoreditems createsubscription deletemonitoreditems -->
<!-- words: deletesubscriptions eventfilter eventid greaterthan hasnotifier -->
<!-- words: groupcreatedeventtype groupdeletedeventtype -->
<!-- words: groupdeprecatedeventtype groupundeprecatedeventtype -->
<!-- words: groupupdatedeventtype modelsourceupdatedeventtype -->
<!-- words: modelupdatedeventtype monitoreditem oftype -->
<!-- words: registrycreatedeventtype registrydeletedeventtype -->
<!-- words: registryupdatedeventtype resourcecreatedeventtype -->
<!-- words: resourcedeletedeventtype resourcedeprecatedeventtype -->
<!-- words: resourceundeprecatedeventtype resourceupdatedeventtype -->
<!-- words: sourcename sourcenode sourceurl subscribetoevents -->
<!-- words: versioncreatedeventtype versiondeletedeventtype -->
<!-- words: versionupdatedeventtype resourceversionstype -->
<!-- words: assignedversionid incarnation closesession cloudintegration -->
<!-- words: metalabels metacreatedat metamodifiedat correlationid deduplicated -->
<!-- words: opcf eraseexisting monitoringmode maxchunkbytes maxcontrolbytes -->
<!-- words: userwritable modellingrule notexecutable objecttype objecttypes -->
<!-- words: applicationuri applicationuris serverindex serverarray -->
<!-- words: namespacearray namespaceindex namespaceuris registryroot -->
<!-- words: transportprofileuri federationprofiles uatcp uasc uabinary -->
<!-- words: addressspacefiletype namespacemetadatatype namespacefile -->
<!-- words: exportnamespace nsu svu svr remapping reindexed uint int nfc -->
<!-- words: maxbytestringlength sessionclosed sessionidinvalid timeout -->
<!-- words: href objectvaluedatatype parameterstransportprofileuri -->
<!-- words: datavalue endpointdescription federationerror methodids sdk selectedxid -->
<!-- words: abi additionalfields argumentsmissing baseobjecttype collectionname -->
<!-- words: documentkind groupcollectiontype groupfederation groupurl -->
<!-- words: messagesecuritymode metadataresourcetype nocontinuationpoints -->
<!-- words: originuri presentfields registryepoch registrymetadatadatatype -->
<!-- words: registrynodeid registrynumbervaluedatatype registryorigindatatype -->
<!-- words: registryreadrequestdatatype registryreadresultdatatype securechannel -->
<!-- words: signandencrypt snapshotid snapshotlimits targetepoch targetxid -->
<!-- words: typedaccess unauthored xrefs resourcecollectiontype -->
<!-- words: browsable filetypes hascomponent -->
<!-- words: referencetypes referencedescription resultmask securitymodeinsufficient -->
<!-- words: applychanges capabilitiessnapshot closedocument deprecationdatatype -->
<!-- words: extensionobject metacompatibility metadataresource metadefaultversionsticky -->
<!-- words: metadeprecated metareadonly metaxref nativedocuments nativeregistryaccesstype -->
<!-- words: nativesnapshots nativewrite opendocument originregistry readdocument readdocumentpart -->
<!-- words: registrycapabilitiessnapshotdatatype registrynullvaluedatatype -->
<!-- words: registryvaluedatatype stringify uristring writedocument -->
<!-- words: registryuri serializer xregistryeventtype -->

## Abstract

This document describes a native OPC Unified Architecture (OPC UA) binding
for the xRegistry document format and API [specification][xRegistry Core].
Clients use OPC UA operations to discover, read, create, update, delete,
export and federate Registries and their Groups, Resources, Versions,
documents and attributes. Servers report changes as native OPC UA Events.
The binding is a peer of the [HTTP binding][xRegistry HTTP]; it does not
tunnel HTTP or CloudEvents payloads over OPC UA.

**Status:** Unreleased working draft. The xRegistry Core API baseline is
`v1.0-rc4`. Events and transaction IDs use the revision pinned in
[§2](#2-normative-references). The native baseline is OPC 30460-1,
Version 1.0.0 Release Candidate 2 (RC2), an unpublished draft.
[§9.2](#92-event-field-mapping) describes the proposed `TxId` amendment.
Neither draft status constitutes OPC Foundation publication or endorsement.
The public text describes the mapping and federation behavior. Implementing
the exact OPC 30460-1 node model and Method signatures also requires access
to the unpublished RC2 companion draft and its NodeSet.
The [profile guide](#12-opc-30460-1-profiles-informative) summarizes the
governing OPC 30460-1 profiles.
[Section 10](#10-federation) describes federation reads and summarizes the
OPC 30460-5 mapping for OPTIONAL downstream deployment.

## Table of Contents

- [Abstract](#abstract)
- [Table of Contents](#table-of-contents)
- [1. Scope](#1-scope)
  - [1.1. Motivation and Example](#11-motivation-and-example)
- [2. Normative references](#2-normative-references)
- [3. Terms and conventions](#3-terms-and-conventions)
- [4. The OPC UA API access model](#4-the-opc-ua-api-access-model)
  - [4.1. AddressSpace root and service model](#41-addressspace-root-and-service-model)
  - [4.2. Resolving xRegistry `xid`s to OPC UA nodes](#42-resolving-xregistry-xids-to-opc-ua-nodes)
  - [4.3. Entity processing rules](#43-entity-processing-rules)
  - [4.4. OPC UA-specific attribute processing](#44-opc-ua-specific-attribute-processing)
  - [4.5. Method signatures and argument mapping](#45-method-signatures-and-argument-mapping)
    - [4.5.1. Concurrency and locking](#451-concurrency-and-locking)
  - [4.6. Attribute mapping](#46-attribute-mapping)
  - [4.7. Supported operations discovery and pagination](#47-supported-operations-discovery-and-pagination)
- [5. Registry operations](#5-registry-operations)
  - [5.1. Reading the Registry](#51-reading-the-registry)
  - [5.2. Creating and updating the Registry](#52-creating-and-updating-the-registry)
  - [5.3. Exporting the Registry](#53-exporting-the-registry)
  - [5.4. Reading capabilities and model documents](#54-reading-capabilities-and-model-documents)
  - [5.5. Updating capabilities and model-source information](#55-updating-capabilities-and-model-source-information)
  - [5.6. Listing Group collections](#56-listing-group-collections)
  - [5.7. Creating and updating Groups](#57-creating-and-updating-groups)
  - [5.8. Reading a Group](#58-reading-a-group)
  - [5.9. Deleting Groups](#59-deleting-groups)
  - [5.10. Resource metadata and Resource documents](#510-resource-metadata-and-resource-documents)
  - [5.11. Listing Resource collections](#511-listing-resource-collections)
  - [5.12. Creating and updating Resources](#512-creating-and-updating-resources)
  - [5.13. Reading a Resource document](#513-reading-a-resource-document)
    - [5.13.1. FileTransfer read lifecycle](#5131-filetransfer-read-lifecycle)
  - [5.14. Reading and updating Resource metadata](#514-reading-and-updating-resource-metadata)
  - [5.15. Replacing a Resource document](#515-replacing-a-resource-document)
  - [5.16. Deleting Resources](#516-deleting-resources)
  - [5.17. Listing Versions](#517-listing-versions)
  - [5.18. Creating and updating Versions](#518-creating-and-updating-versions)
  - [5.19. Reading a Version](#519-reading-a-version)
  - [5.20. Replacing a Version document](#520-replacing-a-version-document)
  - [5.21. Deleting Versions](#521-deleting-versions)
- [6. Request flags](#6-request-flags)
  - [6.1. Filtering](#61-filtering)
  - [6.2. Ignore processing](#62-ignore-processing)
  - [6.3. Inlining](#63-inlining)
  - [6.4. Sorting](#64-sorting)
  - [6.5. Document and metadata modes](#65-document-and-metadata-modes)
  - [6.6. Pagination and ranges](#66-pagination-and-ranges)
- [7. Value encoding](#7-value-encoding)
- [8. Serialization / export-import](#8-serialization--export-import)
  - [8.1. Native metadata and navigation](#81-native-metadata-and-navigation)
  - [8.2. Core document-view export](#82-core-document-view-export)
- [9. Events](#9-events)
  - [9.1. Native event model and canonical types](#91-native-event-model-and-canonical-types)
  - [9.2. Event field mapping](#92-event-field-mapping)
  - [9.3. Event source URL](#93-event-source-url)
  - [9.4. Interaction and emission rules](#94-interaction-and-emission-rules)
  - [9.5. Event notification topology](#95-event-notification-topology)
  - [9.6. Subscription, discovery and filtering](#96-subscription-discovery-and-filtering)
  - [9.7. Delivery lifetime and replay](#97-delivery-lifetime-and-replay)
- [10. Federation](#10-federation)
  - [10.1. Advertisement and Registry selection](#101-advertisement-and-registry-selection)
  - [10.2. Structured reference resolution](#102-structured-reference-resolution)
  - [10.3. Three distinct reference mechanisms](#103-three-distinct-reference-mechanisms)
  - [10.4. Trust and live consistency](#104-trust-and-live-consistency)
  - [10.5. Namespace export is separate](#105-namespace-export-is-separate)
  - [10.6. OPC UA model alignment](#106-opc-ua-model-alignment)
  - [10.7. Downstream deployment](#107-downstream-deployment)
- [11. Error handling](#11-error-handling)
  - [11.1. Federation resolver outcomes](#111-federation-resolver-outcomes)
- [12. OPC 30460-1 Profiles (Informative)](#12-opc-30460-1-profiles-informative)
- [Annex A — Correspondence to the xRegistry HTTP binding (informative)](#annex-a--correspondence-to-the-xregistry-http-binding-informative)

## 1. Scope

This informative guide summarizes the unpublished OPC 30460-1 RC2 mapping
and distinguishes it from the xRegistry editions in [§2](#2-normative-references).
It does not add OPC UA conformance requirements. The
[deployment mapping](#107-downstream-deployment) applies only to implementations
claiming the OPTIONAL `opcua-deploy/1` profile under xRegistry Federation.
That profile uses the deployment model of OPC 30460-5.

A Client browses the Server's AddressSpace to
find nodes that represent Registries, Groups, Resources and Versions. It
uses OPC UA Services to read attributes and FileTransfer to read document
bytes. [Section 4.1](#41-addressspace-root-and-service-model) describes how
these mechanisms map to xRegistry operations.

The information model distinguishes the following entities:

- A Registry and a Group are folders of concrete `RegistryType` and
  `GroupType` subtypes, respectively.
- For a locally stored, document-backed Resource, the logical Resource and
  each of its exact Versions are distinct
  files of the same concrete `ResourceType` subtype.
- In that local document-backed hierarchy, the logical Resource owns a
  component named `Versions` of a concrete `ResourceVersionsType` subtype
  that contains the Resource's exact Version Objects.

These file roles apply to locally stored, document-backed Resources.
OPC 30460-1's OPTIONAL `MetadataResourceType` is instead a
`BaseObjectType` subtype for a metadata-only Resource with
`hasdocument: false` and `maxversions: 1`. It has no domain file interface.
An unresolved local `xref` or an unmaterialized remote proxy does not
require local Version Objects. Sections 5.10 and 10 describe these cases.

The hierarchy distinguishes a logical Resource from an exact Version even
though both use the same domain file subtype.
Document-bearing Resources expose their bytes through the file interface.
Metadata-only Resources expose metadata without a fabricated domain document.

Clients access these nodes through `Browse`, `BrowseNext`, `Read`, `Write`,
`Call`, `TranslateBrowsePathsToNodeIds` and the FileTransfer Methods
inherited by `ResourceType`. To delete an entity, a Client calls the xRegistry
`Delete(ExpectedEpoch)` Method on the entity's `GroupType`, `ResourceType`,
or `MetadataResourceType` node. [Section 4.3](#43-entity-processing-rules)
identifies the counter checked for each role. Section 10.6 lists the companion
model features used by this binding.

> Annex A provides an informative correspondence with sibling protocol
> bindings. Section 10 defines federation, including references to Registries
> hosted behind other APIs.

This binding is independent of any domain Registry. Domain companion
specifications define subtypes of `RegistryType`, `GroupType` and
`ResourceType` and constrain Group and Resource names. They MAY add domain
Properties or Methods. These specializations do not change the OPC UA API
patterns defined here.

### 1.1. Motivation and Example

A device or industrial service can expose metadata and files in its OPC UA
AddressSpace. An xRegistry consumer can use that interface through this
binding; the device does not need to host an HTTP facade.

For example, a catalog entry can advertise `opc.tcp://ua.example.com:4840`
and Registry root `nsu=urn:example:registry;s=FirstRegistry`.
The resolver selects the endpoint and verifies the root under
[Section 10.1](#101-advertisement-and-registry-selection). The advertisement
can also constrain the expected application with `applicationuri`. The
resolver reads the model and maps
`/documents/main/assets/item/versions/v1` to the corresponding Version node.
It reads metadata through Properties and document bytes through the
FileType Open/Read/Close lifecycle.

The resolver runs either in the consumer or in an API Server exposing a
consumer-facing Registry. When the Server performs resolution, its local
shadow Resource takes precedence at the same path. A missing Version or
document of the shadow does not fall back to the UA source. The shared
[Resource selection rules](../federation/spec.md#local-resources-and-ordered-sources)
define this behavior. Resolution keeps the endpoint, namespace index, Registry
root and XID distinct. OPC 30460-1 and the native mappings
in Sections 4 and 5 determine which operations an implementation can provide.

For native reads, start with
[addressing](#41-addressspace-root-and-service-model),
[model/capabilities](#54-reading-capabilities-and-model-documents),
[Resource ownership](#510-resource-metadata-and-resource-documents) and the
[file lifecycle](#5131-filetransfer-read-lifecycle).
[Federation](#10-federation) adds remote selection and trust.
[Mutation](#451-concurrency-and-locking) and [events](#9-events) have separate
capabilities. Support for native reads establishes neither.

## 2. Normative references

- [xRegistry Core specification, `v1.0-rc4`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md) —
  the Registry, Group, Resource, Version, document, attribute, request-flag,
  operation-processing and error model.
- [xRegistry Events specification, `3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71`](https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/events.md) —
  canonical xRegistry event types, fields and emission rules. The
  [Core transaction ID clause][core-txid] at the same revision governs
  transaction identifiers.
- OPC 30460-1, *OPC UA — xRegistry*, Version 1.0.0 Release Candidate 2
  (RC2), unpublished draft. The mapping refers to companion text blob
  `12dea9a3debc292d8cfb3ba8cfa332d6fb1b7b65` and profile definitions blob
  `89d7bb535ca160e2ba5566bc79a68dde1276873a`, with NodeSet blob
  `8076be8a1980144f7e7cea2c713c7cd55156293e`.
- OPC 30460-5, *xRegistry Part 5: Registry of Registries and Federation*,
  Version 0.1.0 Draft, 2026-12-08 (unpublished). Sections 9 and 10.9
  define the deployment mapping and `FederationDeploymentType`.
- [xRegistry Federation](../federation/spec.md) — common read resolution,
  advertisements, selectors, identity, resolver errors and the shared
  downstream deployment operations.
- [xRegistry Publication](../publication/spec.md) — OPTIONAL
  retained-publication behavior used by §10.4.
- [OPC 10000-3, v1.05.06](https://reference.opcfoundation.org/specs/OPC-10000-3/v1.05.06/) —
  Address Space Model, including URI identities, NodeIds, References and
  TypeDefinitions.
- [OPC 10000-4, v1.05.07](https://reference.opcfoundation.org/specs/OPC-10000-4/v1.05.07/) —
  Services, including `Browse`, `BrowseNext`, `Read`, `Write`, `Call` and
  `TranslateBrowsePathsToNodeIds`, as well as `ExpandedNodeId` and StatusCodes.
- [OPC 10000-5, v1.05.06](https://reference.opcfoundation.org/specs/OPC-10000-5/v1.05.06/) —
  Base Information Model, including namespace metadata and address-space files.
- [OPC 10000-6, v1.05.07](https://reference.opcfoundation.org/specs/OPC-10000-6/v1.05.07/5.1.12) —
  portable QualifiedName, NodeId and ExpandedNodeId string encodings.
- [OPC 10000-20, v1.05.06](https://reference.opcfoundation.org/specs/OPC-10000-20/v1.05.06/4.2) —
  File Transfer, including `FileType` and its `Open`, `Read`, `Write` and
  `Close` Methods.

xRegistry Core and Events are authoritative for xRegistry-specific
requirements. OPC 30460-1 governs their OPC UA representation and processing.
This working draft describes those mappings and identifies the proposed
`TxId` amendment separately (OPCF-Members/OPC30450-CloudIntegration#181,
revision `76edba8a453bd178023233ab6311847c498c661e`). The amendment applies
to a later Part 1 model, not to the pinned RC2 model.
The Method and field summaries in this draft do not replace
the exact native signatures, type and encoding identifiers, or profiles in
OPC 30460-1.
For [downstream deployment](#107-downstream-deployment), xRegistry Federation
defines the shared operations and OPC 30460-5 defines their OPC UA mapping.
Section 9.1 records the draft's mapping of canonical `deprecated` events from
xRegistry Events to distinct OPC UA state-transition EventTypes. See the
[xRegistry primer, `v1.0-rc4`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/primer.md)
for an informative introduction.

## 3. Terms and conventions

The key words "MUST", "MUST NOT", "REQUIRED", "SHALL", "SHALL NOT", "SHOULD",
"SHOULD NOT", "RECOMMENDED", "MAY", and "OPTIONAL" in this document are to be
interpreted as described in [RFC 2119](https://www.rfc-editor.org/rfc/rfc2119).

The cited sources govern conformance. A proposed mapping is not an RC2
requirement. [§10.7](#107-downstream-deployment) specifies the conditions
of a voluntary Federation deployment profile claim.

Client and Server denote the OPC UA roles. The resolver can act as a
Client when accessing another Server.

The [xRegistry Core specification][xRegistry Core] defines Registry, Group,
Resource, Version, document, attributes, collection, `xid`, `self`, `epoch`,
`labels`, model, capabilities, request flags and representation.
[Federation][federation] defines the shared resolver roles and operations.
An `xid` identifies an entity relative to its Registry, for example
`/schemagroups/g1/schemas/s1`. It is not a protocol URL. Clients resolve it
against the selected `RegistryType` root.

The *Information Model* of OPC 30460-1 RC2 and its NodeSet define the
following types, arguments and members. RC2 Annex A governs federation
resolution through `ExpandedNodeId` under
[§10.2](#102-structured-reference-resolution).

The native names include `RegistryType`, `GroupType`,
`ResourceType`, `ResourceVersionsType`, `MetadataResourceType`,
`GroupCollectionType`, `ResourceCollectionType`, `AttributesType`,
`CapabilitiesDataType`,
`RegistryId`, `SpecVersion`, `Capabilities`, `CapabilitiesSnapshot`,
`CapabilitiesInfo`, `CapabilitiesSnapshotDataType`, `Model`,
`GroupId`, `ResourceId`, `VersionId`, `Format`, `ContentType`,
`ExternalReference`, `OriginRegistry`, `ResourceUrl`, `Xid`, `Epoch`, `Name`,
`Description`, `Documentation`, `Labels`, `<Attribute>`, `CreatedAt`,
`ModifiedAt`, `MetaEpoch`, `MetaLabels`, `MetaCreatedAt`, `MetaModifiedAt`,
`MetaXref`, `MetaDefaultVersionSticky`, `MetaReadonly`, `MetaCompatibility`,
`MetaDeprecated`, `DeprecationDataType`, `Versions`, `AssignedVersionId`,
`CreateGroup`, `GetOrCreateGroup`, `CreateResource`, `GetOrCreateResource`,
`AddAttribute`, `RemoveAttribute`, `Delete` and `ExpectedEpoch`.
The event model additionally defines `EventSourceUrl`, `SourceUrl`, `Subject`,
`Changed`, `CorrelationId` and the concrete EventTypes listed in §9.1.
[§9.2](#92-event-field-mapping) distinguishes `CorrelationId` from
the proposed `TxId` field.

This API uses the following OPC UA Services:

- `Browse`, for collection enumeration.
- `BrowseNext`, for continuation points.
- `Read`, for Properties and node metadata.
- `Write`, for writable Properties.
- `Call`, for xRegistry Methods including `Delete` and for the FileTransfer
  Methods that `ResourceType` inherits from `FileType`.
- `TranslateBrowsePathsToNodeIds`, for path resolution.

Pseudo-signatures identify FileTransfer Methods by BrowseName, not numeric
NodeId. A Server can expose those Methods on domain subtypes of `ResourceType`.

## 4. The OPC UA API access model

### 4.1. AddressSpace root and service model

The API operates on an AddressSpace subtree rooted at a selected
`RegistryType` domain subtype instance. That root represents one xRegistry
Registry. Its `GroupCollectionType` folders organize `GroupType` entries.
Each Group owns `ResourceCollectionType` folders that organize logical
`ResourceType` or `MetadataResourceType` entries. For a locally stored,
document-backed Resource, its
`ResourceVersionsType` component named `Versions` contains separate
`ResourceType` children for its exact Versions. A logical Resource and its
Versions use the same domain Resource file subtype. Their hierarchy,
BrowseName and `Xid` permanently distinguish their roles.

OPC 30460-1, *RegistryType* (`sec-registrytype`) and *GroupType*
(`sec-grouptype`), require these collection entry points for Servers
supporting `XREG-Registry`, including for a single or empty collection.
[Section 4.2](#42-resolving-xregistry-xids-to-opc-ua-nodes) summarizes their
placement, and §5.10 describes metadata-only reads. Local xrefs and
unmaterialized proxies follow §10 rather than implying locally stored Versions.

String-valued Property Variables under `Labels` represent labels for
Registries, Groups and exact Versions. Resource Meta labels use `MetaLabels`
on the logical Resource. Typed extension attributes use the native-document
capability or a domain mapping.

The logical Resource's `FileType` interface, delegated Version Properties
and `Labels` use the selected default Version. The logical Resource owns
the authoritative Resource Meta Properties and `MetaLabels`.
[Section 4.6](#46-attribute-mapping) distinguishes `Description` and
`Documentation` from Properties that delegate by default. Selecting a
different default Version changes which Version supplies delegated
values and services future file opens, but no NodeId, `Xid` or deletion
role changes.

```mermaid
flowchart TD
    Registry["Selected Registry: RegistryType; owns Epoch"] --> Groups["documents: GroupCollectionType"]
    Groups --> Group["main: GroupType; owns Epoch"]
    Group --> Resources["assets: ResourceCollectionType"]
    Resources --> Resource["item: logical ResourceType / FileType"]
    Resource --> Meta["Authoritative Meta: MetaEpoch and MetaLabels"]
    Resource --> Selector["Domain-mapped default selection: v1"]
    Resource --> View["Delegated Version Properties, Labels and file view"]
    Resource --> Versions["Versions: ResourceVersionsType"]
    Versions --> V1["v1: exact ResourceType; owns Epoch, Labels and bytes"]
    Versions --> V2["v2: exact ResourceType; owns Epoch, Labels and bytes"]
    Selector -. "selects" .-> V1
    View -. "delegates to selected default" .-> V1
```

Figure 1 (informative) shows ownership and delegation for `item`. Solid
edges show conceptual organization, not OPC UA ReferenceTypes. Dotted
edges show selection and delegation. The Meta
and selection boxes are state on the logical Resource, not additional
Objects or mandatory base Properties. The model defines no separate `Meta`
Object or base `DefaultVersionId` Property. The collection folders carry
the model's plural keys in `CollectionName`; their BrowseNames can differ.
Changing the default affects future
logical opens; already-open handles remain pinned to their exact Version.

This separates xRegistry Core's [Meta entity](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#meta-entity) and
[default Version](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#default-version-of-a-resource) from
the UA file view. [§5.14](#514-reading-and-updating-resource-metadata)
describes updates to each owner. [§10.6](#106-opc-ua-model-alignment)
identifies the versioned domain mappings used here.

xRegistry Core [document-view export](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#doc-flag) serializes this
state without the Resource's delegated Version projection.

A Server MAY expose multiple Registries. Before applying this API, a Client
selects a Registry root by NodeId, BrowsePath, discovery metadata or domain
convention. A federation advertisement supplies the portable `registryroot`
NodeId specified in §10.1. Selecting an endpoint alone does not select a
Registry.

OPC 30460-1, *Communication security* (`sec-read-event-security`), directs
readers to the applicable Method clauses for Registry changes. Those
clauses require `SignAndEncrypt` for the mapped creation, deletion,
attribute update and native-document mutation Methods, and for file `Open`
for writing, `Write` and a committing `Close`.

A Client SHOULD use `Sign` or `SignAndEncrypt` for Registry reads and
event subscriptions. When deployment policy permits, a Server MAY accept
`Browse`, `Read`, FileType `Open` for reading, FileType `Read` and `Close`
on the returned handle, and event subscriptions over `MessageSecurityMode`
`None`. A Client using `None` MUST NOT infer authenticity, integrity or
confidentiality for the returned metadata, document bytes or events.
Roles and Permissions apply independently of the channel mode.

If a local read requires an operation outside the read exception, such as
`BrowseNext` or `TranslateBrowsePathsToNodeIds`, the Client uses a permitted
secured context or reports that it could not complete the read. Partial
results do not establish a complete read. Permission to use `None` for a
local read does not satisfy the authenticated federation checks in
[Section 10.4](#104-trust-and-live-consistency).

The selected root is the API authority for the operation sequence; native
OPC UA access does not use a URL authority. The role-specific identifiers
and `Xid` carry entity identity. The OPC UA Session, endpoint
and NodeIds identify where the entities are currently served. Groups,
logical Resources and exact Version Objects carry their identifiers in
qualified BrowseNames (§4.2). A `MetadataResourceType` Object also has a
`ResourceId` Property ([§5.10](#510-resource-metadata-and-resource-documents)).

In the baseline mapping, the Client browses folders to enumerate
collections. `Browse` supplies the target NodeId. The Client requests
`BrowseName`, `DisplayName`, `NodeClass` and `TypeDefinition` as needed in
the [`resultMask`][ua-browse-resultmask]. It uses the target NodeId to
read any attributes it needs that `Browse` did not return, including values from
the applicable `Labels` or `MetaLabels` container. Writes to writable
Properties change fixed mutable attributes.

The Client uses [FileTransfer](#5131-filetransfer-read-lifecycle) for
document reads and the [native write mappings](#45-method-signatures-and-argument-mapping)
for creation, deletion, label changes and document replacement. It reads
typed extension attributes through `TypedAccess` or a domain mapping.

[Section 11](#11-error-handling) maps unsupported operations, access
denials, targets that cannot be written, invalid input and unresolved
nodes or Properties to their distinct OPC UA StatusCodes.

### 4.2. Resolving xRegistry `xid`s to OPC UA nodes

Clients resolve an entity `xid` from the selected `RegistryType` root using
`Browse`, `TranslateBrowsePathsToNodeIds`, qualified BrowseNames and model
metadata. The table maps those identifiers and operation concepts to native
OPC UA targets. The last column describes the Client's operations.

The `capabilities`, `model`, and export rows describe operations, not entity
XIDs. Common federation requests for `model` and `capabilities` target `/`.
Metadata mode selects an operation rather than another identity. The HTTP
`$details` suffix is not part of an OPC UA NodeId, BrowseName or XID.

| xRegistry target or operation | OPC UA target | Primary OPC UA operation |
|---|---|---|
| `/` | selected `RegistryType` root node | Registry Property reads and browsing of Group collection folders |
| Capabilities | Mandatory `RegistryType.Capabilities` `FileType` component Object and, when supported by the claimed conformance unit, `CapabilitiesSnapshot` Variable | `Open`/`Read`/`Close` for the authoritative complete JSON document. `CapabilitiesSnapshot` provides the canonical typed standard fields; `CapabilitiesInfo` is only a partial convenience view. |
| Offered capabilities | Domain-defined representation under [§5.4](#54-reading-capabilities-and-model-documents) | The Client reads the declared target, for example a domain Property or a section of `Capabilities` JSON. Documentation alone does not provide a machine-readable target. |
| Model | `RegistryType.Model` `FileType` component. The type declares it `Optional`, but `XREG-Registry` requires it. | `Open`/`Read`/`Close` retrieves the effective model. When writable as model source, `Open(mode = 6)`/`Write`/`Close` replaces the document. |
| Model source | Domain-defined model-source representation, if exposed | The Client uses the declared target or reports an unsupported operation for a requested access the mapping does not provide. |
| Export | selected `RegistryType` subtree serialized as an xRegistry document | `Browse` and `Read` on the subtree or an advertised domain export Method or Property |
| `/<GROUPS>` | `GroupCollectionType` folder whose `CollectionName` is `<GROUPS>` | `Browse` for Group entries; creation follows §5.7 |
| `/<GROUPS>/<GID>` | `GroupType` entry in that collection whose qualified BrowseName has Name `<GID>` | Property reads, writes to mutable Properties, browsing Resource collections, or `Delete(ExpectedEpoch)` on the Group |
| `/<GROUPS>/<GID>/<RESOURCES>` | `ResourceCollectionType` folder under the Group whose `CollectionName` is `<RESOURCES>` | `Browse` for `ResourceType` or `MetadataResourceType` entries; creation follows the domain's document-backed or metadata-only contract |
| `/<GROUPS>/<GID>/<RESOURCES>/<RID>` | Logical Resource with `<RID>` as the Name of its qualified BrowseName and, for `MetadataResourceType`, as its `ResourceId` Property | Resource Meta or the delegated default-Version view for document-backed Resources; §5.10 for metadata-only Resources. Deletion uses the entity's `Delete`. |
| Resource metadata for `/<GROUPS>/<GID>/<RESOURCES>/<RID>` | flattened Resource view on the logical `ResourceType` | Access to delegated default-Version Properties and `Labels` and authoritative Resource Meta Properties and `MetaLabels` (§5.14) |
| `/<GROUPS>/<GID>/<RESOURCES>/<RID>/meta` | Resource Meta and default-Version selection state on the logical `ResourceType` | The Client reads `MetaEpoch`, `MetaCreatedAt` and `MetaModifiedAt` and changes only writable Meta state, including `MetaLabels` and domain Meta Properties. |
| `/<GROUPS>/<GID>/<RESOURCES>/<RID>/versions` | logical Resource's `ResourceVersionsType` component named `Versions` | `Browse` for exact Version children |
| `/<GROUPS>/<GID>/<RESOURCES>/<RID>/versions/<VID>` | exact Version under `Versions` with `<VID>` as the Name of the Version's qualified BrowseName | `Open`/`Read`/`Close` for document bytes, metadata Property reads or Version `Delete` |
| Version metadata for `/<GROUPS>/<GID>/<RESOURCES>/<RID>/versions/<VID>` | exact Version metadata view | Property reads and writes and, where supported, `Labels.AddAttribute`/`Labels.RemoveAttribute` |

The delegated metadata, Meta and `Versions` rows describe document-backed
Resources. Metadata-only domains use their declared metadata and sole-Version
projection under §5.10; proxies and local xrefs follow §10.

The offered-capabilities and model-source rows depend on the targets
described in [§5.4](#54-reading-capabilities-and-model-documents).
The Client does not substitute offered capabilities for the enabled view
or the effective model for its source.

The effective model declares the collection keys `<GROUPS>` and
`<RESOURCES>`. Under OPC 30460-1's *RegistryType* and *GroupType* clauses,
a Server supporting `XREG-Registry` MUST expose a `GroupCollectionType`
folder or subtype per supported Group collection and a
`ResourceCollectionType` folder or subtype per supported Resource collection
of each Group, including empty collections. The companion's
*Group and Resource collection layout* (`sec-group-collection-layout`)
maps each folder's `CollectionName` to its exact plural model key.
Its declared or discovered qualified BrowseName selects the UA folder;
it need not have the same spelling as that key. Clients MUST resolve the
namespace URI through the Session's `NamespaceArray` before using it.

The companion's *GroupCollectionType* (`sec-groupcollectiontype`) and
*ResourceCollectionType* (`sec-resourcecollectiontype`) clauses govern
the browse path. The owner uses `Organizes` or the domain's declared forward
hierarchical Reference to the collection folder; the folder uses `Organizes`
to its entries. Direct hierarchical shortcuts from owner to entry are
not allowed.
The Server MUST let a Client authorized to read an entry's identity browse
the owning path and read `CollectionName`. Policy MAY hide a collection
if the Client cannot see any entries.
Hiding it from a caller does not remove the folder from the AddressSpace.

Under RC2 *RegistryType*, *GroupType*, *ResourceType* and
*ResourceVersionsType*, these base ObjectTypes are abstract. The Server
uses a concrete `RegistryType` subtype for the root. All of the following
rules apply to the indicated roles:

- Each Group MUST instantiate a concrete `GroupType` subtype.
- Under the document-backed contract, a logical Resource and its exact
  Versions MUST use the same concrete `ResourceType` subtype.
  See [§12](#12-opc-30460-1-profiles-informative) for the
  applicable OPC 30460-1 profiles.
- A locally stored, non-xref document Resource MUST own a
  component of a concrete `ResourceVersionsType` subtype with BrowseName
  `Versions`.
- Collection-qualified identity MUST preserve the collection key and
  entry identifier as a pair. `CollectionName` is on the folder, not its
  entries. A collection folder is not an entity and has no XID or epoch.
- A domain using `XREG-MetadataResource` MUST use `MetadataResourceType`
  or a subtype under the selected Group. Its read-only `Metadata` file
  represents metadata, not domain document bytes. For its sole-Version
  contract and the alternative domain-only metadata mapping, see
  [§5.10](#510-resource-metadata-and-resource-documents).

Under RC2 *Source identity and BrowseNames* (`sec-source-identity`), the
Server MUST set the Name component of an xRegistry-qualified BrowseName
to `GroupId` for a Group, `ResourceId` for a logical Resource and
`VersionId` for an exact Version.
Groups, document-backed logical Resources and exact Version Objects do
not expose separate Properties for those identifiers.
On a document-backed logical Resource, the `VersionId`
Property reports the selected default, not the identity of the logical
Resource. The local `XREG-Resource` requirements in
[§12](#12-opc-30460-1-profiles-informative) distinguish those two identifiers.
Updating the default uses the domain mechanism in
[§5.14](#514-reading-and-updating-resource-metadata).
For `MetadataResourceType`, the Server exposes `ResourceId` and sets the
Name component of the xRegistry-qualified BrowseName to that same value.
The OPTIONAL `VersionId` Property identifies the sole metadata Version
(RC2 *MetadataResourceType*, `sec-metadataresourcetype`).
To obtain a document-backed Resource ID from an exact Version, a Client
follows inverse `Organizes` to `Versions`, then inverse `HasComponent` to
the logical Resource, and reads its qualified BrowseName. It MUST verify
the xRegistry namespace URI before interpreting either identifier.
Under RC2 *IRegistryEntityType*, if the `Name` Property is present, the
Server sets the `Text` of `DisplayName` to its value. Otherwise, the Server
uses the entity's identifier, including `RegistryId` for the Registry.

A `<GROUP>id` or `<RESOURCE>id` is a symbolic identifier constructed from the
entity's domain source identity, never from a document. OPC 30460-1 specifies
the entity-identifier construction that makes these identifiers readable and
safe in a URL, on a command line and as a file name.

When the [requested fields](#41-addressspace-root-and-service-model) are
available in a [ReferenceDescription][ua-reference], a Client can use them
to select entities and render a list without a `Read` for each candidate.
Filters on a dynamic label value or
another attribute absent from the result require reads of the applicable
`Labels` or `MetaLabels` container or Properties.

The base model does not require an OPC UA Property for xRegistry `self`.
Serialization derives it from the entity's position in the returned document
or a defined Core API URL under §8.1. A Registry-root NodeId plus `Xid`
selects a native entity; that pair is not itself a Core `self` URL.

`Xid` MUST be the Registry-relative path of the Registry, Group, Resource
or Version. The logical Resource `Xid` is the Resource path.
Each exact Version `Xid` is that Resource `Xid` followed by
`/versions/<VID>`. An `Xid` MUST NOT be a content fingerprint, digest or other
document-derived identifier. A Server MAY use content identity for internal
lookup, caching or deduplication, but that optimization MUST NOT change `Xid`,
`Subject`, `ResourceId`, `VersionId` or AddressSpace placement.

Resource denotes the generic xRegistry entity kind. Each domain model
declares its own `<RESOURCES>` collection and `<RESOURCE>` singular names.
This binding does not require a literal `resources` path segment.

Document-backed Servers MUST preserve the distinct Resource/Version
hierarchy. A missing `Versions` component MUST NOT cause a Client to treat
Group children as exact Versions. The Client instead applies the declared
metadata-only, local-xref or remote-proxy contract, or reports an unsupported
mapping. It MUST NOT guess a different hierarchy from missing nodes.

### 4.3. Entity processing rules

The Client selects the read operation by view:

- For a collection, the Client browses the collection folder.
- For entity metadata, it reads the entity Properties. For labels it
  browses and reads `Labels`, or `MetaLabels` on the logical Resource for
  Resource Meta.
- For a Resource document, it calls `Open`, `Read` and `Close` on the
  delegated default-Version view.
- For an exact Version document, it calls those Methods on that Version.

Core's [Resource processing](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#resource-processing-algorithm)
governs full replacement and partial updates. A full replacement targets the
entity node or its creation parent. The Server updates an existing entity.
For an absent entity, it creates a `GroupType` folder or atomically creates
a logical Resource and its first exact Version. This structure-only
creation does not make later Writes and FileTransfer Calls one atomic
replacement. A Client requiring atomic replacement uses a supported
atomic entity operation.

A structural create that is committed separately from later writes MUST
leave an independently admissible initial Core state before the new
entities become visible. This includes any data REQUIRED by the effective
model. An empty document is valid only if the model admits it. If the
Server cannot establish a valid initial state separately, it MUST use a
supported atomic creation mapping or reject the create before visibility.

For mutable Properties and entries in `Labels` or Resource Meta
`MetaLabels`, the treatment of omissions follows the Core HTTP binding's
[replacement and partial-update rules](https://github.com/xregistry/spec/blob/v1.0-rc4/core/http.md#creating-or-updating-entities).
In a full replacement, the Server interprets an omission as a request to
delete the corresponding attribute. Core's
[default and reset rules](https://github.com/xregistry/spec/blob/v1.0-rc4/core/http.md#adherence-to-http-standards)
govern when the Server resets a value instead. In a partial update, the
Server leaves omitted attributes unchanged unless an applicable Core or
server-managed rule changes them as a consequence of the update.

For a partial update, the Server applies changes only to explicitly named
mutable attributes. In a representation that supports Core null processing,
a null value requests removal or the attribute-specific reset defined by
xRegistry Core. A Client uses a supported native or domain removal operation
where applicable rather than assuming that a plain `Write` can express
removal for a typed Property.
Clients write writable Properties and use `Labels.AddAttribute` or
`Labels.RemoveAttribute` only for string-valued labels. Resource Meta labels
use the corresponding Methods on `MetaLabels` with `ExpectedEpoch` matched
against `MetaEpoch`. Typed extension values do not pass through
`AttributesType`. The Client uses a supported structured Method for Group
or metadata-only Resource updates and a domain mapping for other targets.
The Client checks the Service, operation and any embedded result under
[§4.5](#45-method-signatures-and-argument-mapping).

The Client MUST NOT patch arbitrary bytes inside a Resource document.
Document changes replace the complete byte stream.

Collection processing creates or updates child entities under the collection's
parent. The preferred Client sequence is:

1. The Client creates or resolves Groups with `GetOrCreateGroup` on
   `RegistryType` and Resources or Versions with `GetOrCreateResource`
   on `GroupType`.
   The unqualified calls apply only under the collection constraints in
   [§5.7](#57-creating-and-updating-groups) and
   [§5.12](#512-creating-and-updating-resources).
   It uses `CreateGroup` and `CreateResource` for strict creation, when an
   existing entity is an error.
2. The Client retains the exact Version NodeId, `AssignedVersionId` and
   any requested handle returned by the Resource Methods. It discovers
   the logical Resource separately under the Group.
3. The Client applies remaining supported changes to mutable Properties,
   `Labels`, `MetaLabels` or document bytes. For a newly created entity,
   these changes follow the commit of an admissible initial state.

If processing an atomic mapped Core request fails, including while
constructing its response, the Server MUST undo that request's effects
under [Core's Error Processing rules](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#error-processing).
The rollback does not undo separate creates, Property Writes or
FileTransfer Calls that already committed. A lost reply does not
establish rollback. The Server validates
the complete resulting entity before committing a `WriteMetadata` or
`ApplyChanges` operation on a Group or metadata-only Resource.
An implementation MUST reject a request for an atomic entity operation it
cannot provide. It MUST NOT advertise a weaker equivalent. Atomicity
across separate entities follows xRegistry Core and the declared batch contract.

For an operation that targets only nested collection entries, the Server
MUST process only those entries under
[Core's nested collection rules](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#updating-nested-registry-collections).
The Server MUST NOT apply client-supplied changes to the owning entity's
Properties. It updates membership counters and timestamps as specified
below.

To [delete an entity](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#deleting-entities), the Client calls
`Delete(ExpectedEpoch: UInt32)` on its `GroupType`, `ResourceType` or
`MetadataResourceType` node. For a nonzero `ExpectedEpoch`, the Server
checks the following counter for the target role:

- Group: the Group's `Epoch`.
- Document-backed logical Resource: the logical Resource's `MetaEpoch`.
- Exact Version: that Version's `Epoch`.
- Metadata-only Resource: that Resource's metadata `Epoch`.

On success, the Server removes the selected entity and the nodes it owns.
The Server does not delete targets reached through `MetaXref`,
`ExternalReference` or other non-owning references. The Client applies the
[deletion guards in §4.5.1](#451-concurrency-and-locking) to every delete,
including a request to compare against exactly zero.

Separate `Delete(ExpectedEpoch)` Calls on selected children are independent
deletes. Placing several Calls in one `Call` Service request does not make
them atomic. A single Core collection delete requires a documented atomic
mapping that rejects the entire request if any check fails. If no such
mapping is supported, the Client MUST report the Core operation as
unsupported rather than substitute independent deletes.

For attributes in an entity representation, the Server applies
[Core's read-only rules](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#attributes).
For a direct [Variable `Write`][ua-write-status], the Server reports
`Bad_NotWritable` if the Variable does not permit writing and
`Bad_UserAccessDenied` if the user lacks permission. The Server reports
`Bad_InvalidArgument` for the Group and Resource identifier conflicts
specified in [§5.7](#57-creating-and-updating-groups) and
[§5.12](#512-creating-and-updating-resources). Other identifier errors
follow the applicable operation's result contract.

For each successful update, the Server increments the affected entity's
epoch once, even when the supplied values equal the committed values or no
attributes are supplied. An `ApplyChanges` Call with an empty `Changes`
array is an update. The Server does not increment an epoch for a lookup that
returns an existing entity without updating it, including an unchanged
get-or-create result.

When the Server adds or removes a child entity, it increments the direct
parent's `Epoch` and updates that parent's `ModifiedAt`. When adding or
removing a Version, the Server instead changes the Resource's Version
collection, increments its `MetaEpoch` and updates its `MetaModifiedAt`.
The Server does not update the parent when it updates only an existing
child. In an atomic operation that changes several direct children, the
Server increments the existing owner's applicable counter once, not once
per child. It still increments the counter once if that same committed
update changes the parent's own attributes. It increments the counter for
each separate committed update, even when their events coalesce in one
interaction. A domain supporting multiple successful `Write` entries for
one entity MUST document their grouping into committed updates; the event
boundary alone does not determine the counter advance.

For a Version update, the Server increments the Version's `Epoch` and
updates its `ModifiedAt`. An update to an existing Version alone does not
change Resource Meta. For a Resource Meta update, the Server increments
`MetaEpoch` and updates `MetaModifiedAt` without changing a Version's
counters. When it changes only the selected default, the Server updates
Resource Meta and leaves both Version counters unchanged.

Before committing an update to an existing entity, the Server MUST compare
a supplied non-null document `epoch` with that entity's committed epoch,
unless the operation supports and applies xRegistry Core's `ignore=epoch`
option. When ignored, the field is neither validated as an epoch nor
compared, without bypassing decoding, other validation or `ExpectedEpoch`.
Otherwise its exact mathematical value MUST be an integer in the UInt32
range equal to the committed epoch; `1`, `1.0` and `1e0` compare equally.
The Server MUST reject the operation without changing state if the checked
document `epoch` is invalid or differs from the committed epoch. For
either numeric failure, `WriteMetadata` reports a Bad `Result.StatusCode`
under [§4.5](#45-method-signatures-and-argument-mapping). RC2
*WriteMetadata* (`sec-nativeregistryaccesstype-writedocument`) does not
specify a single Bad code for this check. A valid mismatch corresponds to Core
[`mismatched_epoch`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#mismatched_epoch).
An absent or null document `epoch` does not supply a precondition. The
Server ignores a document `epoch` on creation. This check is independent
of an operation's `ExpectedEpoch` argument: `ExpectedEpoch = 0` disables that
comparison, while a document `epoch` of zero is compared as a value.

Core's
[`createdat`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#createdat-attribute)
and
[`modifiedat`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#modifiedat-attribute)
rules govern omitted and null timestamp inputs. When the supported
representation accepts `createdat`, a supplied value replaces the existing
value; a supplied null selects the request's current time. If `createdat`
is absent, an update retains `createdat` and creation uses the request's
current time. The Server uses a supplied non-null `modifiedat` when it
differs from the existing value. If `modifiedat` is absent, null, or equal
to the existing value, the Server uses the request's current time.

Under OPC 30460-1 RC2, *IRegistryEntityType* (`sec-iregistryentitytype`),
the Server MUST reject the operation without committing a change if it
cannot represent a supplied timestamp exactly within its documented
limits. When assigning the current time in an atomic request, the Server
MUST use the same time for all such assignments. The Server MUST return
timestamps in UTC. `createdat` can be earlier than, equal to, or later
than `modifiedat`. The current time can equal or precede the previous
`modifiedat`.

On creation, the Server MUST initialize the applicable `CreatedAt`,
`ModifiedAt`, `Epoch`, `MetaCreatedAt`, `MetaModifiedAt`, `MetaEpoch`, `Xid`
and role-specific identifiers under xRegistry Core and OPC 30460-1.

### 4.4. OPC UA-specific attribute processing

OPC UA represents fixed metadata as typed Property Values: strings use
`String`, timestamps use `DateTime`, `ExternalReference` uses
`ExpandedNodeId`, and `Epoch` and `MetaEpoch` use `UInt32`. The xRegistry
`labels` are string-valued Property Variables under `Labels`, or under
`MetaLabels` for Resource Meta. Extension attributes are not labels: a native
document view preserves their JSON kinds and values using the generic
`Variant` encoding or a named record, while a domain mapping uses its
declared UA DataTypes. In either mapping, the Server MUST NOT convert
typed values to strings to fit an `AttributesType` container.

Under OPC 30460-1, *Epochs* (`sec-entity-epochs`), `Epoch` and `MetaEpoch`
range from 0 through 4,294,967,295. The Server MUST check every counter
that an atomic update would increment. If any is at the maximum, the
Server MUST reject that update with `Bad_OutOfRange`, commit none of its
changes and emit no event for it. This failure does not roll back
independently committed operations in the same `Write` request.
A counter MUST NOT wrap, reset or saturate.

For a document-backed Resource read, Clients obtain metadata from the
logical Resource's delegated Version Properties and authoritative Resource
Meta Properties. For an exact Version, they read that Version Object's
metadata. A Server MAY combine these reads in a domain Method. The
interoperable baseline uses separate `Open`, `Read`, and `Close` operations
for document bytes and Browse and Read operations for metadata.

To select a Resource or Version metadata view, a Client Reads or Writes
Properties instead of file content. This choice does not merge the distinct
Resource and Version NodeIds.

The xRegistry `contenttype` attribute maps to `ContentType`, not `MimeType`.
The inherited `FileType` Property `MimeType` MAY mirror `ContentType` for
generic FileTransfer Clients. If both are present, `ContentType` represents
the xRegistry attribute; `MimeType` is the FileTransfer media hint.

### 4.5. Method signatures and argument mapping

The creation and mutation Method signatures used by this API are:

- The domain-named `CreateGroup`, `GetOrCreateGroup`, `CreateResource` and
  `GetOrCreateResource` Methods defined by the xRegistry base model.
- The `Delete` Method on `GroupType`, `ResourceType`, and
  `MetadataResourceType`.
- The `AddAttribute` and `RemoveAttribute` Methods on `AttributesType`.
- The structured document Methods on `StructuredAccessType` as
  defined by OPC 30460-1.
- The inherited `Open` / `Read` / `Write` / `Close` Methods of `ResourceType`,
  whose exact argument definitions are normative in OPC 10000-20.

The unqualified creation signatures below apply only within the
collection constraints in [§5.7](#57-creating-and-updating-groups) and
[§5.12](#512-creating-and-updating-resources).

| xRegistry action | OPC UA Method or Service | Argument mapping |
|---|---|---|
| Create Group | `RegistryType.CreateGroup(GroupId) -> (GroupNodeId)` | The Server creates and initializes the Group identified by `GroupId`. If it already exists, the Server returns a Bad Call status without creating a Group. |
| Get or create Group | `RegistryType.GetOrCreateGroup(GroupId) -> (GroupNodeId, Created)` | The Server returns the existing Group identified by `GroupId` unchanged with `Created = false` or creates, initializes and returns a new Group with `Created = true`. |
| Create Resource or Version | `GroupType.CreateResource(ResourceId, VersionId, RequestFileOpen) -> (ResourceNodeId, AssignedVersionId, FileHandle)` | A Version is identified by `(ResourceId, VersionId)`. A new `ResourceId` atomically creates the logical Resource, `Versions` container and first exact Version, while an existing `ResourceId` with a new `VersionId` creates only an exact Version under `Versions`. An empty input `VersionId` lets the Server assign `AssignedVersionId`. `ResourceNodeId` identifies the exact Version NodeId. On success, `RequestFileOpen = true` yields a write handle for that Version. The Server returns `Bad_NodeIdExists` if that exact pair already exists. See [§5.12](#512-creating-and-updating-resources) for write-open failures. |
| Get or create Resource or Version | `GroupType.GetOrCreateResource(ResourceId, VersionId, RequestFileOpen) -> (ResourceNodeId, AssignedVersionId, FileHandle, Created)` | An explicit `VersionId` identifies the exact Version within the Resource selected by `ResourceId`. An empty `VersionId` selects a usable default on an existing Resource or creates the first Version on a new one. `ResourceNodeId` and `AssignedVersionId` identify the exact Version. On success, `RequestFileOpen = true` yields a write handle for that Version. See [§5.12](#512-creating-and-updating-resources) for default selection and write-open failures. |
| Delete Group, Resource or Version | `Delete(ExpectedEpoch: UInt32)` on the selected entity | The Server applies the [deletion guards in §4.5.1](#451-concurrency-and-locking) to the [counter in §4.3](#43-entity-processing-rules). Zero disables only the epoch comparison. The Method has no output arguments. |
| Read document | `ResourceType.Open(mode)` -> `Read(fileHandle, length)` -> `Close(fileHandle)` | The Client opens for reading, applies Server and caller limits, and uses reliable `Size` or EOF under [§5.13.1](#5131-filetransfer-read-lifecycle). |
| Replace document | `ResourceType.Open(mode = 6)` -> `Write(fileHandle, data)` -> `Close(fileHandle)` | The Client targets an exact Version or an eligible logical file. [§4.5.1](#451-concurrency-and-locking) describes the write conditions, staging and atomic commit on `Close`. |
| Read metadata | `Read` Service on Properties | Property BrowseNames map to xRegistry attribute names by the tables in this document and the domain model |
| Replace scalar metadata | `Write` Service on Properties | The Client uses the DataType declared for the Property by RC2 or the domain subtype. |
| Add/update an entity label | `Labels.AddAttribute(Key: String, Value: String, ExpectedEpoch: UInt32)` | The Server uses the owning entity's `Epoch` and `ModifiedAt`. Delegated `Labels` use the selected default Version's fields. See [§4.5.1](#451-concurrency-and-locking) for eligible owners and preconditions. |
| Remove an entity label | `Labels.RemoveAttribute(Key: String, ExpectedEpoch: UInt32)` | The Server uses the same owner, counters and preconditions as for `Labels.AddAttribute`. |
| Add/update Resource Meta label | `MetaLabels.AddAttribute(Key: String, Value: String, ExpectedEpoch: UInt32)` | The Server uses the logical Resource's `MetaEpoch` and `MetaModifiedAt` under [§4.5.1](#451-concurrency-and-locking). |
| Remove Resource Meta label | `MetaLabels.RemoveAttribute(Key: String, ExpectedEpoch: UInt32)` | The Server uses the same owner, counters and preconditions as for `MetaLabels.AddAttribute`. |
| Read typed extension attributes | `TypedAccess.ReadRegistryState(Request: ReadRequestDataType) -> ReadResultDataType` | The Client reads a named record or paged generic view. Values do not pass through string-valued `AttributesType` labels. |
| Create, replace or update typed metadata | `TypedAccess.WriteMetadata(Request: WriteRequestDataType)` or `TypedAccess.ApplyChanges(Request: ChangeRequestDataType)` -> `MutationResultDataType` | The base Methods target a Group or a metadata-only Resource. `WriteMetadata` registers or replaces the record; `ApplyChanges` applies an ordered set of changes atomically. |

When either Resource creation Method creates a new logical Resource,
the Server commits that Resource and its first Version atomically before
returning. It creates `Versions` and initializes the two entities' `Xid`
values, epochs and timestamps under the initial-state rule in
[§4.3](#43-entity-processing-rules).

The returned NodeId identifies the exact Version, not the logical Resource.
The Client finds the logical Resource by the Name component of its qualified
BrowseName in the selected Resource collection. A writable `FileHandle`
does not defer this structural commit or merge it with a later file write.

The base model places `CreateGroup` and `GetOrCreateGroup` on `RegistryType`
and `CreateResource` and `GetOrCreateResource` on `GroupType`. These are the
base API's create operations. It defines `AddAttribute` / `RemoveAttribute`
on `AttributesType`.

Registries, Groups and exact Versions MAY expose `Labels`. Resource Meta
owns `MetaLabels`, which is authoritative on the logical Resource. Clients
call attribute Methods on the container that owns the attribute.

A Server supporting `XREG-StructuredDocuments` exposes the Registry's
`TypedAccess` component of `StructuredAccessType`. `XREG-NativeWrite`
adds the mutation Methods. OPC 30460-1 defines the Method
signatures and results in its *StructuredAccessType* clause
(`sec-nativeregistryaccesstype`). The base Methods access Registry state
as OPC UA values. They neither fetch referenced domain payloads nor
replace the raw `Capabilities` and `Model` FileType interfaces.

`ReadRegistryState` accepts `ReadRequestDataType` and returns
`ReadResultDataType`. `DocumentKind` chooses metadata, effective model
or capabilities; `TargetXid` identifies the metadata target. For Registry
metadata, an empty `TargetXid` or `/` selects the root. For the effective
model or capabilities, `TargetXid` is empty. `View` selects a generic
root page (`0`) or a complete named record (`1`). The result carries the
selected committed epoch: the Registry's `Epoch` for its own metadata,
model and capabilities, `MetaEpoch` for a logical document-backed
Resource, and the entity's `Epoch` for a Group, exact Version or
metadata-only Resource. The Server cannot use the Registry's epoch as
a substitute for a missing target epoch.

`WriteMetadata` registers or replaces a Group or metadata-only Resource.
`ApplyChanges` updates one such entity. Both require the exact
`Request.TargetXid`. The Server compares a nonzero `Request.ExpectedEpoch`
with that entity's committed `Epoch`, independently of the document
[precondition in §4.3](#43-entity-processing-rules). If the committed epoch
is unavailable or differs, the Server reports `Bad_InvalidState`. That
status also applies if `WriteMetadata` would otherwise create the target
with a nonzero guard. Zero disables only the argument comparison.
Other mutation targets, including Registry metadata,
capabilities and document-backed Resource Meta, need a documented
mapping beyond the base structured Methods.

Native records preserve authored presence through `PresentFields`, and
unknown members through `AdditionalFields`. An absent member differs from
explicit null, false or an empty collection. Generic numbers retain their
exact coefficient and exponent rather than rounding through Double.
`ApplyChanges` uses native member and array path elements. A `Set` with a
null Variant stores an explicit null where the source field allows it.
A `Remove` uses a null Variant
as its unused value and deletes the member or array element. Native
identity comparison under RC2 `sec-native-identity` distinguishes numeric
representations such as `1`, `1.0` and `1e0` even though they compare
equally as epoch preconditions. Comparing the fields does not suppress a
successful update or its epoch increment. The Server MAY
retain an unchanged raw representation when document values have not
changed. An empty `ApplyChanges` array is an update.
Raw FileType access preserves committed document bytes, and native reads
MUST NOT rewrite raw documents.

Native continuation tokens bind the selection, retained document state and
authorization view. That retained state is distinct from an exposed entity
epoch: updating an existing child can change an aggregate document without
incrementing its parent epoch. A Client MUST NOT treat a partial named record
as a complete document.
For documents that cannot fit in one response, including one oversized
nested value, complete native access uses `OpenSnapshot`,
`ReadSnapshotPart` and `CloseSnapshot`. `OpenSnapshot` accepts
`SnapshotOpenRequestDataType` and returns `SnapshotOpenResultDataType`,
including `SnapshotId`, `TargetEpoch` and `RegistryEpoch` on success.
For `OpenSnapshot`, a nonzero `Request.ExpectedEpoch` guards the selected
committed epoch. The Server reports `Bad_InvalidState` on a mismatch or
if the existing target's epoch is unavailable. If a mismatch coincides
with exhausted snapshot capacity, RC2 also permits `Bad_ResourceUnavailable`.
`ReadSnapshotPart` accepts `SnapshotReadRequestDataType` and returns
`SnapshotReadResultDataType`. It traverses native fields or array
indexes and reads bounded ranges under `SnapshotLimits`. `CloseSnapshot`
takes the `ByteString` snapshot ID and returns `SnapshotCloseResultDataType`.
Clients MUST check each result, use positive item/byte limits and release
the snapshot when finished. Under the RC2 *OpenSnapshot* clause
(`sec-nativeregistryaccesstype-opendocument`), if the caller's
*AuthorizationView* changes, the Server invalidates that caller's
snapshots before returning another value from them.
Under OPC 30460-1 RC2, the Server reports `Bad_InvalidState` for an invalid
snapshot ID in *ReadSnapshotPart*
(`sec-nativeregistryaccesstype-readdocumentpart`) or *CloseSnapshot*
(`sec-nativeregistryaccesstype-closedocument`). That code
also applies to an invalid continuation point in `ReadSnapshotPart`.
*OpenSnapshot* (`sec-nativeregistryaccesstype-opendocument`) and
*ReadSnapshotPart* define snapshot capacity and encoding limit outcomes,
including the fallback when a failure result cannot be encoded. This
pinned native view is not a retained publication or a snapshot of remote
providers or domain file bytes.

Under [Part 4 `Call` parameters][ua-call] and RC2 *Call and operation
status* (`sec-native-status`), the Client checks the Service result first,
then the individual operation result. For a Method, the Client MUST check
`CallMethodResult.StatusCode` before using output arguments. A Good Call
does not establish that the Registry operation succeeded. For a structured
result containing `StatusCode` and `Issues`, the Client MUST then check
`Result.StatusCode` before using result data.
After a structured-result Method accepts a well-typed invocation, the
Server reports an operation failure in `Result.StatusCode` with a Good
`CallMethodResult.StatusCode` if it can encode the failed result within
the applicable limits. Otherwise it reports the applicable Service or
Call failure without a usable result. An invalid combination of decoded
selectors is an operation error, not an input-argument type error. A failed
result MUST contain at least one issue, and its first issue MUST have the
same StatusCode as the result. A Bad mutation result guarantees that no state
change was committed.

For an initial `ReadRegistryState`, `OpenSnapshot`, `WriteMetadata` or
`ApplyChanges` with valid selectors, the Server reports
`Bad_UserAccessDenied` if the caller cannot learn whether the target exists.
This check precedes state-dependent failures. Neither the result nor its
diagnostics discloses whether the target exists (RC2
`sec-native-operation-failures`).

For an otherwise authorized `ApplyChanges`, the Server reports
`Bad_InvalidArgument` for a missing parent, direct `Set` or `Remove` of an
epoch, removal of an absent member, an out-of-bounds array index or a
non-null value for `Remove`. It does not create intermediate members,
commit any changes or advance the epoch. RC2 *ApplyChanges*
(`sec-nativeregistryaccesstype-applychanges`) defines these result codes.
For `WriteMetadata` with valid selectors, if a decoded record error listed
under `Bad_InvalidArgument` coincides with a mismatched nonzero
`Request.ExpectedEpoch`, RC2 permits `Bad_InvalidArgument` or
`Bad_InvalidState`. The Server commits nothing in either case.

Failure to receive a usable response does not establish that a dispatched
mutation failed before commit. Before repeating a non-idempotent request
after a communication or response-encoding failure, the Client MUST
reconcile the committed state.

Every `ExpectedEpoch` argument in the declared label and Delete signatures
is REQUIRED. A Client supplies `0` when it does not request the comparison;
xRegistry Core's omission of an epoch precondition does not omit a UA Method
argument.

The base API does not define move or copy. Where permitted, an
implementation can model them by re-creating an entity and deleting the
original.

#### 4.5.1. Concurrency and locking

OPC 30460-1 RC2, *Default Version* (`sec-resourcetype-default-version`),
binds a logical Resource's file handle to the exact Version selected at
`Open`. [OPC 10000-20 §4.2.2](https://reference.opcfoundation.org/specs/OPC-10000-20/v1.05.06/4.2.2)
defines contention for an open file. When a logical Resource `Open` and
an exact-Version `Open` target the same Version, both access the same
file and follow the same contention rules. The Server returns
`Bad_NotWritable` for a write `Open` on an already-open file. It returns
`Bad_NotReadable` for a read `Open` on a file open for writing. Clients
use the exact Version's `Epoch` to observe committed content changes.

OPC 30460-1 RC2, *AttributesType* (`sec-attributestype`), defines the
owner and epoch for `AddAttribute` and `RemoveAttribute`:

- For `Labels` on a Registry, Group, exact Version or metadata-only
  Resource, the Server uses the owning entity's `Epoch` and `ModifiedAt`.
  A metadata-only Resource exposes these Methods only if the domain
  model explicitly supports them and the Resource exposes `Epoch`.
- For delegated `Labels` on a document-backed logical Resource, the
  Server uses the selected default Version's `Epoch` and `ModifiedAt`.
- For `MetaLabels` on a document-backed logical Resource, the Server
  uses that Resource's `MetaEpoch` and `MetaModifiedAt`.

The Server compares a nonzero `ExpectedEpoch` with the applicable
committed epoch. If that epoch is unavailable or differs, the Server
returns `Bad_InvalidState` without changing state. `ExpectedEpoch = 0`
disables only the comparison. If that check passes or is disabled and the
label does not exist, `RemoveAttribute` returns `Bad_InvalidArgument`
without changing state or emitting an event. RC2 *AddAttribute* and
*RemoveAttribute* specify these outcomes. [§4.6](#46-attribute-mapping)
describes key validation. On success, the Server increments the
applicable epoch and updates the associated modification time.

For document replacement, exclusive `Open(write)` serializes file writers,
but FileType has no `ExpectedEpoch` argument. Separate epoch Reads and an
Open/Write/Close sequence do not establish an atomic epoch precondition,
particularly when metadata can change independently. A Client requiring
that precondition MUST use a documented operation or lock that enforces it
at commit, or report the requested operation as unsupported. It MUST NOT
present an unchecked file replacement as an epoch-matched one.

Under RC2 *Document access* (`sec-resourcetype-document-access`), the
Server permits writes through a logical Resource file only if the domain
explicitly supports them, the Resource is locally hosted and document-backed,
is neither an alias nor a mirror, and authorization and writability checks
pass. Logical writes to mirrors need a separate domain operation that
specifies whether it updates the local copy, the origin or both.

For document-backed Resource and Version files, `Write` and `Open` with
`EraseExisting` stage bytes. On successful `Close` after either action,
the Server commits the staged content and any domain-derived attributes
in one atomic update. It increments the pinned exact Version's `Epoch`
once and updates `ModifiedAt` even if the bytes are unchanged. This rule
does not govern `Model` or `Capabilities` writes (§5.5).
A `Close` without a write or
truncation action, a rejected `Close`, or an abandoned handle makes no
committed change. If a dispatched `Close` has no usable response, its outcome
is uncertain; the Client MUST reconcile committed state before repeating a
non-idempotent request.

A later default-Version switch affects only later opens. RC2 directs the
Server to commit to the exact Version bound to the handle. As implementation
guidance, a Server can associate the handle with the lifetime of the Version
Object it opened. If that Object is deleted and its identity reused, the
stale handle cannot commit into the replacement Object. RC2 does not
prescribe a writer reservation or a mechanism for tracking Object lifetimes.

For an otherwise valid and authorized `Delete`, the Server applies both
guards under the RC2 `Delete` result tables for `GroupType`, `ResourceType`
and `MetadataResourceType`:

- Immediately before deletion, the Server compares a nonzero `ExpectedEpoch`
  with the [applicable committed counter](#43-entity-processing-rules),
  even if the corresponding Property is not exposed. An unavailable or
  different counter fails this check. Zero disables only this comparison.
- The Server checks the target and every descendant the operation would
  remove. A [`deprecated.removal` timestamp][core-deprecated] later than
  the request time prevents deletion (RC2 `sec-binding-updates`).

If either guard fails, the Server MUST return `Bad_InvalidState` without
deleting anything, advancing an epoch or emitting an event. To delete under a
precondition of exactly zero, the Client MUST use a supported atomic
operation that compares zero as a value, or report the requested operation
as unsupported without deleting. A separate epoch Read is not a guard.

A Server MAY expose a `LockingServicesType` component on a Registry root,
Group or Resource under [OPC 10000-100 v1.05.0 §§7.2–7.3][ua-locking].
The domain documents the lock owner and which operations the lock
prevents. A Client relies on the lock for guarded replacement or
consistent capture only if that scope covers the operations it needs.

The [outcomes in §5.14](#514-reading-and-updating-resource-metadata)
distinguish Meta changes, byte commits and default switches.

### 4.6. Attribute mapping

The table distinguishes base members, domain mappings and derived values.
For `epoch`, `labels`, `createdat` and `modifiedat`, Registries, Groups,
exact Versions and metadata-only Resources use their own exposed members.
Delegation and the `Meta`-prefixed members apply to document-backed
logical Resources.

| xRegistry attribute | OPC UA Property or Object | Applies to |
|---|---|---|
| `registryid` | `RegistryId` | `RegistryType` |
| `registryuri` | `RegistryUri`, where a domain exposes this model-defined extension Property | Registry root |
| `specversion` | `SpecVersion` | `RegistryType` |
| `capabilities` | Mandatory `Capabilities` Object (`FileType`) for the complete authoritative JSON document; `CapabilitiesSnapshot` (`CapabilitiesSnapshotDataType`) is the canonical typed view for standard fields, while `CapabilitiesInfo` is a partial convenience view | `RegistryType` |
| `model` | `Model` Object (`FileType`). The type declares it `Optional`, but `XREG-Registry` requires it. `TypedAccess.ReadRegistryState` provides a structured view when supported. | `RegistryType` |
| `<GROUP>id` | Name component of the xRegistry-qualified BrowseName | `GroupType` |
| `<RESOURCE>id` | Name component of the xRegistry-qualified BrowseName; also the matching `ResourceId` Property on `MetadataResourceType` | logical Resource |
| `versionid` | Name component of the exact Version's qualified BrowseName; OPTIONAL `VersionId` or another declared sole-Version identity mapping for a metadata-only Resource | exact Version or `MetadataResourceType` |
| [`format`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#format-attribute) | `Format` | exact Version or delegated default Version |
| `contenttype` | `ContentType` | exact Version or delegated default Version |
| `<RESOURCE>url` | `ResourceUrl` only when the declared mapping identifies the Version's domain document (§10.3) | Version |
| federation origin and target | `OriginRegistry` and, for a UA provider, `ExternalReference`; a provider locator in `ResourceUrl` is not necessarily a document URL | logical proxy or mirror, not a delegated Version; see §10.3 for Group references |
| `xid` | `Xid`. A Version uses the Resource `Xid` plus `/versions/<VID>`, and Resource Meta uses the Resource `Xid` plus `/meta` | `RegistryType`, `GroupType`, Resource, Version and Resource Meta entities |
| `epoch` | `Epoch`, delegated to the default Version on a document-backed logical Resource; `MetaEpoch` for Resource Meta | Registry, Group, Resource, Version and Resource Meta |
| `name` | `Name` | all base entity types |
| `description` | `Description` | all base entity types, where exposed; see the ownership rule below |
| `documentation` | `Documentation` | all base entity types, where exposed; see the ownership rule below |
| `labels` | `Labels` (`AttributesType`), delegated to the default Version on a document-backed logical Resource; `MetaLabels` for Resource Meta; string values only | Registry, Group, Resource, Version and Resource Meta |
| `createdat` | `CreatedAt`, delegated to the default Version on a document-backed logical Resource; `MetaCreatedAt` for Resource Meta | Registry, Group, Resource, Version and Resource Meta |
| `modifiedat` | `ModifiedAt`, delegated to the default Version on a document-backed logical Resource; `MetaModifiedAt` for Resource Meta | Registry, Group, Resource, Version and Resource Meta |
| `xref` | `MetaXref`, the case-sensitive Xid of a same-typed Resource in the same Registry | Resource Meta |
| `defaultversionid` | `VersionId` on the logical Resource reports the selected default exact Version; an exact Version has no `VersionId` Property. For updates, see [§5.14](#514-reading-and-updating-resource-metadata) | Resource Meta |
| `defaultversionsticky` | `MetaDefaultVersionSticky` (`Boolean`); absence means Core's default `false` | Resource Meta |
| `readonly` | `MetaReadonly` (`Boolean`); Core's default is `false` | Resource Meta |
| `compatibility` | `MetaCompatibility` (`String`) | Resource Meta |
| `deprecated` | `MetaDeprecated` (`DeprecationDataType`) for the four standard fields; the complete object through `TypedAccess` where supported (§5.14) | Resource Meta |
| event `source` URL | `EventSourceUrl` | `RegistryType`, REQUIRED only for event-capable Server conformance (§9.3) |

Under OPC 30460-1 RC2, *Default Version*
(`sec-resourcetype-default-version`), `Description` and `Documentation`
describe the entity that exposes them. On the logical Resource, they
delegate to the default Version only when the domain companion
specification explicitly defines that delegation. This rule does not
change which Properties are exposed.

This draft proposes a fallback for otherwise unmapped domain Properties
and `ExtensionObject` fields representing xRegistry attributes. Explicit
base and domain mappings take precedence. This fallback is not an RC2
requirement and does not rename source members or record control fields.

Under the proposal, the Client converts only ASCII uppercase letters
(`A` through `Z`) in the BrowseName's Name component or field name to
lowercase. For a Resource Meta Property it first removes the exact,
case-sensitive `Meta` prefix. It does not strip that prefix from a
structured field name. It changes no other characters and does not apply
Unicode case folding. The Client checks the resulting name against
[Core's attribute-name grammar](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#attributes-and-extensions).

If distinct Properties or fields on the same entity map to one attribute path
in the selected representation, including a collision with an explicit
mapping, the Client rejects the read as `ambiguous`. It does not select a
winner by Browse order or any other tie-breaker.

Resource Meta is a distinct xRegistry entity, not a Version
attribute or a nested implementation object. On the logical Resource, the
`Meta` prefix distinguishes its OPC UA BrowseNames from delegated Version
Properties. Dotted names such as `meta.epoch` apply only when xRegistry
represents Resource and Meta attributes in one document, or in an event
`Changed` path.

The attributes `self`, `shortself`, collection URLs and counts,
`metaurl`, `versionsurl`, `versionscount`,
`defaultversionurl`, `isdefault`, `ancestorid`, `<RESOURCE>` and
`<RESOURCE>base64` are serialization artifacts or domain/model attributes rather
than mandatory base Properties. A Server MAY expose them as domain Properties,
but a Client MUST only derive them when the selected mapping supplies the
necessary state. It MUST NOT infer ancestry or default selection from Browse
order. Serialized URLs and local pointers follow §8.

Clients enumerate labels by browsing `Labels` or `MetaLabels` and reading
each `<Attribute>` Property Variable. Under RC2 *AttributesType*
(`sec-attributestype`), the Server uses the exact label key as the Name
component of the Property's BrowseName. Its runtime `NamespaceIndex` is
1, the local Server's Application URI, not the companion namespace of
the placeholder declaration.

The key MUST be nonempty. For a projected label, the key MUST also fit
the [QualifiedName limits][ua-qualified-name]: at most 512 characters,
without Unicode C0 or C1 control characters. The Server rejects an update
or import that would require an unrepresentable projection before commit,
without changing state. For an otherwise valid and authorized `AddAttribute`
it returns `Bad_InvalidArgument` in `CallMethodResult.StatusCode` for
such a key. An empty label value is permitted.

Clients change these string labels by calling the owning container's
`AddAttribute` or `RemoveAttribute` Method with the epoch described in §4.5.1.
Typed extension attributes use the native document or domain mapping; they
MUST NOT be coerced into label strings. Both label containers are deleted
with their owning entity.

### 4.7. Supported operations discovery and pagination

A Client discovers supported operations from the target node and Registry
capabilities. It browses for Methods and checks their executable and
user-executable bits. It reads FileType `Writable` and `UserWritable`
Properties, Variable AccessLevel and UserAccessLevel Attributes, and the
typed `CapabilitiesSnapshot`
or raw `Capabilities` `FileType` content. `CapabilitiesInfo` is not a
substitute for a missing canonical field.

Under OPC 30460-1, *RegistryType* (`sec-registrytype`), a Server MUST NOT
require a Client to change Registry state to discover capability support. If a
FileTransfer Method, `CreateGroup`, `GetOrCreateGroup`, `CreateResource`,
`GetOrCreateResource`, an applicable `Labels` or `MetaLabels` object, or its
`AddAttribute` / `RemoveAttribute` Method is absent or non-executable, the
corresponding xRegistry write capability is not available to that Client.
If the Server returns `Bad_UserAccessDenied` when the Client requests a
write, that operation is not available to the Client. A Client checks
access using the advertised capabilities and access indicators above,
without invoking a write solely for discovery.

`Browse` uses continuation points and `BrowseNext` to paginate large child
sets. To obtain a page of collection entries, a Client calls `Browse` with a
requested maximum reference count. A `Browse` batch and its continuation
point are distinct from a client-selected logical page. The Client
obtains further references with `BrowseNext` or releases the continuation
point on early termination.

For file bytes, a Client paginates through `Read(fileHandle, length)` and MAY
use `GetPosition` and `SetPosition` to implement random access. For labels, a
Client browses `Labels` or `MetaLabels` and pages with normal Browse
continuation points where needed.

A federation selector needs every necessary Browse page, not just a
client-selected page. A Client MUST call `BrowseNext` until no continuation
point remains before reporting no match or a unique match. On early
termination it MUST release outstanding continuation points when the Session
is usable. If a Browse continuation point expires or is invalid, the resolver
MUST fail the current federation read with `inconsistent_snapshot`. The
caller MAY start a separately identified read. The resolver MUST NOT
restart automatically or combine pages from the failed read with pages from
a new read. See
[§11.1](#111-federation-resolver-outcomes) for the native diagnostic.

## 5. Registry operations

The following operations define successful native OPC UA interactions with
xRegistry entities. Creation and file-write procedures describe the
document-backed contract. Metadata-only domains use their declared atomic
registration or native-write operations, not document-producing
`CreateResource` Calls. Collection views follow the selected domain layout
in §4.2. Section 11 defines error mappings.

### 5.1. Reading the Registry

A Client reads the selected `RegistryType` root by:

- Reading its Properties.
- Reading `CapabilitiesSnapshot` when a typed standard-capabilities view is
  requested, or `CapabilitiesInfo` only when its partial application-supplied
  view is specifically needed.
- Browsing its `Labels` object where labels are requested.
- Browsing to its `Capabilities` and `Model` `FileType` component Objects
  and using `Open`/`Read`/`Close` to retrieve the requested JSON documents
  ([Section 5.4](#54-reading-capabilities-and-model-documents)).
- Browsing its Group collection folders and their Group entries.

The base Properties include `RegistryId`, `SpecVersion`, `Xid`, `Epoch`,
`CreatedAt` and `ModifiedAt`. `Name`, `Description` and `Documentation`
are OPTIONAL. The OPC 30460-1 RC2 `XREG-Capabilities` conformance unit
requires `CapabilitiesSnapshot`; `CapabilitiesInfo` is an OPTIONAL
partial view.

`RegistryUri`, where exposed, reports the
[Registry identity](../federation/spec.md#registry-identity). It is an
OPTIONAL model-defined extension, not a standard Property of the
OPC 30460-1 RC2 `RegistryType`.

The RC2 *RegistryType* declaration (`sec-registrytype`) gives the
`Capabilities` FileType component the `Mandatory` ModellingRule and `Model`
the `Optional` ModellingRule. Under `XREG-Registry`, the Server MUST expose
both files with all Mandatory FileType children and make them readable to
authorized users even in an empty Registry. `Labels` is an `AttributesType`
Object.

To serialize the Registry, the Client applies §8. Collection counts require
complete Browse results. The domain Group subtypes and `Model` JSON
document determine which
xRegistry collection contains each browsed Group.

### 5.2. Creating and updating the Registry

Core's
[entity replacement rules](https://github.com/xregistry/spec/blob/v1.0-rc4/core/http.md#creating-or-updating-entities)
govern the full set of mutable `RegistryType` Properties and the treatment
of omissions. In the native mapping, the Client uses one atomic entity
operation as described in [§4.3](#43-entity-processing-rules). Separate
Property Writes and FileTransfer Calls cannot provide that guarantee.

For a combined Registry update, Core rc4's
[`capabilities`][core-capabilities] and [`modelsource`][core-modelsource]
attributes determine the processing order. Omission of either input leaves
the corresponding state unchanged. The Server applies the following rules:

1. It processes `capabilities` first. An explicit `null` resets capabilities
   to the Server's defaults.
2. It processes `modelsource` next. An explicit `null` or `{}` removes all
   Group and Resource definitions and Registry-level extension attributes
   from the model.
3. It validates and processes the remaining attributes and entities under
   the resulting model and capabilities, including the updated formats.

Settings that govern processing of `capabilities` or `modelsource` itself
use their pre-request values throughout the request. Separate FileTransfer
updates follow [§5.5](#55-updating-capabilities-and-model-source-information).
When raw `Capabilities` JSON changes, the Server MUST publish any typed
capabilities view from the same committed revision and authorization view.
It MUST NOT use `CapabilitiesInfo` to replace fields absent from that
partial view.

A partial Registry update writes only included Properties. Included label
changes use `Labels.AddAttribute` or `Labels.RemoveAttribute`. Typed
extension changes use a documented domain mapping; the base `ApplyChanges`
Method does not target the Registry root. For an operation supporting Core
null processing, the Server applies the attribute-specific deletion or
reset rules. A label is removed through `Labels.RemoveAttribute`; a typed
extension is removed through its domain mapping. If the attribute is
mandatory or cannot be removed, the Server reports `Bad_NotSupported`.

The base `RegistryType` does not directly define `AddAttribute` or
`RemoveAttribute`. Clients call those Methods on the Registry's `Labels`
object of type `AttributesType`. They apply to string labels only; typed
extension attributes use the native document or domain mapping.

For nested Group collections in a Registry operation, the Client resolves
each entry by qualified BrowseName in the selected collection. For a
missing entry, the Client uses the
[creation operation for that collection](#57-creating-and-updating-groups).
The Server assigns the Group's qualified BrowseName from `GroupId` and
initializes `Xid`, `Epoch`,
`CreatedAt` and `ModifiedAt`, then applies the supplied Group Properties and
nested Resource collections.

For an operation limited to Group collection processing, the Server
MUST reject Registry-level attributes with
`Bad_InvalidArgument`, corresponding to xRegistry `groups_only`.

### 5.3. Exporting the Registry

Export serializes the selected `RegistryType` subtree into Core JSON
document view. The exporter browses the subtree and reads mapped Properties
and the requested model and capabilities. It uses `Open`/`Read`/`Close`
only for Versions whose document attribute the selected shape includes.
Including Version metadata does not require opening its file. The exporter
MUST NOT read domain files for metadata-only Resources or expand local
`xref` targets. Section 8 defines serialization and capture limitations.

A Server MAY expose a domain Method or Property to optimize export. Its
output MUST have the same document shape as the baseline algorithm.
Implementations import through normal create/update operations or a
domain-defined import Method.

### 5.4. Reading capabilities and model documents

The `RegistryType.Capabilities` `FileType` component Object is the
authoritative source for the complete capabilities JSON document. The Client
calls `Open` for read, repeats `Read` until it has the complete byte stream,
then calls `Close`. `CapabilitiesSnapshot`, when present, is the companion's
canonical typed view of standard Core fields; it preserves field presence and
values without coercion and is read as one
`CapabilitiesSnapshotDataType` Variant. Vendor and extension keys
remain available only in the raw document or the native generic view.

`CapabilitiesInfo` uses the `CapabilitiesDataType` layout as an
OPTIONAL, application-supplied partial convenience view. It is not a
mapping of Core's canonical capabilities schema. A resolver MUST NOT infer
an enabled capability from an old field name or treat an absent convenience
field as a Core default. A Client uses `CapabilitiesSnapshot` for a
supported canonical typed observation. If typed access is unavailable or
does not represent a requested field, the Client uses the raw document
provided that it satisfies the request. A raw observation remains distinct
from a typed one. Every FileType read in this section follows §5.13.1.

Raw and typed observations MUST describe the same committed revision and
authorization view when presented as a matching pair. A raw capabilities
Open pins that revision and view for the handle. Independently sampled
reads do not prove correspondence. Under OPC 30460-1, *RegistryType*
(`sec-registrytype`), the Server reports `CapabilitiesSnapshot` as
unavailable if it cannot retain the revision and authorization view that
the value represents. Losing an earlier pinned revision does not, by itself,
make the current typed value unavailable. If the typed value cannot fit
within the encoding limits, the Server returns a Bad StatusCode for the
`Read`, such as `Bad_EncodingLimitsExceeded`, and leaves the raw
`Capabilities` file readable. It MUST NOT fill absent standard fields with
defaults or truncate an oversized typed value.

The [resolution-owner signal](../federation/spec.md#signaling-who-performs-resolution)
is an extension in enabled capabilities. A consumer reads it before
traversing the catalog. If `CapabilitiesSnapshot` does not represent it, the
consumer reads raw `Capabilities` JSON or the generic native document view,
rather than discarding the field and treating it as absent.

A view declaring `federation.resolution: "producer"` supplies the combined
view. Consumers read it directly, without repeating catalog resolution or
using that catalog as fallback for a failed read. Consumer resolution is the
default only when the `federation` capability is absent. The consumer
reports `invalid_package` if the present capability is malformed, including
when it is `null` or its `resolution` field is missing, null or not a
string. The consumer reports `unsupported_operation` if a well-formed
extension contains an unrecognized owner or unsupported field. Neither
error allows fallback to consumer resolution.

RC2 *RegistryType* (`sec-registrytype`) leaves the representation of
[offered capabilities](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#offered-capabilities)
and model source to the domain. For example, a domain can define an
offered section inside `Capabilities` JSON or a separate Property. Domain
documentation alone does not define a machine-readable target. If a
resolver requires a machine-readable result and the domain does not
provide a machine-readable mapping, the
resolver reports `unsupported_operation`. A `Bad_NodeIdUnknown` status
applies to an actual read of an unknown NodeId, not to the absence of a
defined read target.

A Client reads the full xRegistry model definition through the
`RegistryType.Model` `FileType` component Object. It calls `Open` for read,
repeats `Read` until it has the complete JSON byte stream, then calls
`Close`. Before browsing entities, Clients MAY use this definition to map
domain collection names to `GroupType` and `ResourceType` subtype
BrowseNames. OPC 30460-1 also defines typed named and generic
native-document views through `TypedAccess.ReadRegistryState`. These
views complement the raw FileType document.

The base model does not define a distinct `ModelSource` Property. A domain
can, for example, expose the source in a subtype Property or in a documented
section of `Model` JSON. When the domain exposes a model-source target but
the source has never been set, the Server MUST return `{}` under RC2
*RegistryType*. The Client does not substitute the effective model.

### 5.5. Updating capabilities and model-source information

The presence of the FileType `Write` Method does not grant write access to
`Capabilities` or `Model`. The `Writable` and `UserWritable` Properties
report each file's capabilities and the current user's access. If
`RegistryType.Capabilities` is writable for the current user, a Client updates
that `FileType` component Object through
`Open(mode = 6)`/`Write`/`Close`. Full replacement writes the complete
capabilities JSON byte stream and truncates previous content. FileTransfer
does not define a JSON patch operation. Partial capability updates need a
documented domain operation. Otherwise,
the Client uses read-modify-write of the complete document, subject to the
concurrency limitation in §4.5.1, or reports the partial operation as
unsupported.

The Server MUST reject unsupported capability changes with
`Bad_InvalidArgument` or `Bad_NotSupported`. In this native mapping, the
Server stages writes to the `Capabilities` file and applies the changes
only on a successful committing `Close`. For updates that also supply
model source or entity data, the Server follows the
[combined-update rules](#52-creating-and-updating-the-registry).

Model-source updates need a domain-defined target or operation; the base API
defines no writable `ModelSource` node. A Server accepting these updates
through its `RegistryType.Model` `FileType` component Object MUST document
that `Model` serves as model source. It MUST apply xRegistry full-replacement
rules through `Open(mode = 6)`/`Write`/`Close`. If it exposes only effective
`Model`, an attempt to write model source MUST fail with `Bad_NotWritable`
or `Bad_NotSupported`.

### 5.6. Listing Group collections

To list a Group collection, a Client selects the `GroupCollectionType`
folder under the Registry whose `CollectionName` equals the plural model
key, then browses its `GroupType` entries.
The Client keeps Groups with the
same ID in different collections distinct. Group collections are unordered
maps keyed by identifier. Browse returns children
in server-defined order; the Client MUST NOT infer collection order from
Browse position.

The Client filters results by NodeClass, TypeDefinition (`GroupType` or
subtype), collection metadata in `Model` JSON, domain subtype and BrowseName.
The Name component of each Group's qualified BrowseName supplies its
`<GROUP>id`, the serialized entry key, without a separate `GroupId` Property.

### 5.7. Creating and updating Groups

The base creation Methods on `RegistryType` have no collection argument.
Under RC2 *RegistryType* and *GroupCollectionType*, the Server counts all
Group collections declared in the effective model, including empty and
hidden collections:

| Declared collections | Creation and lookup |
| --- | --- |
| None | The Server omits `CreateGroup` and `GetOrCreateGroup`. |
| One | Where supported, the Client calls `GetOrCreateGroup(GroupId)` for an exact, case-sensitive lookup or creation. The Server returns `Created = false` for an existing Group and `true` for a new one. For strict creation, the Client calls `CreateGroup(GroupId)`. |
| More than one | The Server rejects either unqualified Call with `Bad_InvalidArgument` without creating or returning a Group. `XREG-Registration` requires documented creation and atomic get-or-create operations that identify the collection and the Group. |

The Client MUST NOT infer a collection from a matching ID. Before creating
a Group, the Server determines the domain source identity and checks the
supplied `GroupId` against the identifier allocated for that identity in
the selected collection. If it cannot determine the identity or the IDs
do not match exactly, the Server returns `Bad_InvalidArgument` for an
otherwise valid and authorized Call without reserving an identifier or
committing a change (RC2 `sec-registrytype-creategroup` and
`sec-registrytype-getorcreategroup`).

The Client then writes Group Properties and updates the Group's `Labels`
container. Those steps are separate interactions unless the supported
operation provides [entity-level atomicity](#43-entity-processing-rules).
Partial updates write only named attributes. Full replacements reset or
remove omitted mutable attributes under xRegistry rules.

To produce the response representation, the Client reads back only the Groups
it processed.

For a nested-collection-only operation, the Server creates or updates
Resource entries without applying Client changes to the Group's attributes.
Automatic membership counter and timestamp updates follow
[§4.3](#43-entity-processing-rules).
The request maps Resource collection names to Resource maps. The Client
uses `GetOrCreateResource`, or `CreateResource` for strict creation, when
the collection is unambiguous. Otherwise it uses the declared
collection-qualified operation. The Client applies remaining changes to
the exact Version's document, Properties or `Labels`, or to the logical
Resource's Meta Properties or `MetaLabels`, under the nested operation
semantics. For a newly created Resource, these changes follow the commit
of an admissible initial state.

The Server MUST reject Group attributes in such a request with
`Bad_InvalidArgument`, corresponding to xRegistry `resources_only`.

### 5.8. Reading a Group

To read a Group, a Client resolves the entry in the selected collection
whose xRegistry-qualified BrowseName has the requested `<GROUP>id` as
its Name component.
It reads the Group's Properties and browses
its Resource children as needed.

The Group identifier is its qualified BrowseName's Name component, not a
`GroupId` Property. The standard base Properties are `Xid`, `Epoch`, `Name`,
`Description`, `Documentation`, `CreatedAt` and `ModifiedAt`. `Labels` is an
`AttributesType` Object. Domain Group subtypes MAY add mandatory
Group-key Properties and extension metadata.

### 5.9. Deleting Groups

To delete a Group, the Client calls its `Delete(ExpectedEpoch: UInt32)`
Method. Supplying `0` disables only the epoch comparison. The
Method deletes the Group and all its contents: logical Resources, their
`Versions` containers, exact Versions, `Labels` and `MetaLabels`. For a
collection subset, the Client applies the
[atomicity rules in §4.3](#43-entity-processing-rules). Each independent
`Delete(ExpectedEpoch)` Call targets one Group child.

If a nonzero entity-specific `epoch` precondition is supplied for deletion,
the Client MUST pass it as `ExpectedEpoch`. If it does not equal the
Group's current `Epoch`, the Call MUST fail with `Bad_InvalidState` and
delete nothing. The
[deletion guards in §4.5.1](#451-concurrency-and-locking) also apply,
including the removal times of all descendants the Server would delete.

### 5.10. Resource metadata and Resource documents

Each document-backed Resource collection entry is a logical `ResourceType`
with delegated Version state and authoritative Resource Meta, as shown in the
[ownership diagram in §4.1](#41-addressspace-root-and-service-model).
Delegated Version Properties, `Labels` and inherited FileTransfer Methods
use the selected default Version under `Versions`. For `Description` and
`Documentation`, see [§4.6](#46-attribute-mapping). The logical Resource's
`MetaEpoch`, `MetaCreatedAt`, `MetaModifiedAt`, domain Meta Properties and
`MetaLabels` belong to Resource Meta and do not delegate.

An exact Version is a separate Object under `Versions`. A Client obtains
`versionid` from the Version's qualified BrowseName and `<RESOURCE>id` from
the owning logical Resource's qualified BrowseName (§4.2). The Client
reads Version metadata from `Format`, `ContentType`, `Xid`, `Epoch`, `Name`,
`Description`, `Documentation`, `CreatedAt`, `ModifiedAt`, domain Version
Properties and `Labels`. Writes target only
mutable attributes, not the exact Version's immutable identifiers.
`Format` maps to Core `format` under the effective model's presence and
validation rules. The companion model determines the native representation,
not the Property name.
To access the Version document, the Client uses `Open`, `Read` and `Close`,
optionally `GetPosition` and
`SetPosition`, and `Write` for document replacement.

On the logical Resource, these FileTransfer Methods select the current
default Version at `Open`. The handle stays pinned to that exact Version
until `Close`, even if the default changes.

If the Resource type's model declares `hasdocument = false`, the
Federation resolver reports `unsupported_operation` for a document request
before attempting FileTransfer. Metadata is the normal entity representation.
If a domain exposes a file interface for that type, the Server rejects a
domain document read with `Bad_NotReadable`, `Bad_InvalidState` or
`Bad_NotSupported` under the declared access contract.

`MetadataResourceType` implies `hasdocument: false` and `maxversions: 1`.
The Server does not expose Properties for those constants or synthesize
them in retained metadata or `PresentFields`. Clients read metadata
Properties or open the read-only `Metadata` FileType for the JSON metadata
representation. They MUST NOT open the Resource Object itself as a file.

To select the sole metadata Version by exact XID, the Client uses the
observed `VersionId` or a declared mapping that establishes the Version's
exact identity. If the Client cannot establish that identity,
the resolver MUST report `unsupported_operation` for the exact-Version
read. An identity lookup that fails for a more specific reason retains
that failure. The resolver reports `not_found` when evidence establishes
that the requested Version is absent. It MUST NOT guess an ID or
substitute the sole Version for a different one. If the Server assigns
that sole identifier, it MUST NOT add
an unauthored `versionid` to retained raw metadata or native `PresentFields`.

Under RC2 `sec-metadata-only-entities` and `sec-metadataresourcetype`,
the Server denies `Metadata.Open` without a usable handle unless the
caller can read the entire raw document. The handle pins a committed
revision and authorization view. Before returning more bytes, the Server
rechecks access to that view. If authorization lapses, the Server returns
`Bad_UserAccessDenied` in `CallMethodResult.StatusCode` without further
bytes. It does not substitute a redacted document. Denial of raw access
does not prevent otherwise authorized typed reads.

Typed Properties are read-only projections, not a separate mutation path.
They and native documents MUST preserve the admitted metadata's
exact values and presence, including unknown extensions, array order and
numeric precision. Raw-originated metadata retains its bytes;
native-originated metadata uses deterministic compatibility serialization.
The Server MUST reject malformed UTF-8, duplicate JSON member names and
non-finite numbers rather than coerce them into another admitted value.
The same representation rules apply to Group metadata in that domain.
Before admitting Group or metadata-only Resource metadata containing
`xid`, the Server verifies that it matches the assigned Registry-relative
path exactly, including the owning collection keys. It rejects a mismatch
without committing the change. Deriving `Xid` does not add an authored
`xid` to retained metadata (RC2 *GroupType* and *MetadataResourceType*).

Under OPC 30460-1 RC2, *ReadRegistryState*
(`sec-nativeregistryaccesstype-readdocument`), if an otherwise valid,
authorized read cannot return a complete record, scalar, null, empty
container, or next complete generic member or element within the encoding
limits, the Server reports `Bad_EncodingLimitsExceeded` in
`Result.StatusCode` with a Good Call status if the failure result fits.
Otherwise, the Server reports a Service or Call failure without usable
output. This failure does not make raw metadata unavailable.
Domain-specific Methods follow their declared result contracts.

A domain mapping that instead uses `ResourceType` for metadata-only state
MUST document its representation. Inherited FileType members follow their
OPC UA ModellingRules. A zero `Size` does not establish that a domain
document exists. The Client MUST NOT treat metadata-only state as an
empty domain document. This rule includes
the `categories` / `registries` catalog model.

When a Resource or Version is serialized as its domain-specific document, the
bytes returned by `Read(fileHandle, length)` are the exact document bytes. If
the document is empty, `Read` returns zero bytes at end-of-file.

Clients obtain Resource metadata by reading file Properties before or after
the document bytes, not through transport headers. Servers SHOULD keep
`ContentType` consistent with the inherited `MimeType` so generic
FileTransfer Clients can identify the media type.

If an explicitly mapped `ResourceUrl` or draft `ExternalReference` supplies
the document, `Open` MAY fail with `Bad_NotReadable` or MAY return a local
cached representation, as advertised by the implementation. These mechanisms
remain distinct as specified in §10.3. A generic `Bad_NotReadable` without
such a declaration is not a redirect instruction.

### 5.11. Listing Resource collections

To list a Resource collection, the Client selects the
`ResourceCollectionType` folder under its Group whose `CollectionName`
equals the requested plural model key, then browses logical `ResourceType`
or `MetadataResourceType` entries. Exact
Version Objects are not Group children and MUST NOT appear in this Browse.
Resource collections are unordered maps keyed by identifier. Since Browse
returns children in server-defined order, a Client MUST NOT infer collection
order from Browse position.

The Name component of each logical Resource's xRegistry-qualified BrowseName
supplies the serialized `<RESOURCE>id` key. On `MetadataResourceType` it
equals the `ResourceId` Property (§4.2). For locally stored document
Resources, the Client derives
`versionscount` by completely browsing `Versions`. Metadata-only Resources use
their sole-Version contract. Unmaterialized proxies and local xrefs follow
§10 rather than implying empty local Version storage. Navigation follows
§8.1; an `Xid` alone does not establish a retrievable URL.

### 5.12. Creating and updating Resources

The owning `GroupType` provides Resource creation and update. For structural
creation or lookup of each Resource key, the preferred call is
`GetOrCreateResource(ResourceId, VersionId, RequestFileOpen)` on `GroupType`.
On success, the Server returns the exact Version NodeId and
`AssignedVersionId`, with `Created = false` for an existing Version or
`Created = true` for a new one. For a successful Call to either Resource
creation Method, `FileHandle` is a write handle pinned to the exact
Version if `RequestFileOpen = true`, and `0` otherwise. The Client MAY
use a returned write handle immediately. Subsequent attribute updates and
file commits are separate interactions unless the supported operation
provides entity-level atomicity under [§4.3](#43-entity-processing-rules).

These base Calls are valid only when exactly one Resource collection
supports the operation. If several do, the domain MUST provide documented
collection-qualified equivalents. An ambiguous unqualified Call MUST fail
with `Bad_InvalidArgument`; the Server MUST NOT infer the collection from
the supplied Resource ID or the caller's visibility.

For a new Resource, the logical Resource, `Versions` component and first
Version commit atomically in one xRegistry operation. To create a Version
of an existing Resource, the Client supplies its `ResourceId` and a new or
server-assigned `VersionId`. When an existing `(ResourceId, VersionId)` MUST
cause failure, the Client uses strict
`CreateResource(ResourceId, VersionId, RequestFileOpen)`.

The `ResourceNodeId` output identifies the exact Version NodeId. It
does not identify the logical Resource. `AssignedVersionId` is paired with that
NodeId and the requested `FileHandle`. A Client discovers the logical Resource
separately by browsing the selected Resource collection for the entry
whose xRegistry-qualified BrowseName has `ResourceId` as its Name.

Under OPC 30460-1 RC2, *Default Version*
(`sec-resourcetype-default-version`), a usable default resolves to an
existing exact Version of the Resource and meets the domain model's
documented selection criteria. If an otherwise valid and authorized
`GetOrCreateResource` Call uses an empty `VersionId` for an existing
Resource with no usable default, the Server MUST return `Bad_NotFound`
without usable Version outputs, a file handle or a committed change.
The Server MUST NOT select or create another Version.

If the Server selects a Version but cannot open it for writing when
`RequestFileOpen = true`, it returns the applicable write-open failure
without a usable handle or a committed change. The RC2 result rules for
*CreateResource* (`sec-grouptype-createresource`) and
*GetOrCreateResource* (`sec-grouptype-getorcreateresource`) govern this
failure. Failure to access the selected Version does not establish that
the Version is absent.

For mutable default-Version metadata updates, the Client MAY use the logical
Resource's delegated Properties and `Labels` or target the selected exact
Version directly. Both paths update the exact Version, which owns the
affected `Epoch`. Resource Meta updates instead target the logical
Resource, which owns `MetaEpoch`.
[§5.14](#514-reading-and-updating-resource-metadata) distinguishes Property
Writes from guarded label Methods.

When supplying a Version document under
[Core's document attribute rules][core-document-attributes], the Client
provides either the complete bytes or a mapped external document URL,
not both. It sets `ContentType` and
`Format` as applicable. A Version's document `ResourceUrl` is distinct
from the logical proxy or mirror's `OriginRegistry` and `ExternalReference`
under [§10.3](#103-three-distinct-reference-mechanisms).
An exact-Version remote locator requires an explicit domain mapping under
[§10.2](#102-structured-reference-resolution); this binding does not
assign that role to the logical Resource's `ExternalReference`.

When creating a logical Resource, the Server checks the supplied
`ResourceId` against the identifier allocated from the domain source
identity. If the Server cannot establish that identity or the identifiers
differ, it MUST return `Bad_InvalidArgument` without reserving an identifier
or committing a change (RC2 *CreateResource* and *GetOrCreateResource*).
The Server also rejects a `ResourceId` conflicting with the selected
Resource identifier with `Bad_InvalidArgument`. For a new Version rather
than a replacement of the default Version, the Client MUST follow §5.18.

### 5.13. Reading a Resource document

To read a Resource's default document, the Client resolves the logical
`ResourceType` for `ResourceId`, calls `Open` for read, repeats `Read`,
then calls `Close`. At `Open`, the Server pins the handle to the current
default exact Version; a later default switch does not redirect it.
For Federation result provenance, the resolver also applies
[§10.1](#101-advertisement-and-registry-selection). A native live read does
not by itself identify the Version bound to a logical handle.

If the Resource exposes its file but has no usable default Version under
[§5.12](#512-creating-and-updating-resources), the Server MUST return
`Bad_NotFound` for an otherwise valid and authorized `Open`, without a
usable handle or a substitute Version. Once the Server selects a usable
default, it reports the applicable file access failure if the file is
inaccessible or locked.

The Client MAY reproduce Resource response metadata by reading the logical
Resource's delegated `Size`, `Writable`, `MimeType`, `LastModifiedTime`,
`ContentType` and `Epoch`. It reads the logical Resource's `VersionId` for
default selection and the Name component of the logical Resource's
qualified BrowseName for the Resource identifier. It reads
Resource Meta from the logical Resource's `MetaEpoch`, `MetaLabels`,
`MetaCreatedAt`, `MetaModifiedAt` and domain Meta Properties.

If `ResourceUrl` or `ExternalReference` identifies external content, the
Server MAY serve cached bytes from the local file or expose the locator in
metadata. For the latter, a metadata Read returns the locator under its
declared mapping and `Open` fails with an applicable StatusCode; `Open`
does not return a redirect locator. The Server
MUST document its choice in `Capabilities`. See
[§10.3](#103-three-distinct-reference-mechanisms) for the interpretation
and selection of locators.

#### 5.13.1. FileTransfer read lifecycle

The baseline read uses the [FileType Methods][ua-filetype] on the selected
file Object. Under [Part 4 §5.12.2.2][ua-call], `objectId` identifies that
Object. The Client MAY use the NodeId of the instance Method or of the
Method on the defining ObjectType as `methodId`. A BrowseName is not a
numeric MethodId. The Client follows these steps in order, including for
`Model`, `Capabilities`, `Metadata` and namespace files. Step 6 applies
when the Client claims a consistent capture.

1. The Client establishes the selected file and Session, and the Version
   when the file represents one. It reads
   available metadata needed by the operation, including `Size` and relevant
   change indicators. It checks Service, per-node and per-Call StatusCodes.
   `Bad_NotSupported` on `Size` means unknown size, not zero.
2. The Client calls `Open(mode = 1)` for read only and retains a successful
   `fileHandle` only for this Object and Session.
3. It calls `Read(fileHandle, length)` with a positive Int32 length bounded by
   Server limits, including applicable `MaxByteStringLength`, and by the
   caller's byte budget. It concatenates returned ByteStrings without decoding
   or transforming domain content.
4. The Client continues after a short, nonempty `Read`. A successful
   `Read` that returns an empty `ByteString` establishes end of file under
   [Part 20's `Read` rules][ua-file-read]. A known, reliable `Size` can
   also establish completeness. If the read ends prematurely or the size
   changes, the Client MUST NOT report the capture as complete.
   If the Client does not know the size, it requires the end-of-file
   observation. A successful zero-byte file also has an
   `Open`/`Read`/`Close` lifecycle.
5. After every successful `Open`, the Client MUST attempt `Close(fileHandle)`
   on success, error, cancellation or limit exhaustion while the Session
   is usable. A failed `Open` does not allocate
   a handle to close. Session loss invalidates the handle. Reconnecting
   requires a new `Open`, not reuse of that handle or file position.
6. Before reporting a consistent capture, the Client rechecks available
   Version identity and change indicators. It rechecks default selection
   when the capture depends on it. The resolver reports `inconsistent_snapshot`
   if the observations change. Matching observations alone do not establish
   consistency. The Client applies the
   scoped evidence requirements in [§10.4](#104-trust-and-live-consistency).

The Client MUST NOT use a handle on another Object, in another Session or
after `Close`. It MUST retain the original read error if cleanup also fails
and report the cleanup failure as additional diagnostic information.
A Client MUST NOT report unsuccessful cleanup as an entirely successful
sequence.
A range read via `SetPosition` is not a complete export unless every needed
byte has been accounted for. [§11](#11-error-handling) maps StatusCodes and
[§11.1](#111-federation-resolver-outcomes) maps resolver outcomes without
treating a denied, locked or interrupted file as an absent or empty document.

For example, a Client requests 64 bytes per `Read`:

| Successful step | Observation |
| --- | --- |
| `Open(mode=1)` | Allocates a handle for the selected `v1`. |
| First `Read`, then second `Read` | Returns 8 bytes, then 9 bytes. Neither short chunk is EOF. |
| Third `Read`, then `Close` | Returns an empty ByteString marking EOF. Close releases the handle. |

The document is `{"type":"string"}` without a final newline. The last
`Read` establishes EOF, completing the 17-byte document. On a `Read`
failure, the Client attempts `Close` while the Session is usable. Matching
before-and-after observations do not establish an immutable pin.

### 5.14. Reading and updating Resource metadata

The logical Resource supplies both parts of a Resource representation.
Delegated normal Properties and `Labels` supply Version attributes.
Authoritative `MetaEpoch`, `MetaCreatedAt`, `MetaModifiedAt`, `MetaLabels`
and domain Meta Properties supply Resource Meta. Neither requires file bytes.

To update default-Version attributes, the Client writes Version Properties
or calls `Labels.AddAttribute` or `Labels.RemoveAttribute`. To update
Resource Meta attributes, it writes Meta Properties or calls the
corresponding Method on `MetaLabels`. The label Methods check
`ExpectedEpoch` against the Version's `Epoch` or the logical Resource's
`MetaEpoch`, respectively, under [§4.5.1](#451-concurrency-and-locking).
Plain Property Write does not carry `ExpectedEpoch`. For a requested
atomic comparison, the Client uses a documented mapping that enforces the
comparison or reports the guarded operation as unsupported.

For a Resource Meta label change, the Server MUST increment `MetaEpoch` and
update `MetaModifiedAt`. It MUST NOT change Version `Epoch` or `ModifiedAt`
unless the interaction also changes Version attributes.

Updating an existing Version's Properties, `Labels` or document bytes does not
update Resource Meta. Resource Meta changes only when its own attributes change,
when a Version is added or removed, or when default-Version state changes.

The Meta view serializes authoritative Properties on the logical Resource,
not a separate `Meta` Object. The base model uses `MetaEpoch`,
`MetaCreatedAt`, `MetaModifiedAt` and `MetaLabels` to distinguish Resource
Meta from delegated Version `Epoch`, `CreatedAt`, `ModifiedAt` and `Labels`.

Base Properties such as `Epoch`, `CreatedAt`, `ModifiedAt`, `MetaEpoch`,
`MetaCreatedAt` and `MetaModifiedAt` are normally server-managed and MUST NOT be
directly writable unless the Server explicitly allows administrative writes.

To change the default Version, the Client uses the domain Property or Method
mapped to xRegistry `defaultversionid`. The base mapping is the logical
Resource's `VersionId`; it does not define a separate `DefaultVersionId`
Property. On a successful change, the Server MUST increment `MetaEpoch`
and update `MetaModifiedAt`. The new default supplies delegated values
and handles future logical Resource opens. The Server MUST NOT alter
the logical Resource NodeId or `Xid`, any
exact Version NodeId or `Xid`, or any node's deletion role.

`MetaDefaultVersionSticky` maps Core's
[`defaultversionsticky` attribute](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#defaultversionsticky-attribute).
When true, creating or removing another Version does not automatically
replace the selected default. When false or absent, `versionmode` governs
[Core default Version selection](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#default-version-of-a-resource).
The Server follows Core's restriction against setting the attribute to
true when the Resource type sets `maxversions` to `1`.
Under OPC 30460-1 RC2, *ResourceType* (`sec-resourcetype`), if the Server
deletes the sticky default Version and the request does not select a
replacement, the default ceases to be sticky and becomes the newest
remaining Version under the Resource type's `versionmode`. See
[§5.21](#521-deleting-versions) for the failed deletion case. A default
change updates Resource Meta only, not either Version's `Epoch`.

`MetaReadonly` maps Core `readonly`, whose default is false. It is read-only
to non-admin Clients; the binding does not define how a Server identifies an
admin Client. `MetaCompatibility` maps the OPTIONAL Core `compatibility`
value. Under RC2 *ResourceType*, `MetaDeprecated` maps the four standard
fields of the OPTIONAL Core `deprecated` object using `DeprecationDataType`:
`Effective` and `Removal` are `DateTime`, and
`Alternative` and `Documentation` are `UriString`. The Server MUST preserve
these field types and presence; it MUST NOT encode the object as a String or
as an `AttributesType` label. The `TypedAccess` document, where supported,
represents the entire object, including additional members, as
`ObjectValueDataType`.

The Server MUST reject attempts to delete the Meta view with
`Bad_NotSupported` or `Bad_InvalidArgument`.
Individual mutable Meta attributes, including entries in `MetaLabels`, MAY be
reset through update processing if the domain model supports them.

The informative outcomes in the following table apply the ownership rules in
§5.14 and the [event rules in §9.4](#94-interaction-and-emission-rules).
Event outcomes assume event support and an available committed epoch
for the selected default Version.

| Interaction | Committed result |
| --- | --- |
| Changed `MetaLabels.AddAttribute` with matching `MetaEpoch` and a usable default Version | `MetaEpoch` increases. Exact Version `Epoch` is unchanged. The Resource updated event carries both final epochs. |
| The same call with a stale nonzero expected epoch | Fails with `Bad_InvalidState`, with no state change or event. |
| `Open(mode = 2)` on an exact Version, overwrite the file with equally long bytes, `SetPosition(fileHandle, 0)`, rewrite the original bytes, `Close` | Even though the final bytes match the bytes at `Open`, the Server commits once, increments the exact Version's `Epoch` once and emits its update event. |
| Successful Close after Write or EraseExisting on the currently selected default Version | Exact Version `Epoch` increases once. `VersionUpdatedEventType` occurs, with `ResourceUpdatedEventType` also occurring because the Version is the default. No created events repeat. Resource `MetaEpoch` is unchanged unless Meta also changes. |
| Switch the default from existing `v1` to existing `v2` | `MetaEpoch` increases and the Server emits `ResourceUpdatedEventType` under [§9.4](#94-interaction-and-emission-rules). The switch alone does not emit a Version update. Delegated values and future opens use `v2`. Exact Version epochs, node identities and already-open handle targets do not change. |

### 5.15. Replacing a Resource document

Resource document replacement creates the Resource if needed, then replaces
the selected default Version's complete document. For an absent logical
Resource, the Client preferably calls `GetOrCreateResource` on the parent
Group. Strict `CreateResource` rejects an existing exact
`(ResourceId, VersionId)` pair; it does not reject every existing logical
Resource, because a new Version can be added to one.
The Client opens the intended exact Version directly or uses the logical
file to select the default at `Open` only under the
[logical write conditions in §4.5.1](#451-concurrency-and-locking).
For a creation that selects a
new exact Version rather than the default, the Client uses the returned exact
Version NodeId under [§5.18](#518-creating-and-updating-versions); opening the
logical Resource can select a different Version. The Client requests `Write`
with `EraseExisting` to stage a complete replacement, writes the complete new
byte stream and closes the handle. The Client writes or validates the exact
Version's metadata Properties.

When the Server commits a complete replacement, it MUST leave no bytes from
the prior content beyond the end of the replacement. `Open(mode = 6)`
combines `Write` and `EraseExisting` to stage that truncation. Setting the
file position to zero does not remove a longer previous suffix. For
replacement, the Client can set `RequestFileOpen = false` and then open
with mode 6. If it already holds a creation-time write handle without documented
truncation semantics, it closes that handle without changes and reopens
with mode 6.

Partial patching of document bytes is not defined. A Client that wants to change
document content MUST provide a complete replacement document.

The FileTransfer `Write` Calls and `EraseExisting` open mode only stage the
replacement. The logical handle pins the default Version selected at
`Open`. See [§4.5.1](#451-concurrency-and-locking) for contention and
handle lifetime.

### 5.16. Deleting Resources

To delete a document-backed Resource, the Client calls its
`Delete(ExpectedEpoch: UInt32)` Method. Supplying
`0` disables only the epoch comparison. A nonzero `ExpectedEpoch` MUST
equal the logical Resource's current `MetaEpoch`, not its delegated
Version `Epoch`.
The [deletion guards](#451-concurrency-and-locking) apply, including
the removal times of the Resource and its descendants.

The Method deletes the Resource and all its contents, including exact
Versions and owned `Labels` and `MetaLabels`, depending on the Server's
Version representation and xRegistry model configuration. A Resource
collection subset follows the
[atomicity rules in §4.3](#43-entity-processing-rules).
Each independent `Delete(ExpectedEpoch)` Call targets one logical Resource.

For `MetadataResourceType`, `Delete(ExpectedEpoch)` compares a nonzero
argument against its metadata `Epoch`, not a delegated Version counter.
The [deletion guards](#451-concurrency-and-locking) also apply here.
The Server deletes the metadata-only Resource atomically without terminating
a native Session or revoking credentials.

A Server MUST NOT retain any exact Version from a deleted Resource as a
detached or Group-level alias.

### 5.17. Listing Versions

To list Versions, the Client resolves the logical Resource's
`ResourceVersionsType` component named `Versions` and browses its exact
`ResourceType` children. Version collections are unordered maps keyed by
`VersionId`; each exact Version's qualified BrowseName supplies its identifier
as the serialized key. Version lineage follows `ancestorid`; Browse
position does not establish chronology. The Meta entity's
`defaultversionid` selects the default independently of either order.

This Browse procedure applies to locally stored document Versions.
Metadata-only Resources use §5.10's sole-Version selection. For a proxy with
no local Versions, the Client uses the verified remote hierarchy under §10.

### 5.18. Creating and updating Versions

To create or update a Version, the Client resolves its exact `ResourceType`
under the logical Resource's `Versions` component. If absent and creation
is allowed, the Client calls `GetOrCreateResource` on the Group with the
Resource and Version identifiers, or `CreateResource` for strict creation.
The returned `ResourceNodeId` identifies the exact Version;
`AssignedVersionId` supplies the assigned identifier. The Name component
of that Version's xRegistry-qualified BrowseName MUST equal its `versionid`.

For partial metadata updates, the Client writes only named Version attributes.
For full Version representations, the Server resets or removes omitted mutable
attributes according to xRegistry rules. Clients MAY manage string labels
through `Labels.AddAttribute` and `Labels.RemoveAttribute` on the exact
Version's `Labels` `AttributesType` object where supported. Typed extension
attributes on a document-backed Version use a domain mapping for updates.

For document-bearing Versions, the Client writes the Version document if
supplied and validates the Resource and Version identities from their
qualified BrowseNames. The Server updates
default-Version state according to xRegistry rules and domain model
capabilities.

When adding a Version to an existing Resource, the Server MUST increment
the Resource's `MetaEpoch` and update `MetaModifiedAt`, whether or not the
new Version becomes the default. For an update to an existing Version
alone, the Server updates that Version's `Epoch` and `ModifiedAt` but
MUST NOT change the Resource's `MetaEpoch` or
`MetaModifiedAt`. If the same interaction also changes Resource Meta or the
default Version, those Resource Meta changes follow §5.14.

For the mapping of a [collection `POST`][http-entity-updates] to the
Versions collection of an absent Resource, the Server MUST reject an
empty Version map with `Bad_InvalidArgument` (HTTP rc4
[`missing_versions`][http-missing-versions]). This condition does not
apply to an empty `versions` map inside a Resource representation; Core's
[Resource processing algorithm][core-resource-processing] governs that case.

To obtain the response representation, the Client reads back the created
or updated exact Version's Properties and, for document mode, its file
bytes if needed.

### 5.19. Reading a Version

Under the logical Resource's `Versions` component, the Client selects the
exact Version whose xRegistry-qualified BrowseName has the requested
`versionid` as its Name component. The Client calls `Open`, `Read` and
`Close` on that Version. It does not read a separate `VersionId` Property.

For Version metadata, the Client uses Read on that exact Version's Properties.
Its `Xid` MUST be the logical Resource `Xid` plus `/versions/<VID>`.

### 5.20. Replacing a Version document

The Client resolves or creates the exact Version under §5.18. When it
plans to call `Open(mode = 6)`, it requests `RequestFileOpen = false` or
closes a creation-time write handle without changes before opening the
file again. It replaces the complete byte stream with `Open(mode = 6)`,
`Write` and `Close`, not a partial patch. The
[staging, contention and commit rules](#451-concurrency-and-locking)
apply to the exact Version.

### 5.21. Deleting Versions

To delete a Version, the Client calls the exact Version Object's
`Delete(ExpectedEpoch: UInt32)` Method. Supplying
`0` disables only the epoch comparison. A nonzero value MUST equal that
Version's `Epoch`. The [deletion guards](#451-concurrency-and-locking) apply.
Only that exact Version is removed. A Versions collection subset follows
the [atomicity rules in §4.3](#43-entity-processing-rules). Each independent
`Delete(ExpectedEpoch)` Call targets one exact Version selected by `VersionId`.

Under OPC 30460-1 RC2, *Delete* (`sec-resourcetype-delete`), the Server MUST
reject deletion of the Resource's only Version with `Bad_InvalidState`.
When the Server deletes the default Version, it MUST select a new default
in the same operation under the
[Core default Version rules](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#default-version-of-a-resource),
including the sticky-default case in
[§5.14](#514-reading-and-updating-resource-metadata). If the Server does
not select a new default, it MUST return `Bad_InvalidState` without
deleting the Version.

When removing a Version from a surviving Resource, the Server MUST increment
the Resource's `MetaEpoch` and update `MetaModifiedAt` whether or not it
selects a new default Version. It does not increment any surviving Version's
`Epoch` unless that Version's own attributes are also modified.

## 6. Request flags

[Core rc4's Request Flags][core-flags] control processing and representation.
This binding maps them to operation choice,
Service parameters, Browse-result processing, continuation points, Read
`IndexRange`, Write options or Server capabilities, not transport-specific
request parameters.

Under RC2 *Request options and document representations*
(`sec-binding-options`), a domain operation declares the options and values
it accepts. The Server MUST return `Bad_NotSupported` for an option that
the operation does not accept. It MUST return `Bad_InvalidArgument` for a
disallowed value of an accepted option. In either case, the Server MUST NOT
commit a change. These rules apply to supplied options, not to a Client
shaping results locally.

| Flag, mode, or operation | OPC UA realization |
|---|---|
| [`inline`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#inline-flag) | The Client browses and reads the named child collections or Properties in one operation sequence. A domain export MAY inline server-side. |
| [`filter`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#filter-flag) | The Client evaluates predicates on available Browse fields or reads the applicable Properties, `Labels`, or `MetaLabels` for values it needs. |
| [`sort`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#sort-flag) | The Client orders results by the selected attributes under [§6.4](#64-sorting). Collection maps have no intrinsic order. |
| pagination | Browse continuation points and `BrowseNext` for collections. |
| [`doc`][core-doc] | [Core document-view serialization](#82-core-document-view-export). |
| [Metadata mode (`meta`)](#65-document-and-metadata-modes) | Metadata Property reads, not document byte reads. |
| Export operation (HTTP counterpart: [`GET /export`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/http.md#get-export)) | Serialization of the selected subtree as an xRegistry document. |
| [`epoch`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#epoch-flag) | This Core flag applies to single-entity deletes whose request does not carry the entity serialization. The Client uses the native delete guard in [§4.5.1](#451-concurrency-and-locking), including its exact-zero rule. Document and write preconditions are separate. |
| [`ignore`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#ignore-flag) | Server-side write option advertised in `Capabilities`; see [§6.2](#62-ignore-processing). |
| [`setdefaultversionid`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#setdefaultversionid-flag) | A domain operation selects the default in the same atomic write to one Resource, not through a subsequent Property `Write`. |
| [`specversion`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#specversion-flag) | Base Services have no `specversion` option. A domain operation can accept it to select the response edition under RC2 `sec-binding-options`. Separately, the Federation resolver checks the returned `SpecVersion` using Core rc4's case-insensitive major/minor and suffix comparison, ignoring patch differences. It reports `unsupported_version` for an incompatible source. |
| [`binary`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#binary-flag) | FileType reads already return raw bytes. When a Core serialization inlines a document, this flag selects `<RESOURCE>base64`. |
| [`collections`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#collections-flag) | For a Registry or Group result, the serializer emits the nested collection maps without the root entity's metadata and applies `inline=*`. Core defines the error for other targets (`bad_flag`). |

### 6.1. Filtering

A Client applies `filter` by browsing the collection folder and evaluating
predicates against the results where possible. If the documented mapping
identifies the relevant type and identifier, identity and collection
predicates can use BrowseName, NodeClass, TypeDefinition and target NodeId.
Otherwise the Client follows the model's identity mapping. A Version's
BrowseName identifies its Version ID. The Client obtains the owning
Resource ID through the ownership path in §4.2.

Additional Reads are needed only for dynamic label values or other
attributes absent from Browse results. For a label-value predicate, the
Client browses the candidate's applicable `Labels` or `MetaLabels`
`AttributesType` object and reads only the matching `<Attribute>` Property
Variable, if present. For predicates on fixed or domain Properties such as
`Name`, `CreatedAt` or `ModifiedAt`, it reads those Properties on the
remaining candidates and evaluates the predicate locally.

For [Federation selectors](../federation/spec.md#selectors), the resolver
matches the exact label key under §4.6. It compares literal values under
the [current Core equality rule](../../core/spec.md#filter-flag) governing
Federation, not the older general comparison language of the native rc4
binding. It applies Unicode 17.0.0 full default case folding to the whole
string without normalization or locale-specific rules. `*` and the empty
string are literal values; an absent label does not match. The resolver
MUST NOT require language labels. It MAY narrow candidates with a native
filter only if that preserves the shared result, including ambiguity.
Otherwise it compares locally.
To report a unique match, the Client needs every necessary Browse page and
Property read. BrowseName namespace indexes and Browse order do not supply
label values.

### 6.2. Ignore processing

The Server advertises `ignore` behavior in `Capabilities` and applies it
during Write, Call and FileTransfer processing.

When an operation supports and applies `ignore=epoch`, it suppresses only the
document `epoch` precondition in §4.3. It does not waive a nonzero UA
`ExpectedEpoch` comparison.

Standard Write and Call requests carry no arbitrary xRegistry option map.
A generic Client needing `ignore` semantics MUST use a server-defined
operation accepting write options, or omit the ignored attribute only
when omission is equivalent for that attribute and operation under Core.

The Server applies [§6](#6-request-flags): unsupported `ignore` gives
`Bad_NotSupported`; an unsupported value of an accepted `ignore` option
gives `Bad_InvalidArgument`. Neither failure changes state.

### 6.3. Inlining

The `inline` flag controls Browse depth and Property/document retrieval.
For `inline=*`, the Client recursively browses the selected subtree, reads
each entity's Properties and retrieves document bytes where the document
shape calls for them.

Inlining `capabilities` and `model` means reading the `Capabilities` and `Model`
`FileType` content on the Registry root. Inlining nested collections means
browsing the Group and Resource collection folders, their entries and exact
Versions under each `Versions` component, then serializing them into the parent
entity representation.

### 6.4. Sorting

Clients sort entries locally unless the Server documents an equivalent
order in `Capabilities`. This binding's Group, Resource and Version
collections are unordered maps keyed by identifier. A key present in
Browse results, such as BrowseName or DisplayName, needs no per-result
Read. A key based on fixed Properties such as `CreatedAt`, domain
Properties or labels requires reading
the corresponding values on candidate entries.

Browse position does not establish Version chronology or select the
default. A Server MAY expose a domain index Property if it needs
deterministic order.

### 6.5. Document and metadata modes

The `doc` flag selects document serialization, including the omission of
derived URL/count attributes where the xRegistry document shape omits them.
It selects a serialization mode, not a different OPC UA node.

The binding's `meta` mode selects Property access for Resources and
Versions. The logical Resource supplies Resource and Resource Meta views;
an exact Version supplies the Version view. A Client MUST NOT use metadata
mode to attempt byte-level partial document updates.

### 6.6. Pagination and ranges

Clients use Browse continuation points and `BrowseNext` to paginate
collections. Clients enumerate labels by browsing `Labels` or `MetaLabels`,
using continuation points as needed.

To retrieve document ranges, Clients set the `length` argument of file
`Read`, repeat reads from the current position and use `SetPosition` for
random access. These calls read byte chunks; they do not paginate a
collection. A Variable `Read` with `IndexRange` selects part of that
Variable's value, not file bytes.

Continuation points are session-scoped OPC UA state and are not serializable as
stable xRegistry identifiers. A protocol bridge MAY translate between another
binding's pagination tokens and OPC UA continuation points internally.

## 7. Value encoding

Native operations exchange typed OPC UA Values and StatusCodes, rather than
requiring transport headers and JSON envelopes. The binding uses JSON for
xRegistry document content: `Capabilities`, `Model`, possible model-source
or export payloads, and Resource documents with a JSON domain media type.

Clients and Servers that send native values MUST encode strings as OPC UA
`String`, timestamps as `DateTime`, and integer epochs as `UInt32`.
The Server MUST expose labels as `String` Property Variables under `Labels`
or Resource Meta `MetaLabels`. Federation targets are `ExpandedNodeId`,
and document bytes are `ByteString` chunks returned by `Read` on `FileType`.
Native-document numeric fields retain their declared exact numeric types.
In particular, an authored epoch in `MetadataDataType` uses
`NumberValueDataType`. The Server validates the native encoding and
declared types. It applies the integer and `UInt32` range checks only to a
document `epoch` it compares under [§4.3](#43-entity-processing-rules). An
ignored epoch, an epoch supplied on creation, or a null or absent epoch
does not supply a document precondition. These rules do not change the
native ABI or a separate `ExpectedEpoch` comparison.

When serializing a complete entity for export or a protocol bridge, base
Properties use the mappings in §4.6. Explicit domain mappings take
precedence over the proposed fallback there.

A Server MUST preserve unknown typed extension attributes that it accepts in
the native document or a domain mapping. It MUST use `Labels` or `MetaLabels`
only for string-valued labels. If it cannot preserve such an extension
attribute, it MUST reject the update.

## 8. Serialization / export-import

The exporter uses native `Browse`, `Read`, and FileTransfer results to
construct the [Core document view](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#doc-flag)
of the selected AddressSpace subtree. Those native results do not define
another JSON schema.

### 8.1. Native metadata and navigation

For a `RegistryType`, the implementation emits `registryid`, `specversion` and
mapped common attributes. It reads requested `capabilities` and effective
`model` from their mapped sources and preserves available `modelsource`
separately: the effective model is not necessarily the original source.
The model supplies Group collection names and singular ID attribute names;
a generic BrowseName guess does not.

For a logical Resource `ResourceType`, the implementation reads `VersionId`
for default selection and reads delegated
`Format`, `ContentType`, `Epoch`, `CreatedAt`, `ModifiedAt`,
`Labels` and other
default-Version Properties.
The Resource ID comes from the logical Resource's qualified BrowseName.
`ExternalReference` and `OriginRegistry` are Resource-scoped federation
state, not delegated Version Properties.

It adds authoritative Resource Meta from `MetaEpoch`, `MetaCreatedAt`,
`MetaModifiedAt`, `MetaLabels`, `MetaXref`, `MetaDefaultVersionSticky`,
`MetaReadonly`, `MetaCompatibility`, `MetaDeprecated` and domain Meta
Properties on the logical Resource. It browses exact `ResourceType` children
under `Versions` to serialize the Versions collection.

For an exact Version, serialization reads normal Version Properties
directly from that Object. Its qualified BrowseName supplies `versionid`;
the owning logical Resource's BrowseName supplies `<RESOURCE>id`.

For `MetadataResourceType`, serialization reads the declared metadata view
rather than assuming delegated FileType Properties or a `Versions` folder.
It preserves the admitted metadata and any domain-defined Meta projection
without manufacturing document bytes or authored fields.

For a document, the implementation uses FileTransfer on the logical Resource
for the selected default Version or on an exact Version. It places the
bytes in xRegistry `<RESOURCE>` or `<RESOURCE>base64` under the document
rules and selected encoding.

Without a defined retrievable Core API URL, metadata MUST use document-local
navigation. `self` locates the entity within the returned JSON document,
not within the OPC UA AddressSpace. For example, in a whole-Registry export,
an asset's `self` is `#/documents/main/assets/item`. Its Meta `self` is
`#/documents/main/assets/item/meta`. In a standalone Resource result they
are `#` and `#/meta`. Here `#` denotes the empty
[RFC 6901 JSON Pointer][json-pointer] selecting the document root.
The standalone `#/` example in Core rc4 would select an empty-name member,
not the document root.
The XID remains `/documents/main/assets/item` in either result.

The exporter follows [Core's document-view navigation rules][core-doc].
It omits `shortself` in document view. In API view the producer derives
[`shortself`][core-shortself] only when that capability is enabled.
Every emitted local pointer MUST resolve within the returned document.
Where a selected Core shape requires a
navigation target, the exporter MUST include that target
or use a defined API URL. If neither is available, it MUST report
`unsupported_operation`, not fabricate an `opc.tcp` URL or dangling pointer.

The native endpoint, Application URI, Registry-root NodeId, identifier
table context (see [§10.2](#102-structured-reference-resolution)) and
retrieval observations accompany serialized Core identity separately.
They are not components of `xid`. Equal XIDs in independent Registries do
not prove identity, even when two endpoints use the same NodeId identifier
string.

### 8.2. Core document-view export

A whole-Registry export MUST follow Core's
[`doc`][core-doc] and requested
[`inline`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#inline-flag)
semantics. The exporter preserves
each Meta entity's default-Version choice rather than choosing the greatest
Version ID or inferring ancestry from Browse order. Local aliases follow
Core's [`xref`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#cross-referencing-resources)
rules and do not require local Version storage. For a document-view
request addressing an alias's Versions collection or one of its Versions,
the resolver reports `unsupported_operation` and retains `cannot_doc_xref`
as the Core diagnostic. This does not prevent an authorized one-hop
read of the target document under [§10.1](#101-advertisement-and-registry-selection).

The exporter includes requested collections, including empty maps, after
completing their Browse continuation sequences. OPTIONAL counts, if
emitted, MUST describe the included collection. It preserves OPTIONAL and
empty labels and typed extension attributes, including structured catalog
advertisements as structured values.

When a selected export shape includes an inlined Version document, the
exporter uses Core's
[document attributes](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#resource-attribute-processing).
An exact-byte export SHOULD use raw
FileTransfer bytes and `<RESOURCE>base64`, including `""` for a zero-byte
document. JSON domain bytes are not the Resource's metadata. Reserializing
JSON does not preserve its original byte representation. Metadata-only
Versions MUST NOT gain `<RESOURCE>`, `<RESOURCE>base64` or a fake domain
URL.

`ResourceUrl` maps only to Core `<RESOURCE>url` when it actually identifies
the domain document with a defined retrieval mechanism. A linked export
preserves external documents as links. An
offline-complete export MUST obtain and include all declared documents in
its scope under policy. The exporter MUST NOT report a complete export
based on locators alone.
`ExternalReference` is not a Core JSON attribute. A documented extension can
preserve it as native provenance, or a permitted document read can
materialize its bytes, but it MUST NOT become `meta.xref`.

The baseline export makes multiple calls without an atomic snapshot.
Default selection, membership, Properties or document bytes can change
between calls. If traversal is incomplete or an inconsistency is detected,
the exporter MUST invalidate any assertion that the export is complete and
consistent.
Sections 10.4 and 11.1 define the resolver outcome.

Import creates or updates the same subtree. For locally stored document-backed
Resources without `xref`, the importer creates Group
folders, atomically creates each new logical Resource with its first
exact Version, and creates later exact Versions under `Versions`. It writes
document bytes and mapped Properties and updates exact Version `Labels` and
logical Resource `MetaLabels`.
For metadata-only Resources the importer uses the domain's atomic metadata
operation (§5.10). It preserves local aliases under §10.3.

The Server initializes entity identity and counters under
[§4.3](#43-entity-processing-rules). Import does not override `Xid` or
set the initial counter from a supplied document `epoch`. When the
import representation accepts supplied timestamps, the importer applies
that section's distinct creation and update rules for each timestamp owner.

Under [Core rc4's `xid` Attribute][core-xid] and RC2 `sec-binding-options`,
the exporter MUST preserve each entity's Registry-relative XID across
native access and document export. [Primer §8][primer-representations]
explains the design goal of symmetry across representations.

## 9. Events

### 9.1. Native event model and canonical types

An event-capable Server reports xRegistry changes through native OPC UA
EventTypes. It MUST NOT encapsulate a CloudEvent or another protocol payload
in the event body. OPC 30460-1 defines the concrete EventTypes and fields
([source and access boundary](#2-normative-references)).
The table shows this draft's mapping from the xRegistry Events revision
in §2 (`data.action` and CloudEvents `type`) to RC2 leaf EventTypes.
It is not the RC2 CloudEvents serialization table. The Resource `created`
and `updated` rows show the fields for a document-backed Resource with an
available default Version epoch. See [§9.2](#92-event-field-mapping) for
the limits of the public
field mapping.

| Canonical xRegistry type | OPC UA EventType | Additional fields |
|---|---|---|
| `io.xregistry.registry.created` | `RegistryCreatedEventType` | `Epoch` |
| `io.xregistry.registry.updated` | `RegistryUpdatedEventType` | `Epoch`, `Changed` |
| `io.xregistry.registry.deleted` | `RegistryDeletedEventType` | none |
| `io.xregistry.model.updated` | `ModelUpdatedEventType` | none |
| `io.xregistry.modelsource.updated` | `ModelSourceUpdatedEventType` | none |
| `io.xregistry.capabilities.updated` | `CapabilitiesUpdatedEventType` | `Changed` |
| `io.xregistry.group.created` | `GroupCreatedEventType` | `Epoch` |
| `io.xregistry.group.updated` | `GroupUpdatedEventType` | `Epoch`, `Changed` |
| `io.xregistry.group.deprecated` | `GroupDeprecatedEventType` when set or changed; `GroupUndeprecatedEventType` when removed | none |
| `io.xregistry.group.deleted` | `GroupDeletedEventType` | none |
| `io.xregistry.resource.created` | `ResourceCreatedEventType` | `Epoch`, `MetaEpoch` |
| `io.xregistry.resource.updated` | `ResourceUpdatedEventType` | `Epoch`, `MetaEpoch`, `Changed` |
| `io.xregistry.resource.deprecated` | `ResourceDeprecatedEventType` when set or changed; `ResourceUndeprecatedEventType` when removed | none |
| `io.xregistry.resource.deleted` | `ResourceDeletedEventType` | none |
| `io.xregistry.version.created` | `VersionCreatedEventType` | `Epoch` |
| `io.xregistry.version.updated` | `VersionUpdatedEventType` | `Epoch`, `Changed` |
| `io.xregistry.version.deleted` | `VersionDeletedEventType` | none |

The leaf EventType represents the canonical action natively. An event
consumer determines that type from `EventType` and the OPC 30460-1 model's
type hierarchy.

xRegistry Events, at the revision pinned in §2, defines a `deprecated`
event when a Group's `deprecated` object or a Resource's `meta.deprecated`
object is set, removed or updated. This draft maps setting or changing
the Group's `deprecated` object to
`GroupDeprecatedEventType` and removing it to `GroupUndeprecatedEventType`.
For Resource Meta, the corresponding types are `ResourceDeprecatedEventType`
and `ResourceUndeprecatedEventType`. The selected OPC UA EventType identifies
the transition; the removal transition does not add a separate xRegistry
event type.

RC2 itself uses xRegistry Events `v1.0-rc4` with the exceptions in
`sec-native-event-precedence`. Under RC2 *Event fields* and *CloudEvents
serialization* (`sec-event-fields`, `sec-cloudevents-serialization`), the
CloudEvents types for those transitions are `io.xregistry.group.deprecation`
and `io.xregistry.resource.deprecation`, respectively. The `*.deprecated`
names in the table belong to the later xRegistry Events edition.

`GroupDeprecatedEventType`, `GroupUndeprecatedEventType`,
`ResourceDeprecatedEventType` and `ResourceUndeprecatedEventType` MUST NOT
include `Changed`.

Under the xRegistry Events
[`group`](https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/events.md#group-events)
and
[`resource`](https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/events.md#resource-events)
event rules, the Server generates the corresponding update event for a
deprecation transition. In the native mapping, the Server emits
`GroupUpdatedEventType` or `ResourceUpdatedEventType` subject to the
[RC2 omission rule](#92-event-field-mapping) and
[final outcome rules](#94-interaction-and-emission-rules).
When present, the update event's `Changed` field
MUST include `epoch`, `modifiedat`, and `deprecated` for the Group, or
`meta.epoch`, `meta.modifiedat`, and `meta.deprecated` for the Resource.

For multiple deprecation changes, the Server applies
[§9.4](#94-interaction-and-emission-rules) per concrete EventType and
`Subject`. For example, setting and removing a deprecation object involve
different EventTypes. RC2 does not select a single transition across
those types by the order of the changes.

RC2 *Event sources and delivery* (`sec-event-sources-delivery`) governs
`XREG-Events`. The [later alias event rules][alias-events] and their
relationship to RC2 are described in [§9.2](#92-event-field-mapping).

`registry.created` and `registry.deleted` are STRONGLY RECOMMENDED under
the pinned Events specification when the Server exposes Registry
lifecycle. Descendant deletion events on whole-Registry deletion are
also STRONGLY RECOMMENDED.

Under RC2 *RegistryDeletedEventType*, the Server SHOULD emit the
descendant deletion events on whole-Registry deletion but MAY omit them
when their number would be excessive. This exception does not apply to
recursive deletion of a Group or Resource in a surviving Registry.

### 9.2. Event field mapping

The xRegistry Events edition in §2 defines the actions and emission
triggers mapped in §9.1. OPC 30460-1 RC2 defines the native `Changed` field and
additional native coalescing and precedence rules in §9.4. `Changed` is
not a common payload member of the pinned Events revision.

| Event field | OPC UA field | Mapping |
|---|---|---|
| `data.action` / CloudEvents `type` | `EventType` | NodeId of the concrete leaf EventType in §9.1 |
| CloudEvents `id` | `EventId` | The `BaseEventType.EventId`. A CloudEvents adapter encodes its bytes as a standard Base64 string. |
| native source | `SourceNode`, `SourceName` | Deterministic materialized OPC UA entity selected by the rules that follow |
| `data.registry` / CloudEvents `source` | `SourceUrl` | REQUIRED absolute xRegistry source URL copied from the Registry's `EventSourceUrl` |
| `data.xid` / CloudEvents `subject` | `Subject` | The entity's XID or the Registry-relative service path |
| `data.time` | `Time` | `BaseEventType.Time`, shared by every event from one logical interaction. A separate CloudEvents processor MAY supply a different context timestamp under the [pinned `time` rule][events-time]. |
| `data.epoch` | `Epoch` | Subject entity's final `epoch` value; see the Resource cases below |
| `data["meta.epoch"]` | `MetaEpoch` | One literal member of `data` under [Event Serialization][events-serialization], containing the subject Resource's final Meta epoch; see the Resource cases below |
| native change list | `Changed` | One-dimensional OPC UA `String` array |
| RC2 `xregcorrelationid` | `CorrelationId` | OPTIONAL RC2 interaction identifier under the response rules below |
| [`data.txid` / CloudEvents `xregtxid`][events-txid] | `TxId` | Proposed OPTIONAL OPC UA `String` field for the xRegistry transaction ID |

The event carries native AddressSpace provenance in `SourceNode` and
`SourceName`, separately from `SourceUrl` and `Subject`. The native source
is selected as follows:

- Registry, `model`, `modelsource` and `capabilities` events use the
  Registry root.
  `Subject` distinguishes `/`, `/model`, `/modelsource` and `/capabilities`.
- A Group event uses the corresponding `GroupType` node.
- A Resource event uses the corresponding logical Resource node.
- A Version event uses the corresponding exact Version `ResourceType` node
  when the Server exposes it. An alias-derived Version event without an
  exact Version Object follows the declared mapping described below.
- When the first-Version-created rule applies, the Resource-created event
  and the REQUIRED first-Version-created event use the same `Time` but
  distinct `SourceNode`, `SourceName` and `Subject` values.

In this draft's mapping of [later alias events][alias-events], `Subject`
identifies the alias Resource or its Version, not the target's entity.
If the alias does not
expose an exact Version Object for a REQUIRED Version event, the Server
MUST declare a native mapping for `SourceNode`, `SourceName` and the
notifier route before claiming support for that combination.
Target events are distinct. The later Events edition requires a Resource
update for the alias when the target is deleted, not deletion of the alias.

When deletion removes a materialized node, `SourceNode` and `SourceName`
identify that node as it was immediately before commit. After commit,
the Server routes the event through the nearest surviving notifier
without changing these fields. A derived alias Version deletion with no
materialized Version Object follows the declared alias event mapping.

On `created` and `updated` events for Registries, Groups and exact Versions,
`Epoch` MUST be present and MUST contain the subject's value at the end of
the interaction. It MUST be absent from `deleted`, `deprecated` and
`undeprecated` events, and from `model.updated`, `modelsource.updated` and
`capabilities.updated`.

For a document-backed Resource with an available default Version epoch,
the Server MUST report the final `Epoch` of that Version and the Resource
Meta `MetaEpoch` on `resource.created` and `resource.updated`, even when
only one changed. OPC 30460-1, *ResourceUpdatedEventType*
(`sec-resourceupdatedeventtype`), specifies the epoch of the Version
selected as default at the end of the interaction, even if the Server
exposes no exact Version Object for it. The Server uses zero only if
the committed epoch is zero. In the base mapping, `MetaEpoch`
MUST be absent from the other event types. Adding or removing a Version
changes `MetaEpoch`; modifying an existing Version does not, unless the
interaction also changes Resource Meta.

OPC 30460-1, *Event sources and delivery* (`sec-event-sources-delivery`),
limits the base Resource and Version event mappings to document-backed
Resources. A domain model can specify the event identity and fields for
metadata-only Resources.

If the final default Version's committed epoch is unavailable, RC2
*ResourceUpdatedEventType* requires the Server to omit the Resource update,
including a companion update. It MUST emit the events that other rules
independently require. It MUST NOT substitute `MetaEpoch`,
the Registry's epoch or zero. This exception applies to the update, not
to creation.

For example, deleting an alias target can leave the default Version's
epoch unavailable. RC2 omission and the later Events obligation to report
the alias update are separate. A claim to support both needs a documented
mapping satisfying both contracts. This draft does not define that
encoding or impose the later obligation on RC2-only implementations.

Under RC2 *XRegistryEventType* (`sec-xregistryeventtype`), the Server MAY
include `Changed` only on updated EventTypes that declare it, excluding
`model.updated` and `modelsource.updated`. When present, the unordered list
MUST contain all names the EventType requires. For entity updates it
uses canonical top-level xRegistry attribute names, not OPC UA BrowseNames
or values. For Resource Meta it uses `meta.`-prefixed names instead of bare
`meta`. The Server MAY list an attribute assigned its previous value.

The Server MUST NOT disclose a name the subscriber is not authorized
to see. If it cannot authorize disclosure of every name the rule covers,
including removed attributes, collection names, counts and capabilities,
it MUST omit the whole field for that subscriber rather than return a
partial list.

For a valid filter selecting `Changed`, omission yields null in the selected
slot. The Server MUST NOT remove the slot, report the omission as access
denied, add a suppression indicator or withhold an otherwise deliverable
notification solely because `Changed` is omitted. A present but inaccessible
field follows the [OPC UA field-status rules][ua-event-filter].

For document changes, the name is the domain Resource's singular attribute
name, not its `base64` serialization variant. On `CapabilitiesUpdatedEventType`,
a present `Changed` lists exactly the affected top-level capabilities.
If the Server includes `Changed` for a default switch, it MUST include
`meta.defaultversionid`, the other changed Meta paths and the deduplicated
names of all attributes with a non-null value in either default Version,
including `versionid`. The switch alone does not generate
Version update events. [§9.4](#94-interaction-and-emission-rules) defines the
names carried on parent updates.

Under RC2 *XRegistryEventType* (`sec-xregistryeventtype`), the Server
omits `CorrelationId` from events caused by RC2 base Methods. For an
interaction with a request and response, it MAY include `CorrelationId`
only if it also returns the same value in the response. For an interaction
without a response, it MAY include `CorrelationId`. A present value MUST
be nonempty, identical across the interaction's events and unique under
case-insensitive comparison for the Registry's lifetime.

The [proposed amendment](#2-normative-references) to the later Part 1
model uses `TxId` instead. It recommends supplying `TxId` even when the
response does not contain a transaction ID. For a successful
transaction-returning Method, the Server returns `Result.TransactionId`
and MUST use that value as `TxId` on every resulting event. The amendment
preserves that result field and its encoding and adds no result field to
other Methods.

Under the [Core transaction ID rules][core-txid], all events and results
that supply an ID for the same interaction MUST use the same value. A
CloudEvents adapter carrying `TxId` serializes that value in both
`data.txid` and the `xregtxid` extension. Under the proposal, the adapter
omits both fields when `TxId` is absent.

### 9.3. Event source URL

The `RegistryType` Property `EventSourceUrl` configures the REQUIRED event
`SourceUrl`. Its value MUST be an absolute xRegistry root URL such that
removing a trailing `/` and appending a `Subject` produces that subject's
absolute URL.
When configuring or adapting `EventSourceUrl`, the
[pinned Events `registry` clause][events-registry] recommends using the
Registry authority seen by the Client that established the subscription.

`EventSourceUrl` is REQUIRED only when the Server claims event-capable Server
conformance. It is not REQUIRED for read-only, writable or export-capable
conformance.

It is independent of the OPC UA endpoint URL, `ServerUri`, NodeIds,
BrowsePaths, `ExternalReference`, `ResourceUrl` and all native entity
identity. Changing an endpoint or moving the AddressSpace does not
implicitly change `EventSourceUrl`. Clients MUST NOT use the value to
resolve native OPC UA nodes.

`EventSourceUrl` locates the Registry for events; it is distinct from
its [Registry identity](../federation/spec.md#registry-identity).

### 9.4. Interaction and emission rules

The [compact mutation outcomes](#514-reading-and-updating-resource-metadata)
show epoch ownership and no-op behavior beside the metadata rules.

Under RC2 *Event interactions* (`sec-event-interactions`), the Server
groups events for each of the following as one interaction:

- A successful non-FileType Method Call that changes Registry state.
- All successful updates in one `Write` Service request.
- A successful FileTransfer `Close` that commits staged content.
- One reconciliation of Registry state with changes made by other means.
- Each atomic commit of internal changes outside the preceding cases.

Individual Write operations in one Service request MAY succeed or fail
independently. Grouping their events does not make the request an atomic
aggregate mutation. All events from one interaction MUST have the same `Time`.

For a Resource or Version file, the Server emits no event for staging
bytes. A committing `Close` updates the pinned exact Version even if the
bytes are unchanged. [§4.5.1](#451-concurrency-and-locking) governs the
write conditions, commit, handle lifetime and recovery after a lost reply.

When `CreateResource` or `GetOrCreateResource` creates a logical Resource,
the interaction atomically commits the Resource, `Versions` container
and first exact Version structural identities, `Xid` values, initial epochs and
timestamps. The Resource and Version `created` events have the same `Time` but
their respective logical Resource and exact Version sources and subjects. They
MUST NOT be deferred to, or coalesced with, a later FileTransfer `Close`.
Creating an additional Version of an existing Resource is not creation
of the logical Resource.

If the Method also returns a writable `FileHandle`, a later successful
`Close` after Write or EraseExisting is a separate interaction. It generates
`VersionUpdatedEventType` and, when the Version is the selected default,
`ResourceUpdatedEventType`. It MUST NOT repeat the earlier `created` events.

The Server emits no events when projecting persisted state at startup. It
MUST NOT emit a change event for a failed operation, an unchanged lookup,
a `Close` without write or truncation intent, or an abandoned transfer.
For a successful update, the Server MUST emit the applicable event even
if the resulting values equal their previous values. For reconciliation
after startup, it MUST report only changes committed by that batch.

The Server evaluates each `Subject`'s final outcome before emitting any
events. If the subject was absent both before and after the interaction,
its intermediate creation and removal produce no event for that subject.
The Server still emits updates that other rules independently require for
surviving parents that it did not create in the interaction.

The Server MUST emit at most one event per concrete EventType and `Subject`
in the interaction. A final deletion excludes creation and update events
for that subject. A final creation excludes its update event. These rules
apply even when RC2 permits omission of the creation or deletion event.
For repeated updates, a present `Changed` lists all names that
[§9.2](#92-event-field-mapping) requires across the interaction.

All Resource update triggers in this section are subject to RC2's
[unavailable-epoch exception](#92-event-field-mapping) and the final
outcome rules above. For a successful Version update the Server emits
`VersionUpdatedEventType` and, if that Version is the final default,
`ResourceUpdatedEventType`. For a successful default switch the Server
emits `ResourceUpdatedEventType`. The switch alone does not trigger
`VersionUpdatedEventType`.

When `model`, `modelsource` or `capabilities` changes, the Server MUST also
emit `RegistryUpdatedEventType` subject to the final outcome rules and the
[xRegistry entity event rules][entity-events]. When `Changed` is present,
one Registry updated event carries the applicable names of those attributes
changed in the interaction.

When the Server adds or removes a child, it MUST also generate the parent's
applicable `updated` event. The parent is the Registry for a Group, the
Group for a Resource and the Resource for a Version. A present `Changed` MUST
include `epoch`, `modifiedat`, the changed Group collection name and its count
attribute for a Registry update; `epoch`, `modifiedat`, the changed Resource
collection name and its count attribute for a Group update; or `meta.epoch`,
`meta.modifiedat`, `versions`, and `versionscount` for a Resource update.
If the same interaction creates or deletes the parent, its `created`
or `deleted` event MUST take precedence over `updated`. Thus, creating
the first Version with a Resource MUST NOT add a Resource updated event, and
deleting a Resource MUST NOT add a Resource updated event for its deleted
Versions.

For recursive deletion, Version events precede Resource events, Resource
events precede Group events, and Group events precede the Registry event.
When the Registry survives a Group deletion, the Server emits its Registry
update after the Group and descendant deletion events.
Events are reported only after the mutation commits, through a notifier that
survives deletion. Event payloads MUST NOT expose an intermediate state.

### 9.5. Event notification topology

Under RC2 *RegistryType*, *GroupType* and *ResourceType*, a Server claiming
`XREG-Events` MUST set `SubscribeToEvents` in the `EventNotifier` Attribute
of each Registry, Group, document-backed logical Resource and exposed
exact Version Object. It MUST expose all applicable direct `HasNotifier`
references: Server Object to Registry, Registry to Group, Group to logical
Resource, and logical Resource to each exposed exact Version. Intermediate
notifiers, including `Versions`, MAY supplement but MUST NOT replace those
links. The domain defines the notifier mapping for metadata-only Resources.

While the Registry root exists, its applicable descendant events are
available to event MonitoredItems on both the Server Object and that root.
The MonitoredItem's `EventFilter`, MonitoringMode, queue size and discard
policy apply, as do normal Subscription publishing and lifetime semantics.

Events caused by deletion of a monitored notifier are reported through the
nearest surviving ancestor notifier: a Version deletion uses its logical
Resource, Resource deletion uses its Group, Group deletion uses its Registry,
and Registry deletion uses the Server Object.

For recursive deletion, all deleted events use the nearest notifier
surviving the whole interaction. Because the Registry root does not survive
whole-Registry deletion, a Client needing `registry.deleted` or its
descendant `deleted` events MUST monitor the Server Object.

OPC 30460-1 declares the concrete events available from `RegistryType`,
`GroupType` and `ResourceType` through `GeneratesEvent`
References. For each supported mutation, Servers MUST preserve those
declarations on domain subtypes. Clients discover event capability by
browsing the notifier hierarchy, reading `EventNotifier`, following
`GeneratesEvent` and resolving concrete EventType NodeIds from the
companion model.

### 9.6. Subscription, discovery and filtering

A Client follows the channel and authorization rules in
[§4.1](#41-addressspace-root-and-service-model), including the
policy-controlled exception for event subscriptions with `None`.
A Client calls `CreateSubscription`, then `CreateMonitoredItems` for the
Server Object, Registry root or a narrower notifier. It monitors the
notifier's `EventNotifier` Attribute in Reporting mode with an `EventFilter`.
The Client receives notifications through `Publish` and acknowledges
sequence numbers in later Publish requests. It MAY use `Republish` while
the notification remains in the Subscription retransmission queue.

When finished, the Client SHOULD call `DeleteMonitoredItems` and
`DeleteSubscriptions`. Under the
[OPC UA `CloseSession` rules][ua-close-session],
closing a Session deletes its Subscriptions only if `deleteSubscriptions`
is true. Otherwise they can remain until expiry.

An `EventFilter` commonly selects `EventId`, `EventType`, `SourceNode`,
`SourceName`, `Time`, `SourceUrl`, `Subject`, `Epoch`, `MetaEpoch`, and
`Changed`. To select the transaction field, the Client uses the qualified
BrowseName exposed by the Server's model: `CorrelationId` for RC2 or
`TxId` for the proposed amendment. A retained NodeId does not make the old
BrowseName match; the [filter operand uses a BrowsePath][ua-filter-operand].
Example where clauses include:

- `OfType(<ResourceUpdatedEventType NodeId>)` for Resource updates
- `Equals(Subject, "/dirs/d1/files/f1")` for one xRegistry subject
- `GreaterThan(Epoch, 41)` combined with `OfType` for an EventType that has
  `Epoch`

OPC UA has no portable ContentFilter operator for unordered array
membership. To select a change such as `name`, the Client selects `Changed`,
restricts events through `OfType` and other scalar clauses, then tests array
membership locally. A Server MAY advertise a server-side membership filter
extension. A conforming Client MUST NOT depend on it. Since `Changed` has
no specified order, `IndexRange` is not a portable substitute.

### 9.7. Delivery lifetime and replay

Standard OPC UA Subscription queues, sequence numbers, acknowledgements and
`Republish` govern live event delivery and retransmission. This binding
requires neither event history nor durable replay, nor delivery after
Subscription deletion or expiry. `Republish` does not provide xRegistry
business-event replay.

A Server MAY provide Event History through standard OPC UA historical
access or a domain extension. Clients MUST discover and use that
capability separately.

## 10. Federation

The [common federation contract][federation] uses this binding's addressing
and read operations for native federation, without an HTTP facade. OPC
30460-1 defines `OriginRegistry`, `ExternalReference` and
`ResourceUrl` Properties as inputs. The following clauses describe their use
in Federation reads. For [downstream deployment](#107-downstream-deployment),
the sender calls the `FederationDeploymentType` Methods defined by OPC 30460-5.

### 10.1. Advertisement and Registry selection

An OPC UA advertisement identifies the binding with `binding: "opcua"` and
supplies a credential-free native UA endpoint URL. Its parameters select
the Registry root and, optionally, the expected application and transport:

| Parameter | Meaning |
| --- | --- |
| `registryroot` | REQUIRED portable NodeId of the selected Registry root. |
| `applicationuri` | OPTIONAL expected OPC UA Application URI, not a transport endpoint. |
| `transportprofileuri` | OPTIONAL expected UA transport profile URI. |

For example, this advertisement selects `FirstRegistry` on the application
`urn:example:ua:first` and requests the indicated UA TCP transport profile:

```json
{
  "binding": "opcua",
  "endpoint": "opc.tcp://ua.example.com:4840",
  "parameters": {
    "registryroot": "nsu=urn:example:registry;s=FirstRegistry",
    "applicationuri": "urn:example:ua:first",
    "transportprofileuri": "http://opcfoundation.org/UA-Profile/Transport/uatcp-uasc-uabinary"
  }
}
```

The resolver follows [Registry advertisement selection][catalog-selection].
It checks every advertisement's common fields before filtering or ranking.
The resolver reports `invalid_package` for credentials in an endpoint,
even on an unselected advertisement. It reports `policy_denied` if policy
denies an otherwise valid, explicitly selected advertisement.

For the selected `opcua` advertisement, the resolver checks parameter
names before values and before contacting the target. It MUST report
`unsupported_operation` for an unknown name. Otherwise it MUST report
`invalid_package` for a missing, null or malformed `registryroot` or a
malformed supplied URI parameter. The resolver MUST NOT strip a parameter
and retry or fall back to another advertisement after selection.

The `registryroot` value MUST use the
[Part 6 portable NodeId string form][ua-string]. Nonstandard namespaces use
`nsu=` rather than a stored `ns=` index; namespace zero uses only the
identifier, such as `i=85`. Namespace URI semicolons MUST be percent encoded
in the Part 6 NodeId string. The resolver parses that form and compares the
resulting namespace URI value exactly, without URI normalization. Because
application selection is separate, a root NodeId has no `svr=` or `svu=`
prefix. A null NodeId does not identify a Registry root.

Under caller policy, the resolver MUST select a supported transport and
endpoint, use OPC UA discovery where needed, and validate the application
and security context. If supplied, `applicationuri` MUST match the
discovered and authenticated application identity. If supplied,
`transportprofileuri` MUST match the endpoint's transport profile. The
resolver reports `unsupported_operation` if it cannot recognize or support
the [requested profile][catalog-transport] or cannot meet that constraint
at the selected endpoint. It MUST NOT drop the constraint.
An `https` endpoint alone does not imply an xRegistry HTTP facade.

To address the root, the resolver reads the target Server's
`NamespaceArray`, finds the exact namespace URI and constructs a
Session-local NodeId using the index for that URI. It MUST verify that
the node is an Object of a permitted concrete `RegistryType` subtype
under §4.2. It MUST NOT select the first Registry found at the endpoint.

A BrowsePath supplied by another discovery mechanism needs a defined
starting node, qualified elements and namespace-URI remapping. This version
does not define it as an additional advertisement parameter.

Before interpreting entities, the resolver reads `SpecVersion` and the
necessary model and capabilities. It applies the
[returned-version check](#6-request-flags) and reports `unsupported_version`
if the Core version is incompatible, or `unsupported_operation` if the selected
Registry lacks a usable model or the mapping needed for the request.
The root's `RegistryId`, the catalog entry's Resource ID, and the
Application URI identify different scopes. The Application URI names
the Server application, not the Registry at the selected root. When
an expected identity applies, the resolver reads the selected root's
`registryuri` through its documented mapping, such as `RegistryUri`.
It applies the
[Federation identity check](../federation/spec.md#registry-identity)
before resolving a target or returning a result. If the root read fails,
the resolver reports that failure. After a successful read, the resolver
reports `invalid_package` for a malformed `registryuri` or `integrity_error`
if the root does not supply `registryuri` or supplies a different valid value.

Section 4.2 maps common `entity`, `collection`, `model`, `capabilities` and
`document` requests. Resource document reads select the documented Core
default Version; Version reads select the exact Version. Catalog reads for
`categories` / `registries` use metadata Properties, including typed
Version extensions, not fabricated files.

[Federation Read Operations](../federation/spec.md#read-operations) requires
the origin XID of the exact Version that supplies the bytes or locator for
a successful `document` result. The following procedure illustrates how an
OPC UA resolver can establish that identity. A logical `Open`
selects the default at Open time, but the FileType handle alone does not
identify that Version. The resolver verifies the association through a
documented mapping, or resolves the default under a verified pin or
documented guarantee and opens the exact Version's file. For an exact
Version file read, the resolver verifies that the file belongs to that
Version. For a Core alias, it applies the authorized one-hop
mapping in [§10.3](#103-three-distinct-reference-mechanisms) to identify
the actual supplier. Matching `VersionId` or other samples before and after
`Open` do not prove which Version supplied the bytes. If returning a
locator, the resolver verifies that it belongs to the exact supplying
Version. It retains the selected Registry, view, and any revision pin.

In this mapping, the resolver reports `unsupported_operation` if an
otherwise valid result lacks exact supplier evidence and no more specific
failure or verified conflict applies. The resolver neither infers absence
nor falls back when this evidence is missing. The evidence identifies the
supplying Version; it does not establish a wider snapshot guarantee.

### 10.2. Structured reference resolution

When a Server claims `XREG-Federation` for a logical proxy or mirror, the
resolver first reads the logical Resource's read-only `OriginRegistry`. Its
`OriginDataType` has three scalar fields in order: `OriginUri`
(`UriString`), `ServerUri` (`UriString`) and `RegistryNodeId`
(`ExpandedNodeId`). Exactly one form MUST be authoritative:

- A nonempty configured or verified stable `OriginUri`, with empty
  `ServerUri` and null `RegistryNodeId`.
- Empty `OriginUri`, with a trusted logical Application URI in `ServerUri`
  and a non-null portable Registry-root NodeId in `RegistryNodeId`.

`RegistryNodeId` in the second form MUST identify a Registry Object of a
concrete `RegistryType` subtype, not a Resource or endpoint.
Unresolved Session-local namespace or Server indexes are
insufficient. A non-OPC-UA provider MUST use the stable `OriginUri` form;
it MUST NOT manufacture an application/root pair from a URL.
The resolver MUST validate the asserted origin against its configured or
verified provider binding before selecting a locator. The assertion alone
does not establish trust. URI comparison is exact, with no case folding,
trimming, percent decoding or other URI normalization.

When the stable `OriginUri` form is used and the source reports a
`registryuri` that can be disclosed, `OriginUri` MUST equal that value.
The native Application URI and Registry-root NodeId form remains valid.
It does not replace a separate identity check at the selected root.

A declared provider mapping can use the stable `OriginUri` form and an
authorized locator without a native UA reference when the provider is not
OPC UA. The resolver MUST verify the origin and target under that mapping.
It MUST NOT fabricate an `ExternalReference` or treat locator-only access
as meeting the native UA target checks below.

An `ExpandedNodeId` identifies a Node, not an endpoint. As defined in
[Part 4 section 7.16][ua-expanded], it contains `serverIndex`,
`namespaceUri` or `namespaceIndex`, `identifierType` and `identifier`.
It has no `ServerUri` member containing an `opc.tcp` endpoint URL.

For a native `ExpandedNodeId` from a source Server, the resolver MUST
perform these checks in order under RC2 Annex A and Part 4 §7.16:

1. The resolver interprets `serverIndex` in the **source Server's**
   `ServerArray` under [OPC UA's `ExpandedNodeId` rules][ua-expanded].
   Index zero identifies the source Server. The resolver reports
   `invalid_package` for an out-of-range index or missing table context.
2. The resolver derives the namespace URI under those same rules, using
   the encoded value's namespace table when only `namespaceIndex` is
   present. An explicit `namespaceUri` takes precedence over the numeric
   namespace index. The resolver does not transfer an unqualified source
   index to a target.
3. The resolver treats the application identity as an opaque,
   case-sensitive [Application URI][ua-uris]. It uses discovered or
   configured, policy-approved endpoint information for that application.
   It does not connect to the Application URI as an endpoint URL.
4. The resolver validates the target application's identity and security
   context against the trusted provider binding. It finds the exact
   namespace URI in the target `NamespaceArray` and constructs the
   target-local NodeId without changing the identifier type or value.
5. Before using the target as a Registry entity, the resolver verifies
   the target's Registry root, model, Core version, NodeClass, TypeDefinition
   ancestry, structural role
   and origin-relative XID. A logical `ExternalReference` MUST identify the
   remote logical Resource Object of FileType or a subtype, not a folder,
   exact Version or content-digest Variable. To select an exact Version of
   that Resource, the resolver uses its verified `Versions` hierarchy
   ([Section 4.2](#42-resolving-xregistry-xids-to-opc-ua-nodes)). If a domain
   mapping supplies an exact-Version remote locator, the mapping defines
   the input that carries it; this binding uses no base Property for that
   locator. A same-application target still needs the
   correct Registry-root check. The resolver reads file bytes with a new
   target-local handle under §5.13.1 only after these checks succeed.

A table index has meaning only in its captured context. The resolver remaps
indexes after reconnecting or selecting another Server. If the URI is
absent from the target Server's namespace table, the resolver reports
`not_found` without substituting namespace zero.
For storage without table context, Part 6 provides `nsu=` and, for an
application-specific reference, `svu=`. The `svu=` value is an Application
URI, not a connectable endpoint. The resolver parses the Part 6 string
form before comparing the resulting namespace and Application URI values.
It MUST compare those values exactly, without URI normalization.

For example, source `ServerArray[2] = "urn:example:ua:remote"` and source
`NamespaceArray[3] = "urn:example:registry"` can identify
`svu=urn:example:ua:remote;nsu=urn:example:registry;s=ItemV1`.
This example shows address remapping only; the identifier does not prove
the node's Resource or Version role.
One target maps that namespace to index 7, giving `ns=7;s=ItemV1`. Another
deployment maps it to index 2, giving `ns=2;s=ItemV1`. The Application URI,
namespace URI and identifier remain unchanged. The two endpoint URLs and
their namespace indexes are not serialized Core identity.

For de-duplication, the source key MUST contain the trusted origin, concrete
origin-relative XID and logical/exact role. The application/root form uses
both values, not Application URI alone. Equal XIDs or document bytes from
independent origins remain separate. An authorized locator change or table
reordering MUST NOT change the pinned origin, XID, role or remote Node
identity. A changed origin, including a switch between authoritative forms,
is a different source, not a reconnect.

### 10.3. Three distinct reference mechanisms

| Mechanism | Scope and semantics |
| --- | --- |
| Core [`meta.xref`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#cross-referencing-resources) | Same Registry, same Resource model type, one hop. Maps to `MetaXref`; Core defines target-attribute projection and source-relative identity/navigation. |
| `OriginRegistry` plus `ExternalReference` | Federation context and a remote logical Resource target for a UA provider. The resolver checks the `ExpandedNodeId` table context and target FileType under §10.2. Neither Property is a Core metadata alias. |
| `ResourceUrl` Property | A locator interpreted by the declared mapping and policy. It maps to Core `<RESOURCE>url` only when it identifies a Version's domain document. On a federation proxy it can locate an authorized provider, but establishes neither origin nor target identity. |

A local `xref` MUST remain the case-sensitive XID of a same-typed Resource in
the same Registry, represented by `MetaXref`. It MUST NOT be an absolute URI
or remote-node locator. Structurally identical Resource definitions do not
establish a shared type. Imported/shared types follow Core
[`ximportresources`](https://github.com/xregistry/spec/blob/v1.0-rc4/core/model.md#reuse-of-resource-definitions).
When the target is accessible, the Server exposes the Core-derived target
view under the source Resource's identity while retaining the source
`ResourceId`, `Xid`, self reference and `MetaXref`. It MUST NOT follow a
target `xref` transitively. When the target is inaccessible or dangling, the
source identity and `MetaXref` remain readable; the Server is not REQUIRED to
detect the condition or provide local Version storage. The source's minimal
serialization remains valid. `ExternalReference` MUST NOT substitute for
`MetaXref`.

A Resource describing remote bytes retains local metadata. Remote `Xid`,
`ResourceId`, `VersionId`, labels or Meta values MUST NOT silently overwrite
that local describing entity. To read the remote Registry intentionally,
the caller establishes a separate context. A domain can explicitly define
logical-identity relationships; equal XIDs in unrelated Registries do not
establish one.

On a logical proxy or mirror Resource using a native UA reference,
`OriginRegistry` and `ExternalReference` are Resource-scoped Properties.
The first is read-only and identifies the remote Registry context; the
second identifies the remote logical Resource. Neither is delegated through
the default Version.
Reading `ExternalReference` does not import remote metadata or Versions.
`ResourceUrl` is not an encoded NodeId either: this binding defines no generic
`opc.tcp` endpoint-plus-path or fragment syntax for document access.

The resolver rejects retrieval under an unsupported scheme or undocumented
convention and reports the outcome under the
[locator error mapping in §11.1](#111-federation-resolver-outcomes).
Implementations MUST NOT assume `ResourceUrl` and
`ExternalReference` are interchangeable spellings of one target. If both
are present, a declared mapping and policy determine their relationship
and selection. Arbitrary precedence does not resolve conflicting or
ambiguous targets.

`XREG-GroupFederation` is a separate OPTIONAL facet. Under RC2 *GroupType*
and *Federated Groups* (`sec-group-federation`), a federated Group owns
read-only `OriginRegistry` and `GroupUrl`. The latter is only a locator.
Before using a target the referencing Server verifies the provider binding,
trusted origin, collection-qualified Group XID and Group role. It checks
the native metadata identity against an independent Group observation.

- For a UA provider the Server also exposes a read-only `ExternalReference`.
  It maps the authenticated remote Application URI through its own
  `ServerArray`. In the authenticated provider Session it verifies the
  Registry root, concrete `GroupType` subtype and mandated domain subtype,
  the BrowseName's xRegistry namespace and the Group ID in its Name.
  Independently of the XID it verifies that the owning collection below
  that root has the expected `CollectionName` and organizes the exact Group
  through `Organizes`. A Resource, Version or Registry cannot substitute
  for the Group.
- For another provider the Server verifies the provider's observations
  without assuming a UA target or Session. It omits `ExternalReference`
  or supplies a null `ExpandedNodeId`.

The Server rejects selection before using the target if it cannot verify
the observations. RC2 `sec-group-federation` governs their permitted reuse.
For the same verified origin, collection-qualified Group XID and Group
role, the Server compares epochs and metadata in one fixed authorization
view selected by the trusted provider binding or domain configuration.
Relocation, reconnection, temporary unavailability or an observation
from another view does not replace the last verified baseline.

In the Federation mapping, the resolver reports `inconsistent_snapshot`
for a lower epoch or different metadata at an already observed epoch in
that view. If it cannot verify the comparison scope, it reports
`unsupported_operation` unless a more specific failure or verified
conflict applies. In either case it preserves the last verified observation.
An extension that distinguishes independently verified Group incarnations
and establishes new baselines for them is a proposal, not an RC2 reset
rule. A lower epoch does not establish a new incarnation.

### 10.4. Trust and live consistency

Catalog metadata, discovered endpoints and remote references supply
untrusted locators, not trust decisions. A `ResourceUrl`, a `ServerArray`
entry, a matching endpoint path or equal document bytes MUST NOT establish
origin identity or authorize a fetch. The origin binding is configured for
the provider and verified against the remote identity; untrusted reference
metadata establishes neither. The resolver checks destination, transport,
application certificate and authorization at every hop.
Credentials, user identity tokens and file handles MUST NOT be forwarded to
a remote Server by implication. After a policy, integrity or version
failure, the resolver MUST NOT weaken security or silently try another
advertisement.

Under OPC 30460-1, *Federated Resources* (`sec-resourcetype-federation`),
the Server MUST retain the selected origin and portable remote identity
with the owning logical Resource's federation record. On restore, the
Server MUST validate the exclusive origin form, agreement with its trusted
binding, XID, target role and portable Node identities. It MUST NOT repair
contradictory records, persist Session-local indexes as identity pins or
reinterpret an origin change as relocation. Restoring pins does not
authenticate a peer; fresh provider and Session checks precede use.
Group federation records follow the same origin and portable-identity rules.

Browse continuation points and FileTransfer handles belong to a live
Session. They supply neither portable pagination tokens nor immutable
revision identifiers. An `Epoch`, `NamespaceVersion` or publication date
does not pin a Registry snapshot.

For a live Browse/Read/FileTransfer capture, the resolver MUST retain the
scope and observations and disclose the lack of a cross-node atomic snapshot
guarantee. A pinned native document view guarantees only the selected
document and authorization view under §4.5, not a transaction over remote
providers or separately opened domain files.

To report a consistent capture, the resolver MUST have a verified pin,
an enforced lock, or a documented read guarantee that demonstrably covers
every dependency selected within the requested scope for the duration of
its read. When the requested scope requires a shared atomic cross-node
view, independent snapshots of those dependencies do not suffice. Equal
before-and-after samples alone do not establish consistency. For example,
an unchanged `Size` does not rule out a same-length rewrite between file
chunks.

If a necessary read fails, the resolver MUST report that specific failure.
For a verified conflict in membership, default selection, table mapping,
metadata or file contents during capture, it MUST report
`inconsistent_snapshot`. Otherwise, if the caller requires consistency and
the resolver lacks adequate evidence for the selected scope, it MUST
report `unsupported_operation`. An ordinary successful live read can
return its observations with the live
scope and limitations described above.
Per-node timestamps alone cannot establish cross-node atomicity.

The OPTIONAL [publication extension](../publication/spec.md) provides
retained exact Version documents rather than inferring a snapshot from
these live indicators. Its descriptors select Registry access with
`binding: "opcua"`, the endpoint and the parameters in §10.1, followed by an
exact Version XID. The adapter resolves that Version under the selected
Registry root using §4.2, then reads its raw document bytes using §5.13.1.
This applies to the manifest and captured Registry JSON as well as domain
documents. A captured Registry JSON Version is not the live multi-read
export in §5.3.
No HTTP facade, HTTP GET or standard UA context node is needed.

To open a publication channel, the adapter obtains the channel Meta's
`scope`, complete `head` and authoritative epoch in one coherent observation
under [Publication OPC UA Access](../publication/spec.md#opc-ua-access).
The domain mapping identifies the authoritative channel Meta counter.
The adapter uses a metadata-only Resource's `Epoch` only if that mapping
equates it to the channel's Core Meta `epoch`. A logical Resource Meta
mapping uses `MetaEpoch`, never a Registry or delegated Version counter.
If a declared mapping cannot supply that Meta state, or no such
mapping exists, the adapter MUST report `unsupported_operation`. If it
observes a mixed `head` or an epoch from a different update, it MUST
report `inconsistent_snapshot`. For other read failures, it
MUST apply [Section 11.1](#111-federation-resolver-outcomes). It MUST NOT
substitute the default Version or a live view.

The reader resolves `head.reference.version` in `head.reference.registry`,
which need not be the channel's Registry. It checks the manifest under
[Opening a Channel](../publication/spec.md#opening-a-channel), comparing
decoded scope strings exactly without URI normalization. The adapter
returns the checked publication open record to the caller and retains
it across reads under [Publication Open Record](../publication/spec.md#open-record).
That record defines the shared context, not a generic UA layout for the
Meta extensions.

Native write support is a separate capability. `head` is a structured Meta
extension, not a string label, so `MetaLabels.AddAttribute` cannot replace it.
An adapter can use a documented domain operation only if it atomically replaces
the complete `head` against the expected authoritative channel epoch and
meets the [head update rules](../publication/spec.md#head-update-rules). Ordinary
native-write support alone does not establish those publication guarantees.
A successful multi-Property Write or a client-side
read/write sequence does not prove atomic head replacement. An adapter
without that guarantee MUST NOT advertise writable publication support
and MUST report `unsupported_operation` for publication writes.
A zero expected epoch requires an atomic comparison against zero. A
Method in which zero disables the comparison cannot provide that guard.
After a timeout the publisher MUST read back and reconcile the same
channel's Meta before retrying a `head` update.
This extension assigns no new standard Method, Property or NodeId under
OPC 30460-1.

### 10.5. Namespace export is separate

[NamespaceMetadataType][ua-namespace] describes a namespace through, among
other members, an OPTIONAL `NamespaceFile` component of type
[AddressSpaceFileType][ua-address-file]. It does not discover arbitrary
Registries, enumerate the catalog domain or resolve an xRegistry XID.

If the OPTIONAL, parameterless `ExportNamespace` Method is available and
permitted, calling it updates the XML file represented by `NamespaceFile`.
The Client then uses the inherited FileType Open/Read/Close lifecycle:

```text
Call NamespaceFile.ExportNamespace()     -> status, no document output
Call NamespaceFile.Open(mode=1)          -> fileHandle
Call NamespaceFile.Read(fileHandle, ...) -> XML ByteString chunks
Call NamespaceFile.Close(fileHandle)     -> status
```

The Client explicitly requests `ExportNamespace` to refresh the file,
separately from ordinary read-only Registry discovery. If the Method is
unavailable, the Client can read only an exposed existing file and MUST NOT
report that it refreshed the file. This type defines neither a standard
direct-return `Export` Method nor a standard `Import` Method. Part 5 describes
vendor-specific import mechanisms.

### 10.6. OPC UA model alignment

This draft uses the xRegistry Core API, Events and transaction ID revisions
pinned in [§2](#2-normative-references). OPC 30460-1, Version 1.0.0 RC2,
defines the baseline model mappings used here; §9.2 describes the proposed
`TxId` amendment.

| Companion surface | Binding mapping |
| --- | --- |
| Resource Meta | `MetaXref`, `MetaDefaultVersionSticky`, `MetaReadonly`, `MetaCompatibility` and typed `MetaDeprecated`, alongside `MetaEpoch`, `MetaLabels`, `MetaCreatedAt` and `MetaModifiedAt`. |
| Same-Registry `xref` | `MetaXref` holds a case-sensitive same-typed Resource XID; the view derived from xRegistry Core retains the source identity and does not follow aliases transitively. |
| Federation | Resource-scoped `OriginRegistry` and `ExternalReference` identify remote origin context and target; neither substitutes for `MetaXref` or `ResourceUrl`. |
| Collections | Mandatory `GroupCollectionType` and `ResourceCollectionType` entry points carry exact plural model keys in `CollectionName`; entry identity includes its owning collection. |
| Metadata-only Resources | `XREG-MetadataResource` uses `MetadataResourceType`, read-only metadata and a sole Version, without a domain FileType or fabricated Versions hierarchy. |
| Group federation | `XREG-GroupFederation` verifies collection-qualified Group identity under the provider-specific rules in §10.3. |
| Names and identity | `Name` is OPTIONAL; the role-specific identifier supplies `DisplayName` when it is absent. |
| Capabilities | Raw `Capabilities` is authoritative; `CapabilitiesSnapshot` is the canonical typed view, while `CapabilitiesInfo` is a partial convenience view. |
| Labels and extensions | `AttributesType` carries string labels. The generic native view preserves extension JSON kinds and values; domain mappings use their declared UA DataTypes. |
| Structured document access | `XREG-StructuredDocuments` governs structured reads; `XREG-NativeWrite` adds Group and metadata-only Resource mutations. `XREG-NativeSnapshots` adds bounded snapshots and is REQUIRED by `XREG-StructuredDocuments` if any admitted document cannot fit in one `ReadRegistryState` response. These units complement FileType access. |
| Events and epochs | §9.1 maps later `deprecated` actions to RC2 transition EventTypes, separately from RC2's `deprecation` wire names. The Server rejects UInt32 counter exhaustion atomically with `Bad_OutOfRange`. |

OPC 30460-1 defines the members REQUIRED for each conformance unit a Server
claims. Its units govern `Name` optionality and the representation of
metadata-only Resources. The structured document units define when typed
reads, typed mutations, and snapshots are available. The operation
and transport mappings here describe how the cited drafts can be used
together.

A Server MAY expose local proxy or mirror Resources. Their local NodeIds,
`Xid`, `ResourceId` and any local `VersionId` remain local identities.
The remote XID and logical/exact role belong to the origin-scoped federation
record; they MUST NOT overwrite local identity to impersonate the origin.
A mirror with locally hosted Versions preserves the distinct local
hierarchy. A proxy that does not materialize Versions omits its local
`Versions` folder, and the Client browses at the verified remote logical
target. It MUST NOT fabricate local Version Objects implying locally
authoritative remote state.

### 10.7. Downstream deployment

`opcua-deploy/1` is an OPTIONAL profile for
[Federation downstream deployment](../federation/spec.md#downstream-deployment).
Federation defines the
[deployment authority and discovery](../federation/spec.md#deployment-authority-and-discovery),
[operations](../federation/spec.md#deployment-operations),
[shared data](../federation/spec.md#deployment-operation-data) and
[recovery rules](../federation/spec.md#recovery-and-synchronization).
An implementation claiming this profile MUST follow the OPC UA mapping
defined by OPC 30460-5, Sections 9 and 10.9, and summarized here. The
profile adds no Method or standard NodeId to OPC 30460-1 RC2.

A receiver claiming the profile MUST expose a `Deployment` component on the
configured Registry Object. The component MUST be of type
`FederationDeploymentType` or a subtype and expose all seven Methods below.
The BrowseNames of the component and its Methods use the provisional
OPC 30460-5 namespace `http://opcfoundation.org/UA/RegistryFederation/`.
This namespace replaces the one in earlier drafts of this binding. The
profile identifier alone does not identify the component.

The sender authenticates the Server application and selects the Registry
root configured independently of read discovery. Before calling any
deployment Method, the sender MUST resolve the namespace URI to its index
in the authenticated destination's `NamespaceArray`, use the qualified
BrowseNames to locate the component and its Methods, and verify the
component's type. The sender confirms the profile and limits through
`GetLimits`. Read discovery does not authorize deployment.

The receiver MUST accept deployment calls only over a SecureChannel with
`MessageSecurityMode` `SignAndEncrypt`. The receiver authenticates
the Session's user identity, maps it to the grant, and authorizes each
operation. The receiver binds each pending upload (stage) and precondition
token to the Registry, binding context, principal and grant generation,
not the Session ID.
Reconnecting with another principal does not transfer stage ownership.

The following table maps each Federation operation to a Method on the
`Deployment` Object. It lists the input arguments in OPC 30460-5 order.

| Operation | Method and input arguments |
| --- | --- |
| `limits` | `GetLimits()` |
| `inspectTarget` | `InspectTarget(TargetXid: String, Fields: String[])` |
| `begin` | `Begin(TargetXid: String, Mode: String, Descriptor: String)` |
| `inspectStage` | `InspectStage(TargetXid: String, StageId: String)` |
| `append` | `Append(StageId: String, Offset: UInt64, Chunk: ByteString)` |
| `commit` | `Commit(StageId: String, Token: String, Metadata: String)` |
| `abort` | `Abort(TargetXid: String, StageId: String)` |

`InspectTarget.Fields` is an array of distinct nonempty Version field
names. An empty array requests no fields. The sender supplies `StageId`
as a String argument to `InspectStage`. An empty `StageId` represents
an omitted `stage` member in the
[Federation `inspectStage` request](../federation/spec.md#deployment-operation-data).
`Descriptor` and `Metadata` carry the respective JSON values in strings;
`Descriptor` carries the four-character JSON literal `null` for a
metadata-only Version. A missing mandatory Method argument gives
`Bad_ArgumentsMissing` at the Call level (§11), not a JSON `null`.
For an admitted `Begin`, the receiver reports `invalid_request` for an
invalid descriptor encoding and `validation_error` for a descriptor
inconsistent with the effective model. `Offset` and `Chunk` carry the native
offset and bytes. For `Commit`, the receiver applies the
[conditional commit](../federation/spec.md#conditional-commit) checks,
including authorization and stage liveness before token comparison.
The receiver reports `stale_precondition` for a correctly bound token
that expired or whose guarded state changed, before validating against a
changed model.

Each Method has two output arguments, `StatusCode: StatusCode` and
`Result: String`, in that order. The sender checks the `Call` status for
the Method invocation separately from the operation `StatusCode`:

- A `Bad` invocation status gives no output arguments.
- If a well-typed invocation reaches the operation and the receiver can
  return a conforming result within the limits below, the invocation status
  is `Good` and the receiver returns both outputs. On success, the operation
  `StatusCode` is `Good` and `Result` contains the corresponding
  [JSON result](../federation/spec.md#deployment-operation-data). On
  operation failure, the invocation status is still `Good`. The operation
  `StatusCode` is the `Bad` status in the table below and `Result` contains
  a JSON object with one `error` member carrying the
  [Federation error](../federation/spec.md#deployment-errors).

The receiver MUST enforce `maxControlBytes` separately for the request and
response of every Method, including `GetLimits` and error results. It counts
the [OPC UA Binary][ua-binary] sizes of the argument values, including
String lengths, [array lengths][ua-arrays] and element encodings, but
excluding `Call` and Service framing. Negotiated UA limits also apply.

- Request: the sum of the sizes of all input values except `Append.Chunk`.
  `GetLimits` has zero input bytes. The receiver checks the raw bytes of
  `Append.Chunk` separately against `maxChunkBytes`.
- Response: eight bytes plus the UTF-8 bytes of the JSON in `Result`.
  The operation `StatusCode` and the String length each take four bytes.

Before making the [Core write](../federation/spec.md#conditional-commit)
durable and consuming the stage, the receiver MUST verify that the encoded
`Commit` success result fits `maxControlBytes` and the negotiated UA limits.
If it does not fit, the receiver MUST reject that execution without
changing Core or consuming the stage.

The receiver MUST NOT send an oversized result. If a request or result
exceeds the applicable size limit, the receiver returns `limit_exceeded`
with operation status `Bad_EncodingLimitsExceeded` if the error result
fits. If it does not fit, the invocation fails with a `Bad` status and
no output arguments.

If the receiver cannot establish whether `Commit` took effect, it MUST NOT
report a definitive operation error. The invocation fails without usable
outputs.

The sender checks both statuses and the shape of `Result`. A Service
failure, failed invocation, timeout, lost Session or missing or malformed
output leaves the sender without a usable operation result. If the sender
dispatched `Commit` and receives no usable result, the outcome is
indeterminate. The sender MUST NOT assume rollback, blindly repeat the
call or change bindings. Before another commit attempt, the sender MUST
follow the Federation
[recovery rules](../federation/spec.md#recovery-and-synchronization):

1. Obtain an authorized `Abort` result for the exact stage in the original
   commit's Registry, binding context, principal, grant generation and target.
2. Call `InspectTarget` for that exact target.

| Code | OPC UA operation status |
| --- | --- |
| `invalid_request` | `Bad_InvalidArgument` |
| `policy_denied` | `Bad_UserAccessDenied` |
| `not_found` | `Bad_NotFound` |
| `unavailable` | `Bad_ResourceUnavailable` |
| `stage_unavailable` | `Bad_InvalidState` |
| `stale_precondition`, `conflict`, `offset_mismatch` | `Bad_InvalidState` |
| `unsupported_operation` | `Bad_NotSupported` |
| `integrity_error`, `validation_error` | `Bad_InvalidArgument` |
| `limit_exceeded` | `Bad_EncodingLimitsExceeded` for size; `Bad_ResourceUnavailable` for quota |

The sender uses `Result.error.code` to distinguish errors with the same
status. For example, `Bad_ResourceUnavailable` can indicate a quota
violation (`limit_exceeded`). For an otherwise valid and authorized
`InspectTarget` request, if the receiver cannot establish the target state
and no more specific error applies, it reports the same status with
`unavailable`. An unknown state does not establish absence.

For example, the sender is authorized for live stage `upload-2`, which
expects offset zero and permits a two-byte chunk. The Call
`Append("upload-2", 0, ByteString(0x61 0x62))`
returns operation status `Good` with `{"nextOffset":"2"}`. Repeating
offset zero returns `Bad_InvalidState` with
`{"error":{"code":"offset_mismatch","nextOffset":"2"}}`. The receiver
accepts no additional bytes and does not disclose the offset to an
unauthorized caller. `CreateResource` with a file handle and ordinary
FileType `Close` do not satisfy conditional deployment commit.

## 11. Error handling

The Server reports OPC UA errors at the Service or individual operation
level. [Part 4 §5.12.2.2][ua-call] defines the `Call` result and
input-argument diagnostics. For structured Method results the Client also
checks the embedded `Result.StatusCode` under
[§4.5](#45-method-signatures-and-argument-mapping).
If an xRegistry error includes structured details, the Server SHOULD
include additional information in OPC UA DiagnosticInfo or an available
domain-specific error payload.

The following table illustrates how xRegistry error conditions correspond
to OPC UA StatusCodes. A more specific StatusCode defined by the governing
OPC UA specification takes precedence. [Part 4 §5.12.2.4][ua-call-status]
governs Call failures, [§5.11.4.4][ua-write-status] governs Variable writes
and [§7.38.2][ua-status] defines common StatusCodes.

| xRegistry error condition | OPC UA StatusCode |
|---|---|
| API function or entity target not supported (`api_not_found`) | `Bad_NodeIdUnknown`, `Bad_BrowseNameInvalid` or `Bad_NotSupported` |
| action not supported for an existing node | `Bad_NotSupported` or `Bad_MethodInvalid` |
| entity not found | `Bad_NodeIdUnknown` or `Bad_NotFound` where available |
| Call `objectId` names no node | `Bad_NodeIdUnknown` |
| Call `methodId` does not identify a Method for that Object | `Bad_MethodInvalid` |
| A valid Method is not executable | `Bad_NotExecutable` |
| Call or Method requires a stronger channel mode | `Bad_SecurityModeInsufficient` |
| invalid relative identifier segment or malformed identifier | `Bad_BrowseNameInvalid` or `Bad_InvalidArgument` |
| mandatory attribute missing | `Bad_InvalidArgument` |
| invalid attribute value | `Bad_InvalidArgument`, `Bad_TypeMismatch` or `Bad_OutOfRange` |
| Group or Resource identifier conflicts in §§5.7 and 5.12 | `Bad_InvalidArgument`; other identifier errors follow the operation's result contract |
| Strict creation finds an existing target | `CreateResource` returns `Bad_NodeIdExists` for the exact pair. RC2 `CreateGroup` requires a Bad Call status without specifying one code. |
| Variable does not allow writing | `Bad_NotWritable` |
| User lacks permission to write the Variable | `Bad_UserAccessDenied` |
| Resource document not readable | `Bad_NotReadable` or `Bad_InvalidState` |
| missing body or missing document bytes | `Bad_InvalidArgument` |
| unsupported metadata mode | `Bad_NotSupported` or `Bad_InvalidArgument` |
| partial update attempted on document bytes | `Bad_NotSupported` |
| Operation does not accept an option, including `filter` or `ignore` | `Bad_NotSupported`; no change (§6) |
| Disallowed value of an accepted option | `Bad_InvalidArgument`; no change (§6) |
| Nonzero `ExpectedEpoch` on `Delete` or a label Method with an unavailable or different committed counter | `Bad_InvalidState`; see [§4.5.1](#451-concurrency-and-locking) |
| `AddAttribute` cannot project the key, or `RemoveAttribute` finds the label absent after a passed or disabled comparison | `Bad_InvalidArgument`; no change (§§4.5.1, 4.6) |
| Nonzero `Request.ExpectedEpoch` for `WriteMetadata` or `ApplyChanges` with an unavailable or different target epoch, or for `WriteMetadata` on an otherwise permitted create | `Bad_InvalidState`, subject to authorization and the simultaneous-error rules in [§4.5](#45-method-signatures-and-argument-mapping) |
| `WriteMetadata` checks an invalid or mismatched numeric document `epoch` | Bad `Result.StatusCode`; no change. A valid mismatch corresponds to `mismatched_epoch` ([§4.3](#43-entity-processing-rules)). |
| `Delete` would violate Version or default-Version constraints, or remove an entity before its `deprecated.removal` time | `Bad_InvalidState` (§§4.5.1, 5.21) |
| `BrowseNext` continuation point invalid or expired | `Bad_ContinuationPointInvalid` |
| Invalid `ReadRegistryState` continuation point, unavailable committed epoch on an initial read or `OpenSnapshot`, or nonzero `OpenSnapshot` guard mismatch | `Bad_InvalidState`, subject to §4.5's simultaneous snapshot-capacity exception |
| native snapshot handle or token invalid, expired or consumed | `Bad_InvalidState` |
| native snapshot capacity or continuation capacity exhausted | `Bad_ResourceUnavailable` or `Bad_NoContinuationPoints`, respectively |
| REQUIRED Method argument absent | `Bad_ArgumentsMissing` |
| FileType file handle invalid or Read length non-positive | `Bad_InvalidArgument` |
| file is locked or concurrently modified | `Bad_InvalidState` or `Bad_ResourceUnavailable` |
| external federation node absent or target communication failed | `Bad_NodeIdUnknown`, `Bad_NotFound` or `Bad_CommunicationError`, distinguishing absence from transport failure |
| Server cannot preserve accepted extension attribute | `Bad_NotSupported` |
| operation exceeds Server limits | `Bad_TooManyOperations`, `Bad_EncodingLimitsExceeded` or `Bad_OutOfMemory` |

A Bad embedded result from a structured mutation guarantees that operation
committed no state change. An unusable response is not a Bad embedded
result. For a Write Service request, individual Write operations MAY succeed
or fail independently; grouping their events does not make the request an
atomic aggregate mutation.

For a user permission denial the Server reports `Bad_UserAccessDenied`.
`Bad_SecurityChecksFailed` denotes a security verification error.
OPC 10000-4 governs authentication and SecureChannel failures.

### 11.1. Federation resolver outcomes

[Federation Errors](../federation/spec.md#errors) defines the common
resolver outcomes and requires retaining available underlying diagnostics
without exposing credentials. The table illustrates their application to
native OPC UA observations. The resolver retains the original Service,
operation or Method StatusCode, argument diagnostics and cleanup failures.
A successful Service result does not override a failed node read or
Method result.

| Native observation or local condition | Resolver outcome |
| --- | --- |
| No supported binding matches the choice under [Registry selection][catalog-selection] | `unsupported_binding`, subject to the explicit policy-denial rule |
| Unknown parameter on the selected advertisement, or unsupported requested `transportprofileuri` | `unsupported_operation` without dropping the constraint or retrying another advertisement |
| Malformed common advertisement fields, or invalid recognized parameters after checking selected parameter names (§10.1) | `invalid_package` |
| Unsupported returned Core `SpecVersion` | `unsupported_version` |
| Missing mapping, `Bad_NotSupported` or `Bad_MethodInvalid` for a requested operation | `unsupported_operation` |
| Cannot verify the exact Version supplying an otherwise valid document result, or cannot verify Group comparison scope when the read depends on it | `unsupported_operation` |
| Model has `hasdocument: false` for a document request | `unsupported_operation`, before Open |
| Document-view request for an alias's Versions collection or one of those Versions | `unsupported_operation`, retaining Core `cannot_doc_xref` (§8.2) |
| `Bad_NodeIdUnknown` or `Bad_NotFound` for the requested existing-context target | `not_found` |
| Valid advertised root is confirmed absent | `not_found` at root selection, not a miss for the requested entity |
| Advertised root exists but has the wrong NodeClass or type ancestry | `invalid_package` |
| Multiple matching roots or selector results, or a projected attribute path collision under the §4.6 proposal | `ambiguous` |
| `Bad_UserAccessDenied`, `Bad_SecurityChecksFailed`, `Bad_SecurityModeInsufficient` or local destination-policy rejection | `policy_denied` |
| Expected application identity or declared document digest mismatch | `integrity_error` |
| Expected Registry identity after a successful root read | `invalid_package` for malformed `registryuri`; `integrity_error` for an omitted or different valid identity (§10.1) |
| Malformed reference, out-of-range source table index, invalid input or `Bad_InvalidArgument` | `invalid_package` |
| Missing target namespace URI | `not_found`; the resolver does not substitute namespace zero |
| `Bad_ContinuationPointInvalid`, verified conflict in the selected state (including verified Group rollback), premature EOF, or incomplete capture with no more specific cause | `inconsistent_snapshot` |
| `Bad_InvalidState` for an invalid, expired or consumed handle or token of a selected native snapshot read | `inconsistent_snapshot` |
| Byte/page budget, `Bad_TooManyOperations` or `Bad_EncodingLimitsExceeded` | `limit_exceeded` |
| Known native snapshot or continuation capacity exhaustion, including `Bad_ResourceUnavailable` or `Bad_NoContinuationPoints`, respectively | `limit_exceeded` |
| `Bad_CommunicationError`, `Bad_Timeout`, `Bad_SessionClosed`, `Bad_SessionIdInvalid` or `Bad_ResourceUnavailable` | `unavailable`, with incomplete-capture context when applicable |
| Known file contention reported as `Bad_NotReadable`, `Bad_NotWritable` or `Bad_InvalidState`, when no locator is used | `unavailable`, not an empty document or implicit redirect |

A declared external-document locator is a separate retrieval path under
[§10.3](#103-three-distinct-reference-mechanisms). Neither `Bad_NotReadable`
nor `Bad_InvalidState` supplies a locator or authorizes following one. If
the resolver uses a declared locator, it applies the retrieval and policy
rules for that mapping. The resolver reports `unsupported_operation` for
a known unsupported mapping, `policy_denied` for an actual denial, and
`unavailable` for an authorized, supported path that cannot supply the bytes
unless a more specific outcome applies. A locator that the resolver does
not follow does not change a known access, lock or retrieval failure.
A retrieval failure is not an empty document
or evidence that the Resource is absent.

The resolver reports a known cause before classifying its effect as incomplete
capture. It uses the mapping for the operation, not the StatusCode alone.
For example, an invalid continuation point is not an exhausted continuation
budget, and a file lock is not an invalid retained snapshot handle.

If cleanup fails after a read failure, the resolver keeps the read failure
as primary and retains the cleanup diagnostic. If only a read handle's
`Close` fails, the resolver applies the mapping for that operation first.
For a Bad or Uncertain read or read-cleanup status with no applicable
mapping, the resolver reports `unavailable` with the original diagnostic.
It does not treat that status as Good.
A normal dangling local `xref` retains Core serialization; it does not
mean the source Resource is missing. An explicitly requested early stop
cannot prove that a label selector has no match. For an expired or invalid
Browse continuation point, the resolver fails the current read and applies
the release rules in [§4.7](#47-supported-operations-discovery-and-pagination).

## 12. OPC 30460-1 Profiles (Informative)

This section is an informative guide to the capabilities described in
this document and the OPC 30460-1 conformance units that govern them.
OPC 30460-1 defines the profiles and their criteria.

For read-only access in the document-backed mapping, a Server meets all
of the following conditions for the applicable roles:

- Exposes a root of a concrete `RegistryType` subtype.
- Exposes readable `Capabilities` and effective `Model` FileTypes.
- Exposes supported Group and Resource collection folders under §4.2,
  even when empty, using concrete Group and Resource entry subtypes.
- Exposes each logical Resource as a concrete `ResourceType` domain subtype.
- For each locally stored non-alias Resource, exposes a `Versions` component
  of a concrete `ResourceVersionsType` subtype. Its exact Versions use
  the same concrete subtype as the logical Resource.
- Supports Browse and Read sufficient to retrieve the declared metadata and
  collections.

For a document-backed Server, read-only conformance uses OPC 30460-1's four
baseline units: `XREG-Registry`, `XREG-Group`, `XREG-Resource` and
`XREG-Identity`. The hierarchy bullet applies to locally stored, non-xref
document Resources; local xrefs and unmaterialized remote proxies use the
explicit exceptions in §10.

For document-bearing Resources, read-only conformance also requires
`Open`/`Read`/`Close` sufficient to retrieve the declared documents.
Document-backed Servers MUST NOT expose Group-level exact-Version aliases.
A metadata-only domain instead declares its applicable units and uses
`MetadataResourceType`, collection-qualified identity, coherent metadata
reads and any REQUIRED native-access facets. It need not expose the
document-backed Resource/Version file hierarchy or fabricate domain bytes.

OPC 30460-1's REQUIRED fields depend on the claimed conformance unit:

| Conformance unit | REQUIRED members relevant to this binding |
| --- | --- |
| `XREG-Registry` | `RegistryId`, `Xid`, `Epoch`, `CreatedAt`, `ModifiedAt`, readable `SpecVersion`, authoritative raw `Capabilities` and effective `Model` FileTypes, and supported Group and Resource collection entry points under §4.2. |
| `XREG-Group` | Qualified BrowseName carrying `GroupId`, `Xid`, `Epoch`, `CreatedAt` and `ModifiedAt`; no separate `GroupId` Property. |
| `XREG-Resource` | For a local document Resource: qualified BrowseName carrying `ResourceId`, `Xid`, selected default `VersionId`, `MetaEpoch`, `MetaReadonly`, `MetaCreatedAt`, `MetaModifiedAt` and a `Versions` folder with at least one Version. Each Version MUST provide its qualified BrowseName carrying `versionid`, `Xid`, `Epoch`, `CreatedAt` and `ModifiedAt`; neither role exposes a separate `ResourceId` Property, and exact Versions have no `VersionId` Property. An xref Resource MUST provide its own identity, `Xid` and `MetaXref`; an accessible target supplies the Core-derived view, including `MetaReadonly`, while a dangling target MAY expose only the source identity and `MetaXref`. |
| `XREG-Identity` | Stable NodeIds and XIDs distinguish materialized Groups, logical Resources and exact Versions within the Registry. Entry IDs are scoped to their owning collections (§4.2). |
| `XREG-MetadataResource` | `ResourceId` and the read-only `Metadata` FileType. The model constants in §5.10 are not Properties. |
| `XREG-Collections` | Multiple named Group collections with `CollectionName` on the folder. `XREG-Registry` requires entry points even for a single or empty collection. |
| `XREG-Federation` | Immutable logical-Resource `OriginRegistry`, authorized locators and, for UA providers, verified logical or exact FileType target roles under §10. |
| `XREG-GroupFederation` | Group-owned `OriginRegistry` and `GroupUrl`, provider-specific `ExternalReference` and verification of the collection-qualified Group in the fixed comparison view (§10.3). |

Locator-only access through a non-UA provider mapping does not by itself
qualify for `XREG-Federation`.

`Name`, `Description`, `Documentation` and `Labels` are OPTIONAL in
these units. `XREG-Identity` does not make `Name` mandatory. For a metadata-only
catalog Resource, a Server MUST NOT claim `XREG-Resource` unless the Resource
meets that unit's document-backed contract. If a Server claims
`XREG-MetadataResource` for the Resource, the Resource MUST meet that unit's
requirements.

Under `XREG-Registry`, the Server MUST expose the readable effective `Model`
FileType despite its `Optional` ModellingRule (§5.1).
`XREG-Capabilities` requires the canonical
`CapabilitiesSnapshot` in addition to the Mandatory raw capabilities FileType.
OPC 30460-1's Writable profile adds
`XREG-Registration`, `XREG-Attributes` and `XREG-Capabilities` to the four
baseline units. Full additionally includes `XREG-Events` and
`XREG-Federation`. Metadata-only, Group-federation and
native-document units are independent additions, not implicit requirements
of those profile URIs. The xRegistry Structured Document Access Profile
requires `XREG-StructuredDocuments` and `XREG-NativeSnapshots` with
`XREG-Registry` and `XREG-Identity`. The xRegistry Writable Structured
Document Access Profile also requires `XREG-NativeWrite`.
A profile name alone is not evidence that operations are available or
authorized.

In addition to read-only access, the writable mapping uses all applicable
operations below:

- The applicable creation and mutation operations (`CreateGroup`,
  `GetOrCreateGroup`, `CreateResource`, `GetOrCreateResource`, `Delete`, and
  `AddAttribute` / `RemoveAttribute` with `ExpectedEpoch` on each applicable
  `Labels` or `MetaLabels` container).
- Writable Properties.
- `Open`, `Write`, and `Close` on `ResourceType`, `Capabilities` and
  `Model` where document replacement is mutable.

For FileTransfer handle binding and contention, see
[§4.5.1](#451-concurrency-and-locking).

The Server MUST apply the channel mode and authorization rules for each
supported mutation under [§4.1](#41-addressspace-root-and-service-model).

For export, a Server implements the request-flag mappings it advertises in
`Capabilities`: Browse continuation point pagination, Browse-result
filtering and Core document-view export.
That export includes correct local pointers, distinct Meta/Version state
and unexpanded local `xref` under §8.

Under OPC 30460-1, a Server claiming `XREG-Events` MUST expose
`EventSourceUrl`, the notifier hierarchy and
`GeneratesEvent` declarations. It MUST generate the events that the
RC2 EventType clauses require for supported mutations, subject to RC2's
omission, coalescing and ordering rules. It MUST support standard OPC UA
event subscription and delivery under §9. The [mapping to later xRegistry
Events](#92-event-field-mapping) is separate from RC2 conformance.

Registry lifecycle events and descendant events on whole-Registry
deletion are STRONGLY RECOMMENDED under the pinned Events specification.
Descendant events for recursive Group and Resource deletion are
REQUIRED under §9.1.
`XREG-Events` is OPTIONAL, not REQUIRED for read-only, writable or
export-capable conformance.

A Client using the baseline mapping uses the
[operation model](#41-addressspace-root-and-service-model),
[XID mapping](#42-resolving-xregistry-xids-to-opc-ua-nodes),
[document serialization](#8-serialization--export-import), and
[StatusCode rules](#11-error-handling).

A Client MUST follow the advertised document-backed, metadata-only or
proxy mapping. A missing `Versions` folder alone does not identify another
layout.

Event support follows the [event mapping](#9-events) and is separate from
the baseline Client mapping.

A federation Client using the mapping in §10 implements portable root and
reference resolution, literal selectors, necessary Browse continuation
sequences, FileTransfer cleanup and explicit resolver errors. It
distinguishes Application URI, endpoint, namespace URI, Session-local
NodeId, Registry-root selection and Core XID. It rejects unsupported Core
versions and discloses incomplete or non-atomic live captures.

A conforming implementation MUST NOT assume additional node or Method names.
The members it needs MUST come from OPC 30460-1, the normative OPC UA Parts in
§2, or an explicitly documented domain mapping.
The standard Server and namespace tables come from Part 5.
Federation introduces no ReferenceType or Registry-discovery Method.

## Annex A — Correspondence to the xRegistry HTTP binding (informative)

This informative annex maps OPC UA operation concepts to their counterparts
in the peer xRegistry HTTP binding. It assumes familiarity with that binding.
The rows show conceptual correspondence; each binding defines its own
operation guarantees. The OPC UA API is not derived from the HTTP methods
or paths in the table.

The creation, delegation and Version-file rows describe document-backed
Resources. Metadata-only domains use §5.10's metadata view, sole-Version
selection and declared atomic registration operations; their deletion
checks metadata `Epoch`, not `MetaEpoch`. Group operations always select
the declared collection under §5.7. Neither a sequence of UA Calls nor this
correspondence table establishes atomic HTTP replacement or collection
deletion semantics. A plain Property Write does not carry an
`ExpectedEpoch` argument. The Client uses the supported precondition
mechanism for the operation under [§4.3](#43-entity-processing-rules) and
[§4.5.1](#451-concurrency-and-locking).

| xRegistry operation | OPC UA operation in this document | HTTP binding method and path |
|---|---|---|
| Read Registry | `RegistryType` Property reads and browsing of Group collection folders (§5.1) | `GET /` |
| Replace or partially update Registry attributes | Mutable `RegistryType` Property writes, `Labels.AddAttribute`/`Labels.RemoveAttribute`, and processing of any supplied nested Groups (§5.2) | `PUT /`, `PATCH /` |
| Process Group collections at the Registry root | Creation or lookup under the collection rules in §5.7, followed by Group Property writes (§5.2) | `POST /` |
| Export Registry document | Browse, Read, and serialization of the `RegistryType` subtree (§5.3, §8) | `GET /export` or `GET /?doc&inline=*,capabilities,modelsource` |
| Read capabilities | Canonical typed `RegistryType.CapabilitiesSnapshot` or `Open`/`Read`/`Close` of complete raw JSON `RegistryType.Capabilities`; `CapabilitiesInfo` is a partial view (§5.4) | `GET /capabilities` |
| Read offered capabilities | The domain-defined target, for example a domain Property or a section of `Capabilities` JSON. Documentation alone does not provide a machine-readable target (§5.4). | `GET /capabilitiesoffered` |
| Replace or partially update capabilities | Full file replacement with `Open(mode = 6)`/`Write`/`Close`, or a supported native/domain patch (§5.5) | `PUT /capabilities`, `PATCH /capabilities` |
| Read model | `Open`/`Read`/`Close` on `RegistryType.Model` (§5.4) | `GET /model` |
| Read model source | A domain model-source target or documented section of the `Model` JSON document (§5.4) | `GET /modelsource` |
| Replace model source | A write to the domain model-source target, if supported (§5.5) | `PUT /modelsource` |
| List a Group collection | Browse of `GroupType` entries in the selected `GroupCollectionType` folder (§5.6) | `GET /<GROUPS>` |
| Create or update a Group collection subset | Resolution or creation of `GroupType` children, then Group Property writes (§5.7) | `PATCH /<GROUPS>`, `POST /<GROUPS>` |
| Delete a Group collection subset | A documented atomic mapping, if supported. Separate `Delete(ExpectedEpoch)` Calls are independent (§4.3, §5.9). | `DELETE /<GROUPS>` |
| Read a Group | `GroupType` selection by BrowseName, then Property reads and browsing of Resources (§5.8) | `GET /<GROUPS>/<GID>` |
| Replace or partially update a Group | Creation under the collection rules in §5.7 if needed, mutable Group Property writes and OPTIONAL `Labels.AddAttribute`/`Labels.RemoveAttribute` | `PUT /<GROUPS>/<GID>`, `PATCH /<GROUPS>/<GID>` |
| Process Resource collections under a Group | Resolution or creation of logical Resources and exact Versions, then writes to Version documents/Properties/`Labels` or logical Resource Meta Properties/`MetaLabels` (§5.7) | `POST /<GROUPS>/<GID>` |
| Delete a Group | `Delete(ExpectedEpoch)` on the selected `GroupType` node (§5.9) | `DELETE /<GROUPS>/<GID>` |
| List a Resource collection | Browse of logical `ResourceType` or `MetadataResourceType` entries in the selected `ResourceCollectionType` folder (§5.11) | `GET /<GROUPS>/<GID>/<RESOURCES>` |
| Create or update a Resource collection subset | `GetOrCreateResource` or strict `CreateResource` (§5.12). For a new Resource the logical Resource and first exact Version commit atomically and the Method returns the exact Version NodeId. | `PATCH /<GROUPS>/<GID>/<RESOURCES>`, `POST /<GROUPS>/<GID>/<RESOURCES>` |
| Delete a Resource collection subset | A documented atomic mapping, if supported (§4.3). Independent deletes check `MetaEpoch` for a document-backed Resource and `Epoch` for a metadata-only Resource (§5.16). | `DELETE /<GROUPS>/<GID>/<RESOURCES>` |
| Read a Resource document | `Open`/`Read`/`Close` on the logical Resource, which pins and delegates to its selected default Version (§5.13) | `GET /<GROUPS>/<GID>/<RESOURCES>/<RID>` |
| Read Resource metadata | Delegated Version Properties and `Labels`, and authoritative Resource Meta Properties and `MetaLabels`, on the logical Resource (§5.14) | `GET /<GROUPS>/<GID>/<RESOURCES>/<RID>$details` |
| Replace or partially update Resource metadata | Writes to delegated Version or authoritative Resource Meta Properties. `Labels` Methods check the Version's `Epoch`; `MetaLabels` Methods check the logical Resource's `MetaEpoch` (§5.14). | `PUT /<GROUPS>/<GID>/<RESOURCES>/<RID>$details`, `PATCH /<GROUPS>/<GID>/<RESOURCES>/<RID>$details` |
| Replace a Resource document | Creation if needed, then `Open(mode = 6)`/`Write`/`Close` on the intended exact Version or an eligible logical file under §§4.5.1 and 5.15. | `PUT /<GROUPS>/<GID>/<RESOURCES>/<RID>` |
| Create or update a Resource Version | `GetOrCreateResource` or strict `CreateResource` for an exact Version under `Versions` (§5.18) | `POST /<GROUPS>/<GID>/<RESOURCES>/<RID>` |
| Delete a Resource | `Delete(ExpectedEpoch)` on the logical Resource. Document-backed deletion checks `MetaEpoch` and removes Versions atomically; metadata-only deletion checks `Epoch` (§5.16). | `DELETE /<GROUPS>/<GID>/<RESOURCES>/<RID>` |
| Read Resource Meta entity | `MetaEpoch`, `MetaCreatedAt`, `MetaModifiedAt`, `MetaLabels`, and domain Meta Properties on the logical Resource (§5.14) | `GET /<GROUPS>/<GID>/<RESOURCES>/<RID>/meta` |
| Replace or partially update Resource Meta entity | Logical Resource Meta Property writes, `MetaLabels` Methods with a `MetaEpoch` precondition, or a domain change to default-Version state (§5.14) | `PUT /<GROUPS>/<GID>/<RESOURCES>/<RID>/meta`, `PATCH /<GROUPS>/<GID>/<RESOURCES>/<RID>/meta` |
| Delete Resource Meta entity | Unsupported. Resetting individual mutable Meta attributes, when supported, is an update (§5.14), not deletion. | `DELETE /<GROUPS>/<GID>/<RESOURCES>/<RID>/meta` |
| List Versions | Browse of exact Version `ResourceType` children under `Versions` (§5.17) | `GET /<GROUPS>/<GID>/<RESOURCES>/<RID>/versions` |
| Create or update Version collection subset | `GetOrCreateResource` or strict `CreateResource`, then writes to exact Version documents, Properties or `Labels` (§5.18) | `PATCH /<GROUPS>/<GID>/<RESOURCES>/<RID>/versions`, `POST /<GROUPS>/<GID>/<RESOURCES>/<RID>/versions` |
| Delete Version collection subset | A documented atomic mapping, if supported (§4.3). Independent deletes check the exact Version's `Epoch` (§5.21). | `DELETE /<GROUPS>/<GID>/<RESOURCES>/<RID>/versions` |
| Read a Version document | `Open`/`Read`/`Close` on the selected exact Version (§5.19) | `GET /<GROUPS>/<GID>/<RESOURCES>/<RID>/versions/<VID>` |
| Read Version metadata | Property reads on the selected exact Version (§5.19) | `GET /<GROUPS>/<GID>/<RESOURCES>/<RID>/versions/<VID>$details` |
| Replace or partially update Version metadata | Version Property writes and OPTIONAL `Labels.AddAttribute`/`Labels.RemoveAttribute` (§5.18) | `PUT /<GROUPS>/<GID>/<RESOURCES>/<RID>/versions/<VID>$details`, `PATCH /<GROUPS>/<GID>/<RESOURCES>/<RID>/versions/<VID>$details` |
| Replace a Version document | Creation if needed, then `Open(mode = 6)`/`Write`/`Close` on the exact Version (§5.20) | `PUT /<GROUPS>/<GID>/<RESOURCES>/<RID>/versions/<VID>` |
| Delete a Version | `Delete(ExpectedEpoch)` on the exact Version using its `Epoch` (§5.21) | `DELETE /<GROUPS>/<GID>/<RESOURCES>/<RID>/versions/<VID>` |

[xRegistry Core]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md
[xRegistry HTTP]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/http.md
[federation]: ../federation/spec.md
[core-txid]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/spec.md#xregistry-transaction-id
[events-txid]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/events.md#txid
[events-time]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/events.md#time
[events-registry]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/events.md#registry
[entity-events]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/events.md#entity-events
[alias-events]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/events.md#cross-referenced-resource-events
[json-pointer]: https://www.rfc-editor.org/rfc/rfc6901
[core-doc]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#doc-flag
[core-capabilities]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#capabilities-attribute
[core-modelsource]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#modelsource-attribute
[core-deprecated]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#deprecated-attribute
[core-document-attributes]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#resource-attribute-processing
[core-resource-processing]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#resource-processing-algorithm
[core-flags]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#request-flags
[core-shortself]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#shortself-attribute
[core-xid]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/spec.md#xid-attribute
[http-entity-updates]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/http.md#creating-or-updating-entities
[http-missing-versions]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/http.md#missing_versions
[primer-representations]: https://github.com/xregistry/spec/blob/v1.0-rc4/core/primer.md#8-representations
[events-serialization]: https://github.com/xregistry/spec/blob/3cfd1657f0efff4b7c73ff8b1b095ec91ce9cf71/core/events.md#event-serialization
[catalog-selection]: ../models/registry/spec.md#62-advertisement-selection
[catalog-transport]: ../models/registry/spec.md#563-parameterstransportprofileuri
[ua-binary]: https://reference.opcfoundation.org/specs/OPC-10000-6/v1.05.07/5.2.2
[ua-arrays]: https://reference.opcfoundation.org/specs/OPC-10000-6/v1.05.07/5.2.5
[ua-reference]: https://reference.opcfoundation.org/specs/OPC-10000-4/v1.05.07/7.29
[ua-call]: https://reference.opcfoundation.org/specs/OPC-10000-4/v1.05.07/5.12.2.2
[ua-call-status]: https://reference.opcfoundation.org/specs/OPC-10000-4/v1.05.07/5.12.2.4
[ua-event-filter]: https://reference.opcfoundation.org/specs/OPC-10000-4/v1.05.07/7.22.3
[ua-write-status]: https://reference.opcfoundation.org/specs/OPC-10000-4/v1.05.07/5.11.4.4
[ua-status]: https://reference.opcfoundation.org/specs/OPC-10000-4/v1.05.07/7.38.2
[ua-qualified-name]: https://reference.opcfoundation.org/specs/OPC-10000-3/v1.05.06/8.3
[ua-expanded]: https://reference.opcfoundation.org/specs/OPC-10000-4/v1.05.07/7.16
[ua-uris]: https://reference.opcfoundation.org/specs/OPC-10000-3/v1.05.06/4.2
[ua-string]: https://reference.opcfoundation.org/specs/OPC-10000-6/v1.05.07/5.1.12
[ua-namespace]: https://reference.opcfoundation.org/specs/OPC-10000-5/v1.05.06/6.3.13
[ua-address-file]: https://reference.opcfoundation.org/specs/OPC-10000-5/v1.05.06/6.3.12
[ua-filetype]: https://reference.opcfoundation.org/specs/OPC-10000-20/v1.05.06/4.2
[ua-file-read]: https://reference.opcfoundation.org/specs/OPC-10000-20/v1.05.06/4.2.4
[ua-browse-resultmask]: https://reference.opcfoundation.org/specs/OPC-10000-4/v1.05.07/5.9.2.2
[ua-close-session]: https://reference.opcfoundation.org/specs/OPC-10000-4/v1.05.07/5.7.4
[ua-filter-operand]: https://reference.opcfoundation.org/specs/OPC-10000-4/v1.05.07/7.7.4.5
[ua-locking]: https://reference.opcfoundation.org/specs/OPC-10000-100/v1.05.0/7.2
[xRegistry primer]: https://xregistry.io/xreg/xregistryspecs/core-v1/docs/primer.html
