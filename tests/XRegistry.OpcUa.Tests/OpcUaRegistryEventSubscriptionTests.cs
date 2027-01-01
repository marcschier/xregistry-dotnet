// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using Opc.Ua;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.OpcUa;
using XRegistry.Federation;

namespace XRegistry.OpcUa.Tests;

public class OpcUaRegistryEventSubscriptionTests
{
    private static readonly NodeId s_notifier = new(100u, 2);
    private static readonly NodeId s_groupNotifier = new(101u, 2);
    private static readonly NodeId s_registryType = new(200u, 2);
    private static readonly NodeId s_baseType = new(201u, 2);
    private static readonly NodeId s_groupType = new(202u, 2);
    private static readonly NodeId s_otherBaseType = new(203u, 2);
    private static readonly NodeId s_eventBaseType = new(204u, 2);
    private static readonly NodeId s_registryCreated = new(300u, 2);
    private static readonly NodeId s_groupDeprecated = new(301u, 2);
    private static readonly NodeId s_resourceDeprecated = new(302u, 2);
    private static readonly NodeId s_groupUndeprecated = new(303u, 2);
    private static readonly NodeId s_resourceUndeprecated = new(304u, 2);
    private static readonly NodeId s_unknown = new(399u, 2);
    private static readonly byte[] s_continuationPoint = [1];
    private static readonly NamespaceTable s_namespaceUris =
        new(["http://opcfoundation.org/UA/", "urn:example:other", "http://opcfoundation.org/UA/xRegistry/"]);
    private static readonly IServiceMessageContext s_messageContext =
        ServiceMessageContext.CreateEmpty(DefaultTelemetry.Create(static _ => { }));

    [Test]
    public async Task FilterValidationAcceptsNullAndGoodResults()
    {
        var decoder = Decoder("io.xregistry.group.created");

        var absent = OpcUaRegistryEventSubscription.ValidateFilterResult(
            default, decoder, s_messageContext, new ResponseHeader());
        var good = OpcUaRegistryEventSubscription.ValidateFilterResult(
            new ExtensionObject(FilterResult()), decoder, s_messageContext, new ResponseHeader());

        await Assert.That(absent.Count).IsEqualTo(0);
        await Assert.That(good.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("data")]
    [Arguments("binary")]
    [Arguments("xml")]
    [Arguments("namespace-uri")]
    public async Task FilterValidationAcceptsEquivalentEncodedTypeIdentities(string identity)
    {
        var result = FilterResult();
        var typeId = identity switch
        {
            "binary" => result.BinaryEncodingId,
            "xml" => result.XmlEncodingId,
            "namespace-uri" => new ExpandedNodeId(new NodeId(734u), "http://opcfoundation.org/UA/", 0),
            _ => result.TypeId,
        };

        var issues = OpcUaRegistryEventSubscription.ValidateFilterResult(
            new ExtensionObject(typeId, result), Decoder("io.xregistry.model.updated"),
            s_messageContext, new ResponseHeader());

        await Assert.That(issues.Count).IsEqualTo(0);
    }

    [Test]
    public async Task FilterValidationRejectsBodyWithUnrelatedTypeIdentity()
    {
        var result = FilterResult();
        var extension = new ExtensionObject(new ContentFilterResult().TypeId, result);

        var failure = Assert.Throws<FederationException>(() =>
            OpcUaRegistryEventSubscription.ValidateFilterResult(
                extension, Decoder("io.xregistry.model.updated"), s_messageContext, new ResponseHeader()));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Data["OpcUa.EventFilterResult"]).IsEqualTo(extension);
    }

    [Test]
    [Arguments("server-index", false)]
    [Arguments("foreign-namespace", false)]
    [Arguments("server-index", true)]
    [Arguments("foreign-namespace", true)]
    public async Task FilterValidationRejectsNonlocalTypeIdentity(string identity, bool binary)
    {
        var result = FilterResult();
        var typeId = new ExpandedNodeId(new NodeId(binary ? 736u : 734u),
            identity == "server-index" ? "http://opcfoundation.org/UA/" : "urn:example:foreign",
            identity == "server-index" ? 1u : 0u);
        var context = ServiceMessageContext.CreateEmpty(DefaultTelemetry.Create(static _ => { }));
        context.Factory.Builder.AddEncodeableType(typeof(EventFilterResult)).Commit();
        using var encoder = new BinaryEncoder(context);
        result.Encode(encoder);
        var bytes = encoder.CloseAndReturnBuffer() ?? throw new InvalidOperationException("No encoded filter result.");
        var extension = binary
            ? new ExtensionObject(typeId, ByteString.From(bytes))
            : new ExtensionObject(typeId, result);

        var failure = Assert.Throws<FederationException>(() =>
            OpcUaRegistryEventSubscription.ValidateFilterResult(
                extension, Decoder("io.xregistry.model.updated"), context, new ResponseHeader()));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Data["OpcUa.EventFilterResult"]).IsEqualTo(extension);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FilterValidationDecodesBinaryResultAndRejectsTruncation(bool truncated)
    {
        var context = ServiceMessageContext.CreateEmpty(DefaultTelemetry.Create(static _ => { }));
        context.Factory.Builder.AddEncodeableType(typeof(EventFilterResult)).Commit();
        var result = FilterResult();
        using var encoder = new BinaryEncoder(context);
        result.Encode(encoder);
        var bytes = encoder.CloseAndReturnBuffer() ?? throw new InvalidOperationException("No encoded filter result.");
        if (truncated)
        {
            bytes = bytes[..3];
        }
        var extension = new ExtensionObject(result.BinaryEncodingId, ByteString.From(bytes));

        if (truncated)
        {
            var failure = Assert.Throws<FederationException>(() =>
                OpcUaRegistryEventSubscription.ValidateFilterResult(
                    extension, Decoder("io.xregistry.model.updated"), context, new ResponseHeader()));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(failure.Data["OpcUa.EventFilterResult"]).IsEqualTo(extension);
        }
        else
        {
            var issues = OpcUaRegistryEventSubscription.ValidateFilterResult(
                extension, Decoder("io.xregistry.model.updated"), context, new ResponseHeader());
            await Assert.That(issues.Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments(0, "EventId")]
    [Arguments(1, "EventType")]
    [Arguments(2, "SourceNode")]
    [Arguments(3, "SourceName")]
    [Arguments(4, "Time")]
    [Arguments(5, "SourceUrl")]
    [Arguments(6, "Subject")]
    public async Task FilterValidationRejectsEachRequiredCommonField(int index, string field)
    {
        var result = FilterResult(index, StatusCodes.BadUserAccessDenied, withDiagnostics: true);
        var header = new ResponseHeader { StringTable = ["filter-symbol"] };

        var failure = Assert.Throws<FederationException>(() =>
            OpcUaRegistryEventSubscription.ValidateFilterResult(
                new ExtensionObject(result), Decoder("io.xregistry.model.updated"), s_messageContext, header));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(failure.Data["OpcUa.EventFilterField"]).IsEqualTo(field);
        await Assert.That(failure.Data["OpcUa.EventFilterFieldIndex"]).IsEqualTo(index);
        await Assert.That(failure.Data["OpcUa.EventFilterResult"]).IsSameReferenceAs(result);
        var native = (ServiceResultException)failure.InnerException!;
        await Assert.That(native.StatusCode).IsEqualTo(StatusCodes.BadUserAccessDenied);
        await Assert.That(native.Result.SymbolicId).IsEqualTo("filter-symbol");
        await Assert.That(native.Result.AdditionalInfo).IsEqualTo($"diagnostic-{index}");
    }

    [Test]
    [Arguments("registry", "created")]
    [Arguments("registry", "updated")]
    [Arguments("group", "created")]
    [Arguments("group", "updated")]
    [Arguments("resource", "created")]
    [Arguments("resource", "updated")]
    [Arguments("version", "created")]
    [Arguments("version", "updated")]
    public async Task FilterValidationRequiresEpochForApplicableDiscoveredTypes(string entity, string action)
    {
        var result = FilterResult(7, StatusCodes.BadNodeIdUnknown);

        var failure = Assert.Throws<FederationException>(() =>
            OpcUaRegistryEventSubscription.ValidateFilterResult(
                new ExtensionObject(result), Decoder($"io.xregistry.{entity}.{action}"), s_messageContext,
                new ResponseHeader()));

        await Assert.That(failure!.Data["OpcUa.EventFilterField"]).IsEqualTo("Epoch");
        await Assert.That(((ServiceResultException)failure.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.BadNodeIdUnknown);
    }

    [Test]
    [Arguments("created")]
    [Arguments("updated")]
    public async Task FilterValidationRequiresMetaEpochForResourceEvents(string action)
    {
        var result = FilterResult(8, StatusCodes.Uncertain);

        var failure = Assert.Throws<FederationException>(() =>
            OpcUaRegistryEventSubscription.ValidateFilterResult(
                new ExtensionObject(result), Decoder($"io.xregistry.resource.{action}"), s_messageContext,
                new ResponseHeader()));

        await Assert.That(failure!.Data["OpcUa.EventFilterField"]).IsEqualTo("MetaEpoch");
        await Assert.That(((ServiceResultException)failure.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.Uncertain);
    }

    [Test]
    public async Task FilterValidationReportsOptionalFieldIssuesWithDiagnostics()
    {
        var result = FilterResult(7, StatusCodes.BadNodeIdUnknown, withDiagnostics: true);
        var statuses = result.SelectClauseResults.ToArray()!;
        statuses[8] = StatusCodes.BadAttributeIdInvalid;
        statuses[9] = StatusCodes.Uncertain;
        statuses[10] = StatusCodes.BadUserAccessDenied;
        result.SelectClauseResults = new ArrayOf<StatusCode>(statuses);
        var header = new ResponseHeader { StringTable = ["filter-symbol"] };

        var issues = OpcUaRegistryEventSubscription.ValidateFilterResult(
            new ExtensionObject(result), Decoder("io.xregistry.group.deprecated"), s_messageContext, header);

        await Assert.That(issues.Select(static issue => issue.FieldName).ToArray())
            .IsEquivalentTo(["Epoch", "MetaEpoch", "Changed", "TxId"], StringComparer.Ordinal);
        await Assert.That(issues.Select(static issue => issue.FieldIndex).ToArray())
            .IsEquivalentTo([7, 8, 9, 10], EqualityComparer<int>.Default);
        await Assert.That(issues.Select(static issue => issue.Result.StatusCode.CodeBits).ToArray())
            .IsEquivalentTo([StatusCodes.BadNodeIdUnknown.CodeBits, StatusCodes.BadAttributeIdInvalid.CodeBits,
                StatusCodes.Uncertain.CodeBits, StatusCodes.BadUserAccessDenied.CodeBits],
                EqualityComparer<uint>.Default);
        await Assert.That(issues[0].Result.SymbolicId).IsEqualTo("filter-symbol");
        await Assert.That(issues[0].Result.AdditionalInfo).IsEqualTo("diagnostic-7");
        await Assert.That(((IList<OpcUaEventFilterFieldIssue>)issues).IsReadOnly).IsTrue();
    }

    [Test]
    [Arguments("type")]
    [Arguments("short-results")]
    [Arguments("long-results")]
    [Arguments("short-diagnostics")]
    [Arguments("long-diagnostics")]
    [Arguments("where-result")]
    [Arguments("where-diagnostics")]
    public async Task FilterValidationRejectsMalformedResults(string shape)
    {
        var result = FilterResult();
        switch (shape)
        {
            case "short-results":
                result.SelectClauseResults = new ArrayOf<StatusCode>(new StatusCode[10]);
                break;
            case "long-results":
                result.SelectClauseResults = new ArrayOf<StatusCode>(new StatusCode[12]);
                break;
            case "short-diagnostics":
                result.SelectClauseDiagnosticInfos = [new DiagnosticInfo()];
                break;
            case "long-diagnostics":
                result.SelectClauseDiagnosticInfos =
                    new ArrayOf<DiagnosticInfo>(Enumerable.Range(0, 12).Select(_ => new DiagnosticInfo()).ToArray());
                break;
            case "where-result":
                result.WhereClauseResult.ElementResults = [new ContentFilterElementResult()];
                break;
            case "where-diagnostics":
                result.WhereClauseResult.ElementDiagnosticInfos = [new DiagnosticInfo()];
                break;
        }
        var body = shape == "type"
            ? new ExtensionObject(new ContentFilterResult())
            : new ExtensionObject(result);

        var failure = Assert.Throws<FederationException>(() =>
            OpcUaRegistryEventSubscription.ValidateFilterResult(
                body, Decoder("io.xregistry.model.updated"), s_messageContext, new ResponseHeader()));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Data.Contains("OpcUa.EventFilterResult")).IsTrue();
    }

    private static OpcUaRegistryEventDecoder Decoder(string type) =>
        new(new Dictionary<NodeId, string> { [new NodeId(1u, 2)] = type });

    private static EventFilterResult FilterResult(
        int index = -1, StatusCode status = default, bool withDiagnostics = false)
    {
        var results = Enumerable.Repeat(StatusCodes.Good, 11).ToArray();
        if (index >= 0)
        {
            results[index] = status;
        }
        return new EventFilterResult
        {
            SelectClauseResults = new ArrayOf<StatusCode>(results),
            SelectClauseDiagnosticInfos = withDiagnostics
                ? new ArrayOf<DiagnosticInfo>(Enumerable.Range(0, 11).Select(i => new DiagnosticInfo
                {
                    SymbolicId = 0,
                    AdditionalInfo = $"diagnostic-{i}",
                }).ToArray())
                : default,
        };
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DiscoveryRefusesAbstractOrMalformedGeneratedEventTypes(bool malformed)
    {
        using var proxy = new SessionProxy
        {
            TypeDefinition = s_registryType,
            EventTypeIsAbstract = malformed ? new Variant(0) : new Variant(true)
        };
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(proxy.EventTypeReads.Single()).IsEqualTo(s_registryCreated);
    }

    [Test]
    public async Task DiscoveryReadsGeneratedTypesFromNotifierTypeAndItsSupertypes()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.ParentTypes[s_registryType] = [s_baseType];
        proxy.GeneratedEvents[s_registryType] =
        [
            new(s_registryCreated, "RegistryCreatedEventType"),
            new(s_unknown, "VendorSpecificEventType"),
        ];
        proxy.GeneratedEvents[s_baseType] =
        [
            new(s_groupDeprecated, "GroupDeprecatedEventType"),
            new(s_resourceDeprecated, "ResourceDeprecatedEventType"),
            new(s_groupUndeprecated, "GroupUndeprecatedEventType"),
            new(s_resourceUndeprecated, "ResourceUndeprecatedEventType"),
        ];

        var eventTypes = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
            proxy, s_namespaceUris, s_notifier);

        await Assert.That(eventTypes.Count).IsEqualTo(5);
        await Assert.That(eventTypes[s_registryCreated]).IsEqualTo("io.xregistry.registry.created");
        await Assert.That(eventTypes[s_groupDeprecated]).IsEqualTo("io.xregistry.group.deprecated");
        await Assert.That(eventTypes[s_resourceDeprecated]).IsEqualTo("io.xregistry.resource.deprecated");
        await Assert.That(eventTypes[s_groupUndeprecated]).IsEqualTo("io.xregistry.group.deprecated");
        await Assert.That(eventTypes[s_resourceUndeprecated]).IsEqualTo("io.xregistry.resource.deprecated");
        await Assert.That(proxy.BrowseRequests.Any(request =>
            request.NodeId == s_registryType && request.ReferenceTypeId == ReferenceTypeIds.GeneratesEvent)).IsTrue();
        await Assert.That(proxy.BrowseRequests.Any(request =>
            request.NodeId == s_baseType && request.ReferenceTypeId == ReferenceTypeIds.GeneratesEvent)).IsTrue();
    }

    [Test]
    public async Task DiscoveryDoesNotTreatForeignSameNamedEventsAsCompanionTypes()
    {
        using var proxy = new SessionProxy();
        var foreignEvent = new NodeId(300u, 1);
        var namespaceUris = new NamespaceTable(
            ["http://opcfoundation.org/UA/", "urn:vendor:events", "http://opcfoundation.org/UA/xRegistry/"]);
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] =
        [
            new(s_registryCreated, "RegistryCreatedEventType"),
            new(foreignEvent, "RegistryCreatedEventType"),
        ];

        var eventTypes = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
            proxy, namespaceUris, s_notifier);

        await Assert.That(eventTypes.Count).IsEqualTo(1);
        await Assert.That(eventTypes[s_registryCreated]).IsEqualTo("io.xregistry.registry.created");
        await Assert.That(eventTypes.ContainsKey(foreignEvent)).IsFalse();
        await Assert.That(proxy.BrowseRequests.Any(request => request.NodeId == foreignEvent)).IsFalse();
    }

    [Test]
    public async Task DiscoveryRejectsCanonicalBrowseNameOnForeignEventNode()
    {
        using var proxy = new SessionProxy();
        var foreignEvent = new NodeId(300u, 1);
        proxy.TypeDefinition = s_registryType;
        proxy.ReferenceOverride = request => request.ReferenceTypeId == ReferenceTypeIds.GeneratesEvent
            ? [Declaration(foreignEvent, NodeClass.ObjectType)]
            : null;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(proxy.BrowseRequests.Any(request => request.NodeId == foreignEvent)).IsFalse();
    }

    [Test]
    public async Task DiscoveryRejectsCanonicalEventBrowseNameWithUnknownNamespaceIndex()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.ReferenceOverride = request => request.ReferenceTypeId == ReferenceTypeIds.GeneratesEvent
            ? [Declaration(s_registryCreated, NodeClass.ObjectType, browseNamespace: 9)]
            : null;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Message).IsEqualTo("An event BrowseName refers to an unknown namespace.");
    }

    [Test]
    [Arguments("http://opcfoundation.org/UA/xRegistry")]
    [Arguments("http://opcfoundation.org/UA/XRegistry/")]
    public async Task DiscoveryRequiresTheExactCompanionNamespaceUri(string candidateUri)
    {
        using var proxy = new SessionProxy();
        var namespaceUris = new NamespaceTable(
            ["http://opcfoundation.org/UA/", "urn:vendor:events", candidateUri]);
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(proxy.BrowseRequests.Any(request => request.NodeId == s_registryCreated)).IsFalse();
    }

    [Test]
    [Arguments("missing-parent")]
    [Arguments("wrong-name")]
    [Arguments("foreign-parent")]
    [Arguments("foreign-parent-node")]
    [Arguments("non-object-parent")]
    [Arguments("competing-parents")]
    [Arguments("wrong-base-parent")]
    public async Task DiscoveryRejectsEventsOutsideTheCompanionEventHierarchy(string shape)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];
        proxy.ReferenceOverride = request =>
        {
            if (request.ReferenceTypeId != ReferenceTypeIds.HasSubtype)
            {
                return null;
            }
            if (request.NodeId == s_registryCreated)
            {
                return shape switch
                {
                    "missing-parent" => [],
                    "wrong-name" => [Declaration(s_eventBaseType, NodeClass.ObjectType, "VendorEventType")],
                    "foreign-parent" => [Declaration(new NodeId(204u, 1), NodeClass.ObjectType,
                        "XRegistryEventType", 1)],
                    "foreign-parent-node" => [Declaration(new NodeId(204u, 1), NodeClass.ObjectType,
                        "XRegistryEventType")],
                    "non-object-parent" => [Declaration(s_eventBaseType, NodeClass.Variable, "XRegistryEventType")],
                    "competing-parents" =>
                    [
                        Declaration(s_eventBaseType, NodeClass.ObjectType, "XRegistryEventType"),
                        Declaration(s_otherBaseType, NodeClass.ObjectType, "OtherEventType"),
                    ],
                    _ => null
                };
            }
            return request.NodeId == s_eventBaseType && shape == "wrong-base-parent"
                ? [Declaration(s_otherBaseType, NodeClass.ObjectType, "OtherEventType")]
                : null;
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(proxy.BrowseRequests.Any(request => request.NodeId == s_registryCreated &&
            request.ReferenceTypeId == ReferenceTypeIds.HasSubtype)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DiscoveryRejectsAmbiguousCompanionEventIdentities(bool sameNode)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = sameNode
            ?
            [
                new(s_groupDeprecated, "GroupDeprecatedEventType"),
                new(s_groupDeprecated, "GroupUndeprecatedEventType"),
            ]
            :
            [
                new(s_registryCreated, "RegistryCreatedEventType"),
                new(new NodeId(305u, 2), "RegistryCreatedEventType"),
            ];

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task DiscoveryRejectsMultipleCompanionEventBaseIdentities()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] =
        [
            new(s_registryCreated, "RegistryCreatedEventType"),
            new(s_groupDeprecated, "GroupDeprecatedEventType"),
        ];
        proxy.ReferenceOverride = request =>
            request.ReferenceTypeId == ReferenceTypeIds.HasSubtype && request.NodeId == s_groupDeprecated
                ? [Declaration(s_otherBaseType, NodeClass.ObjectType, "XRegistryEventType")]
                : null;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Message)
            .IsEqualTo("Companion EventTypes identify different XRegistryEventType supertypes.");
    }

    [Test]
    [Arguments(1, "numeric")]
    [Arguments(2, "numeric")]
    [Arguments(1, "string")]
    [Arguments(2, "string")]
    [Arguments(1, "guid")]
    [Arguments(2, "guid")]
    [Arguments(1, "opaque")]
    [Arguments(2, "opaque")]
    [Arguments(1, "mixed")]
    [Arguments(2, "mixed")]
    public async Task DiscoveryResolvesCompanionIdentityAtTheSessionNamespaceIndex(int index, string kind)
    {
        using var proxy = new SessionProxy();
        var companionIndex = checked((ushort)index);
        var companionUri = "http://opcfoundation.org/UA/xRegistry/";
        var namespaceUris = new NamespaceTable(index == 1
            ? ["http://opcfoundation.org/UA/", companionUri, "urn:vendor:events"]
            : ["http://opcfoundation.org/UA/", "urn:vendor:events", companionUri]);
        var (eventType, eventBaseType) = kind switch
        {
            "numeric" => (new NodeId(300u, companionIndex), new NodeId(204u, companionIndex)),
            "string" => (new NodeId("server-assigned-event", companionIndex),
                new NodeId("server-assigned-base", companionIndex)),
            "guid" => (new NodeId(Guid.Parse("9b81dd7d-333a-4746-ad52-403a07e353df"), companionIndex),
                new NodeId(Guid.Parse("47c31b9c-52e6-41f2-b064-ea8c44e086f0"), companionIndex)),
            "opaque" => (new NodeId(ByteString.From(new byte[] { 0, 128, 255 }), companionIndex),
                new NodeId(ByteString.From(new byte[] { 1, 128, 255 }), companionIndex)),
            "mixed" => (new NodeId("server-assigned-event", companionIndex),
                new NodeId(ByteString.From(new byte[] { 1, 128, 255 }), companionIndex)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        proxy.CompanionEventBaseType = eventBaseType;
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(eventType, "RegistryCreatedEventType")];

        var eventTypes = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
            proxy, namespaceUris, s_notifier);

        await Assert.That(eventTypes.Count).IsEqualTo(1);
        await Assert.That(eventTypes[eventType]).IsEqualTo("io.xregistry.registry.created");
        await Assert.That(eventTypes.Single().Key.IdType).IsEqualTo(eventType.IdType);
        await Assert.That(proxy.BrowseRequests.Any(request => request.NodeId == proxy.CompanionEventBaseType &&
            request.ReferenceTypeId == ReferenceTypeIds.HasSubtype)).IsTrue();
    }

    [Test]
    public async Task DiscoveryMapsExpandedCompanionEventNodeIdThroughTheSessionNamespaceTable()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.ParentTypes[s_registryCreated] = [s_eventBaseType];
        proxy.ReferenceOverride = request => request.ReferenceTypeId == ReferenceTypeIds.GeneratesEvent
            ?
            [
                new ReferenceDescription
                {
                    NodeId = new ExpandedNodeId(new NodeId(300u), "http://opcfoundation.org/UA/xRegistry/", 0),
                    BrowseName = new QualifiedName("RegistryCreatedEventType", 2),
                    NodeClass = NodeClass.ObjectType,
                }
            ]
            : null;

        var eventTypes = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
            proxy, s_namespaceUris, s_notifier);

        await Assert.That(eventTypes.Count).IsEqualTo(1);
        await Assert.That(eventTypes[s_registryCreated]).IsEqualTo("io.xregistry.registry.created");
    }

    [Test]
    public async Task DiscoveryStopsIfSessionChangesDuringEventHierarchyValidation()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];
        proxy.ReferenceOverride = request =>
        {
            if (request.NodeId == s_registryCreated && request.ReferenceTypeId == ReferenceTypeIds.HasSubtype)
            {
                proxy.ReplaceSession();
            }
            return null;
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(proxy.BrowseRequests.Any(request => request.NodeId == s_eventBaseType)).IsFalse();
    }

    [Test]
    public async Task DiscoveryAcceptsCompanionEventsInheritedByVendorNotifierTypes()
    {
        using var proxy = new SessionProxy();
        var vendorType = new NodeId(200u, 1);
        proxy.TypeDefinition = vendorType;
        proxy.ParentTypes[vendorType] = [s_registryType];
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];

        var eventTypes = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
            proxy, s_namespaceUris, s_notifier);

        await Assert.That(eventTypes.Count).IsEqualTo(1);
        await Assert.That(eventTypes[s_registryCreated]).IsEqualTo("io.xregistry.registry.created");
        await Assert.That(proxy.BrowseRequests.Any(request => request.NodeId == vendorType &&
            request.ReferenceTypeId == ReferenceTypeIds.HasSubtype)).IsTrue();
    }

    [Test]
    public async Task DiscoveryValidatesRepeatedEventDeclarationsOnlyOnce()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.ParentTypes[s_registryType] = [s_baseType];
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];
        proxy.GeneratedEvents[s_baseType] = [new(s_registryCreated, "RegistryCreatedEventType")];

        var eventTypes = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
            proxy, s_namespaceUris, s_notifier);

        await Assert.That(eventTypes.Count).IsEqualTo(1);
        await Assert.That(proxy.BrowseRequests.Count(request => request.NodeId == s_registryCreated &&
            request.ReferenceTypeId == ReferenceTypeIds.HasSubtype)).IsEqualTo(1);
        await Assert.That(proxy.BrowseRequests.Count(request => request.NodeId == s_eventBaseType &&
            request.ReferenceTypeId == ReferenceTypeIds.HasSubtype)).IsEqualTo(1);
    }

    [Test]
    public async Task DiscoveryReleasesEventHierarchyContinuationWhenPageBudgetIsExhausted()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];
        proxy.ContinuationForTypeNode = s_registryCreated;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                proxy, s_namespaceUris, s_notifier, maxBrowsePages: 3));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(error.Message).IsEqualTo("The event discovery page budget is exhausted.");
        await Assert.That(proxy.ReleasedContinuations.Single())
            .IsEquivalentTo(s_continuationPoint, EqualityComparer<byte>.Default);
        await Assert.That(proxy.BrowseNextReleaseFlags.Single()).IsTrue();
    }

    [Test]
    public async Task DiscoveryRejectsNamespaceMappingsFromAnotherSessionBeforeReading()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesForSessionAsync(
                proxy, s_namespaceUris, s_notifier, new NodeId(2u)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(error.Message).IsEqualTo("The OPC UA Session changed during event-type discovery.");
        await Assert.That(proxy.ReadCount).IsEqualTo(0);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("read")]
    [Arguments("browse")]
    [Arguments("next")]
    public async Task DiscoveryStopsWhenSessionChangesAndDoesNotReleaseContinuationsOnReplacement(string phase)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.SessionId = new NodeId(1u);
        proxy.SessionChangedTo = new NodeId(2u);
        if (phase == "read")
        {
            proxy.AfterRead = proxy.ReplaceSession;
        }
        else
        {
            proxy.ReturnContinuationForGeneratedEvents = true;
            proxy.NextContinuation = [2];
            proxy.ContinuedEvents = [new(new ExpandedNodeId(s_registryCreated), "RegistryCreatedEventType")];
            proxy.ContinuedPagesRemaining = 0;
            if (phase == "browse")
            {
                proxy.AfterBrowse = proxy.ReplaceSession;
            }
            else
            {
                proxy.AfterBrowseNext = proxy.ReplaceSession;
            }
        }

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(error.Message).IsEqualTo("The OPC UA Session changed during event-type discovery.");
        await Assert.That(proxy.BrowseNextReleaseFlags.Any(release => release)).IsFalse();
    }

    [Test]
    public async Task DiscoveryRetainsNativeReadFailureWhenSessionChangesAfterResponse()
    {
        using var proxy = new SessionProxy();
        proxy.ReadStatus = StatusCodes.BadUserAccessDenied;
        proxy.AfterRead = proxy.ReplaceSession;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task DiscoveryReadsGeneratedTypesFromDescendantNotifiers()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.NotifierChildren[s_notifier] = [s_groupNotifier];
        proxy.NotifierTypes[s_groupNotifier] = s_groupType;
        proxy.GeneratedEvents[s_groupType] =
        [
            new(s_groupDeprecated, "GroupDeprecatedEventType"),
        ];

        var eventTypes = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
            proxy, s_namespaceUris, s_notifier);

        await Assert.That(eventTypes[s_groupDeprecated]).IsEqualTo("io.xregistry.group.deprecated");
        await Assert.That(proxy.BrowseRequests.Any(request =>
            request.NodeId == s_notifier && request.ReferenceTypeId == ReferenceTypeIds.HasNotifier)).IsTrue();
    }

    [Test]
    [Arguments(5, false)]
    [Arguments(6, true)]
    [Arguments(7, true)]
    public async Task DiscoveryPageBudgetIsSharedAcrossAllBrowseOperations(int pages, bool succeeds)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];

        if (succeeds)
        {
            var types = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                proxy, s_namespaceUris, s_notifier, maxBrowsePages: pages);
            await Assert.That(types[s_registryCreated]).IsEqualTo("io.xregistry.registry.created");
            await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(6);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                    proxy, s_namespaceUris, s_notifier, maxBrowsePages: pages));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(error.Message).IsEqualTo("The event discovery page budget is exhausted.");
            await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(pages);
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task DiscoveryPageBudgetCountsEmptyContinuationPagesAndReleasesHandle(int continuedPages)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.ReturnContinuationForGeneratedEvents = true;
        proxy.NextContinuation = s_continuationPoint;
        proxy.ContinuedPagesRemaining = continuedPages;
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                proxy, s_namespaceUris, s_notifier, maxBrowsePages: continuedPages + 2));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(error.Message).IsEqualTo("The event discovery page budget is exhausted.");
        await Assert.That(proxy.BrowseNextReleaseFlags.Count(flag => !flag)).IsEqualTo(continuedPages);
        await Assert.That(proxy.ReleasedContinuations.Single())
            .IsEquivalentTo(s_continuationPoint, EqualityComparer<byte>.Default);
    }

    [Test]
    [Arguments(3, false)]
    [Arguments(4, true)]
    [Arguments(5, true)]
    public async Task DiscoveryReferenceBudgetIsSharedAcrossAllBrowseOperations(int references, bool succeeds)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];
        if (succeeds)
        {
            var types = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                proxy, s_namespaceUris, s_notifier, maxReferences: references);
            await Assert.That(types.Count).IsEqualTo(1);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                    proxy, s_namespaceUris, s_notifier, maxReferences: references));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(error.Message).IsEqualTo("The event discovery reference budget is exhausted.");
            await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(4);
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task DiscoveryNotifierBudgetBoundsWideTreesBeforeReadingChildren(int children)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];
        proxy.NotifierChildren[s_notifier] =
            Enumerable.Range(0, children).Select(index => new NodeId((uint)(500 + index), 2)).ToArray();
        foreach (var child in proxy.NotifierChildren[s_notifier])
        {
            proxy.NotifierTypes[child] = s_groupType;
        }
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                proxy, s_namespaceUris, s_notifier, maxNotifiers: children));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(error.Message).IsEqualTo("The event discovery notifier budget is exhausted.");
        await Assert.That(proxy.ReadCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task DiscoveryNotifierBudgetPermitsExactLimitCompletion(int limit)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];
        proxy.NotifierChildren[s_notifier] =
            Enumerable.Range(0, limit - 1).Select(index => new NodeId((uint)(500 + index), 2)).ToArray();
        foreach (var child in proxy.NotifierChildren[s_notifier])
        {
            proxy.NotifierTypes[child] = s_groupType;
        }
        var types = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
            proxy, s_namespaceUris, s_notifier, maxNotifiers: limit);

        await Assert.That(types.Count).IsEqualTo(1);
        await Assert.That(proxy.ReadCount).IsEqualTo(limit);
    }

    [Test]
    [Arguments("page", 0)]
    [Arguments("page", -1)]
    [Arguments("reference", 0)]
    [Arguments("reference", -1)]
    [Arguments("notifier", 0)]
    [Arguments("notifier", -1)]
    public async Task DiscoveryWorkBudgetsRejectInvalidConfigurationBeforeReading(string kind, int limit)
    {
        using var proxy = new SessionProxy();
        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                proxy, s_namespaceUris, s_notifier,
                maxBrowsePages: kind == "page" ? limit : 100,
                maxReferences: kind == "reference" ? limit : 100,
                maxNotifiers: kind == "notifier" ? limit : 100));

        await Assert.That(error!.ParamName).IsEqualTo(kind switch
        {
            "page" => "maxBrowsePages",
            "reference" => "maxReferences",
            _ => "maxNotifiers"
        });
        await Assert.That(proxy.ReadCount).IsEqualTo(0);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(4, false)]
    [Arguments(5, true)]
    public async Task DiscoveryReferenceBudgetCountsUnrecognizedEvents(int limit, bool succeeds)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] =
        [
            new(s_registryCreated, "RegistryCreatedEventType"),
            new(s_unknown, "VendorSpecificEventType")
        ];
        if (succeeds)
        {
            var types = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                proxy, s_namespaceUris, s_notifier, maxReferences: limit);
            await Assert.That(types.Count).IsEqualTo(1);
            await Assert.That(types[s_registryCreated]).IsEqualTo("io.xregistry.registry.created");
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                    proxy, s_namespaceUris, s_notifier, maxReferences: limit));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(error.Message).IsEqualTo("The event discovery reference budget is exhausted.");
        }
    }

    [Test]
    [Arguments("page", false)]
    [Arguments("page", true)]
    [Arguments("reference", false)]
    [Arguments("reference", true)]
    public async Task DiscoveryWorkBudgetReleasesOutstandingHandleAndRetainsCleanupFailure(
        string kind, bool releaseFails)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.ReturnContinuationForGeneratedEvents = true;
        proxy.NextContinuation = [2];
        proxy.ContinuedEvents = [new(s_registryCreated, "RegistryCreatedEventType")];
        proxy.ReleaseStatus = releaseFails ? StatusCodes.BadUserAccessDenied : StatusCodes.Good;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                proxy, s_namespaceUris, s_notifier, maxBrowsePages: kind == "page" ? 2 : 100,
                maxReferences: kind == "reference" ? 1 : 100));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(error.Message).IsEqualTo($"The event discovery {kind} budget is exhausted.");
        await Assert.That(proxy.ReleasedContinuations.Single()).IsEquivalentTo(
            kind == "page" ? s_continuationPoint : new byte[] { 2 }, EqualityComparer<byte>.Default);
        await Assert.That(proxy.BrowseNextReleaseFlags.Count(flag => !flag))
            .IsEqualTo(kind == "page" ? 0 : 1);
        if (releaseFails)
        {
            var cleanup = error.Data["OpcUa.ContinuationReleaseFailure"] as FederationException;
            await Assert.That(cleanup).IsNotNull();
            await Assert.That(cleanup!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            await Assert.That((cleanup.InnerException as ServiceResultException)!.StatusCode)
                .IsEqualTo(StatusCodes.BadUserAccessDenied);
        }
        else
        {
            await Assert.That(error.Data.Contains("OpcUa.ContinuationReleaseFailure")).IsFalse();
        }
    }

    [Test]
    [Arguments("Group", "group", "/teams/g")]
    [Arguments("Resource", "resource", "/teams/g/files/f")]
    public async Task DiscoveryAndDecodingRetainBothNativeDeprecationTransitions(
        string typePrefix, string entity, string subject)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        var deprecated = new NodeId(310u, 2);
        var undeprecated = new NodeId(311u, 2);
        proxy.GeneratedEvents[s_registryType] =
        [
            new(deprecated, $"{typePrefix}DeprecatedEventType"),
            new(undeprecated, $"{typePrefix}UndeprecatedEventType"),
        ];

        var eventTypes = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
            proxy, s_namespaceUris, s_notifier);
        var canonicalType = $"io.xregistry.{entity}.deprecated";
        await Assert.That(eventTypes.Count).IsEqualTo(2);
        await Assert.That(eventTypes[deprecated]).IsEqualTo(canonicalType);
        await Assert.That(eventTypes[undeprecated]).IsEqualTo(canonicalType);
        var decoder = new OpcUaRegistryEventDecoder(eventTypes);

        var foundDeprecated = decoder.TryDecode(
            OpcUaRegistryEventDecoderTests.Notification(deprecated, subject, [1]), out var first);
        var foundUndeprecated = decoder.TryDecode(
            OpcUaRegistryEventDecoderTests.Notification(undeprecated, subject, [2]), out var second);

        await Assert.That(foundDeprecated).IsTrue();
        await Assert.That(foundUndeprecated).IsTrue();
        await Assert.That(first!.Type).IsEqualTo(canonicalType);
        await Assert.That(second!.Type).IsEqualTo(canonicalType);
        await Assert.That(first.EventType).IsEqualTo(deprecated);
        await Assert.That(second.EventType).IsEqualTo(undeprecated);
        await Assert.That(first.Changed).IsNull();
        await Assert.That(second.Changed).IsNull();
    }

    [Test]
    public async Task EventFilterSelectsCanonicalFieldsInDecoderOrder()
    {
        var method = typeof(OpcUaRegistryEventSubscription).GetMethod(
            "CreateEventFilter", BindingFlags.NonPublic | BindingFlags.Static)!;
        var filter = (EventFilter)method.Invoke(null, [(ushort)2])!;
        var clauses = filter.SelectClauses.ToArray() ?? [];
        var selectedPaths = string.Join(",", clauses.Select(clause =>
            $"{clause.BrowsePath[0].NamespaceIndex}:{clause.BrowsePath[0].Name}"));

        await Assert.That(clauses.Length).IsEqualTo(11);
        await Assert.That(clauses.All(clause => clause.TypeDefinitionId == ObjectTypeIds.BaseEventType)).IsTrue();
        await Assert.That(selectedPaths).IsEqualTo(
            "0:EventId,0:EventType,0:SourceNode,0:SourceName,0:Time," +
            "2:SourceUrl,2:Subject,2:Epoch,2:MetaEpoch,2:Changed,2:TxId");
        await Assert.That(filter.WhereClause.Elements.Count).IsEqualTo(0);
        await Assert.That(clauses.All(clause => string.IsNullOrEmpty(clause.IndexRange))).IsTrue();
    }

    [Test]
    public async Task DiscoveryFollowsBrowseContinuationPoints()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.ReturnContinuationForGeneratedEvents = true;
        proxy.ContinuedEvents =
        [
            new(s_registryCreated, "RegistryCreatedEventType"),
        ];

        var eventTypes = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
            proxy, s_namespaceUris, s_notifier);

        await Assert.That(eventTypes[s_registryCreated]).IsEqualTo("io.xregistry.registry.created");
        await Assert.That(proxy.BrowseNextReleaseFlags.Count).IsEqualTo(1);
        await Assert.That(proxy.BrowseNextReleaseFlags[0]).IsFalse();
    }

    [Test]
    public async Task DiscoveryReleasesContinuationWhenCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.ReturnContinuationForGeneratedEvents = true;
        proxy.CancellationAfterEventBrowse = cancellation;

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                proxy, s_namespaceUris, s_notifier, cancellationToken: cancellation.Token));

        await Assert.That(proxy.BrowseNextReleaseFlags.Count).IsEqualTo(1);
        await Assert.That(proxy.BrowseNextReleaseFlags[0]).IsTrue();
    }

    [Test]
    public async Task DiscoveryRejectsObjectsWithoutSubscribeToEvents()
    {
        using var proxy = new SessionProxy { EventNotifier = 0 };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    public async Task DiscoveryRejectsNotifiersWithoutRecognizedXRegistryEventTypes()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_unknown, "VendorSpecificEventType")];

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    public async Task DiscoveryRejectsEventDeclarationsOutsideTheConnectedServer()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] =
        [
            new(new ExpandedNodeId(s_registryCreated, null, 1u), "RegistryCreatedEventType"),
        ];

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task DiscoveryRejectsObjectTypesWithCompetingSupertypes()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.ParentTypes[s_registryType] = [s_baseType, s_otherBaseType];

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task DiscoveryRejectsObjectTypeCycles()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.ParentTypes[s_registryType] = [s_baseType];
        proxy.ParentTypes[s_baseType] = [s_registryType];

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DiscoveryVisitsASharedResourceNotifierOnce(bool directFirst)
    {
        using var proxy = new SessionProxy();
        var resource = new NodeId(102u, 2);
        proxy.TypeDefinition = s_registryType;
        proxy.NotifierChildren[s_notifier] = directFirst ? [resource, s_groupNotifier] : [s_groupNotifier, resource];
        proxy.NotifierChildren[s_groupNotifier] = [resource];
        proxy.NotifierTypes[s_groupNotifier] = s_groupType;
        proxy.NotifierTypes[resource] = s_otherBaseType;
        proxy.GeneratedEvents[s_otherBaseType] = [new(s_resourceDeprecated, "ResourceDeprecatedEventType")];

        var events = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
            proxy, s_namespaceUris, s_notifier, maxNotifiers: 3);
        await Assert.That(events[s_resourceDeprecated]).IsEqualTo("io.xregistry.resource.deprecated");
        await Assert.That(proxy.ReadCount).IsEqualTo(3);
        await Assert.That(proxy.BrowseRequests.Count(request => request.NodeId == resource &&
            request.ReferenceTypeId == ReferenceTypeIds.HasNotifier)).IsEqualTo(1);
    }

    [Test]
    public async Task DiscoveryChecksTheLongestPathThroughAnAlreadyVisitedNotifier()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];
        var chain = Enumerable.Range(0, 64).Select(i => new NodeId((uint)(500 + i), 2)).ToArray();
        proxy.NotifierChildren[s_notifier] = [chain[62], chain[0]];
        for (var i = 0; i < chain.Length; i++)
        {
            proxy.NotifierTypes[chain[i]] = s_groupType;
            if (i + 1 < chain.Length) { proxy.NotifierChildren[chain[i]] = [chain[i + 1]]; }
        }
        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(proxy.ReadCount).IsEqualTo(65);
    }

    [Test]
    public async Task DiscoveryRejectsCyclesInNotifierHierarchy()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.NotifierChildren[s_notifier] = [s_groupNotifier];
        proxy.NotifierChildren[s_groupNotifier] = [s_notifier];
        proxy.NotifierTypes[s_groupNotifier] = s_groupType;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("read")]
    [Arguments("browse")]
    [Arguments("browse-next")]
    public async Task DiscoveryRejectsUncertainResultsAndRetainsNativeDiagnostics(string operation)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];
        proxy.ReadStatus = operation == "read" ? StatusCodes.Uncertain : StatusCodes.Good;
        proxy.BrowseStatus = operation == "browse" ? StatusCodes.Uncertain : StatusCodes.Good;
        proxy.NextStatus = operation == "browse-next" ? StatusCodes.Uncertain : StatusCodes.Good;
        proxy.ReturnContinuationForGeneratedEvents = operation == "browse-next";

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(error.InnerException).IsTypeOf<ServiceResultException>();
        await Assert.That(((ServiceResultException)error.InnerException!).StatusCode).IsEqualTo(StatusCodes.Uncertain);
        await Assert.That(error.Data["OpcUa.ResponseHeader"]).IsSameReferenceAs(proxy.Header);
        var diagnostics = (ArrayOf<DiagnosticInfo>)error.Data["OpcUa.DiagnosticInfos"]!;
        await Assert.That(diagnostics[0]).IsSameReferenceAs(proxy.Diagnostics[0]);
        if (operation == "browse-next")
        {
            await Assert.That(proxy.BrowseNextReleaseFlags.Count).IsEqualTo(2);
            await Assert.That(proxy.BrowseNextReleaseFlags[0]).IsFalse();
            await Assert.That(proxy.BrowseNextReleaseFlags[1]).IsTrue();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DiscoveryRetainsFailedBrowseAndEveryContinuationCleanupDiagnostic(bool nextPage)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.ReturnContinuationForGeneratedEvents = true;
        proxy.ContinuedEvents = [new(s_registryCreated, "RegistryCreatedEventType")];
        proxy.InitialEventBrowseStatus = nextPage ? StatusCodes.Good : StatusCodes.BadUserAccessDenied;
        proxy.NextStatus = StatusCodes.BadUserAccessDenied;
        proxy.NextContinuation = [2];
        proxy.ReleaseStatus = StatusCodes.Uncertain;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(((ServiceResultException)error.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.BadUserAccessDenied);
        await Assert.That(proxy.ReleasedContinuations.Count).IsEqualTo(nextPage ? 2 : 1);
        await Assert.That(proxy.ReleasedContinuations[0])
            .IsEquivalentTo(s_continuationPoint, EqualityComparer<byte>.Default);
        Exception[] cleanupFailures;
        if (nextPage)
        {
            await Assert.That(proxy.ReleasedContinuations[1])
                .IsEquivalentTo(new byte[] { 2 }, EqualityComparer<byte>.Default);
            var aggregate = (AggregateException)error.Data["OpcUa.ContinuationReleaseFailure"]!;
            await Assert.That(aggregate.InnerExceptions.Count).IsEqualTo(2);
            cleanupFailures = aggregate.InnerExceptions.ToArray();
        }
        else
        {
            cleanupFailures = [(Exception)error.Data["OpcUa.ContinuationReleaseFailure"]!];
        }
        foreach (var cleanup in cleanupFailures)
        {
            var failure = (FederationException)cleanup;
            await Assert.That(((ServiceResultException)failure.InnerException!).StatusCode)
                .IsEqualTo(StatusCodes.Uncertain);
            await Assert.That(failure.Data["OpcUa.ResponseHeader"]).IsSameReferenceAs(proxy.Header);
        }
    }

    [Test]
    [Arguments("ReadAsync", false)]
    [Arguments("BrowseAsync", false)]
    [Arguments("BrowseNextAsync", false)]
    [Arguments("ReadAsync", true)]
    [Arguments("BrowseAsync", true)]
    [Arguments("BrowseNextAsync", true)]
    public async Task DiscoveryMapsServiceFailureAndRetainsOriginalException(string operation, bool failAsynchronously)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.ReturnContinuationForGeneratedEvents = true;
        proxy.FailOperation = operation;
        proxy.FailAsynchronously = failAsynchronously;
        var original = proxy.ServiceFailure;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(error.InnerException).IsSameReferenceAs(original);
        if (operation == "BrowseNextAsync")
        {
            await Assert.That(proxy.ReleasedContinuations.Count).IsEqualTo(1);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DiscoveryRejectsNonGoodServiceDespiteGoodOperation(bool uncertain)
    {
        using var proxy = new SessionProxy();
        var status = uncertain ? StatusCodes.Uncertain : StatusCodes.BadUserAccessDenied;
        proxy.Header.ServiceResult = status;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(uncertain
            ? FederationErrorCode.Unavailable : FederationErrorCode.PolicyDenied);
        await Assert.That(((ServiceResultException)error.InnerException!).StatusCode).IsEqualTo(status);
        await Assert.That(error.Data["OpcUa.ResponseHeader"]).IsSameReferenceAs(proxy.Header);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task DiscoveryAcceptsGoodStatusSubcodes()
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];
        proxy.ReadStatus = StatusCodes.GoodClamped;
        proxy.BrowseStatus = StatusCodes.GoodClamped;

        var eventTypes = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
            proxy, s_namespaceUris, s_notifier);

        await Assert.That(eventTypes.Count).IsEqualTo(1);
        await Assert.That(eventTypes[s_registryCreated]).IsEqualTo("io.xregistry.registry.created");
    }

    [Test]
    [Arguments("definition-class")]
    [Arguments("definition-mixed")]
    [Arguments("definition-duplicate")]
    [Arguments("parent-class")]
    [Arguments("parent-mixed")]
    [Arguments("parent-duplicate")]
    [Arguments("event-class")]
    [Arguments("child-class")]
    [Arguments("definition-namespace")]
    [Arguments("parent-namespace")]
    [Arguments("event-namespace")]
    [Arguments("child-namespace")]
    public async Task DiscoveryRejectsMalformedTypeAndNotifierDeclarations(string shape)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];
        proxy.ReferenceOverride = request =>
        {
            var relation = shape.Split('-')[0];
            var expected = relation switch
            {
                "definition" => ReferenceTypeIds.HasTypeDefinition,
                "parent" => ReferenceTypeIds.HasSubtype,
                "event" => ReferenceTypeIds.GeneratesEvent,
                "child" => ReferenceTypeIds.HasNotifier,
                _ => throw new InvalidOperationException("Unknown test relation.")
            };
            if (request.ReferenceTypeId != expected ||
                request.NodeId != (relation is "definition" or "child" ? s_notifier : s_registryType))
            {
                return null;
            }
            var type = relation switch
            {
                "definition" => s_registryType,
                "parent" => s_baseType,
                "event" => s_registryCreated,
                _ => s_groupNotifier
            };
            var valid = Declaration(type, relation == "child" ? NodeClass.Object : NodeClass.ObjectType);
            return shape.Split('-')[1] switch
            {
                "class" => [Declaration(type, NodeClass.Variable)],
                "mixed" => [valid, Declaration(s_otherBaseType, NodeClass.Variable)],
                "duplicate" => [valid, valid],
                "namespace" => [Declaration(new NodeId(42u, 9),
                    relation == "child" ? NodeClass.Object : NodeClass.ObjectType)],
                _ => throw new InvalidOperationException("Unknown malformed shape.")
            };
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        if (shape.EndsWith("-namespace", StringComparison.Ordinal))
        {
            await Assert.That(error.Message).IsEqualTo(
                "The event declaration refers to a NodeId outside the connected Server AddressSpace.");
        }
        await Assert.That(s_namespaceUris.Count).IsEqualTo(3);
    }

    [Test]
    public async Task DiscoveryRejectsUnmappedSelectedNotifierBeforeReadingIt()
    {
        using var proxy = new SessionProxy();

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                proxy, s_namespaceUris, new NodeId(42u, 9)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(proxy.ReadCount).IsEqualTo(0);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(0);
        await Assert.That(s_namespaceUris.Count).IsEqualTo(3);
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task DiscoveryEnforcesExactTypeAndNotifierDepthBudgets(bool typeHierarchy, bool exceedsBudget)
    {
        using var proxy = new SessionProxy();
        proxy.TypeDefinition = s_registryType;
        proxy.GeneratedEvents[s_registryType] = [new(s_registryCreated, "RegistryCreatedEventType")];
        var maxEdges = typeHierarchy ? 31 : 63;
        var edges = maxEdges + (exceedsBudget ? 1 : 0);
        var parent = typeHierarchy ? s_registryType : s_notifier;
        for (var index = 0; index < edges; index++)
        {
            var next = new NodeId((uint)(1000 + index), 2);
            if (typeHierarchy)
            {
                proxy.ParentTypes[parent] = [next];
            }
            else
            {
                proxy.NotifierChildren[parent] = [next];
                proxy.NotifierTypes[next] = s_registryType;
            }
            parent = next;
        }

        if (exceedsBudget)
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(proxy, s_namespaceUris, s_notifier));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(error.Message).IsEqualTo(typeHierarchy
                ? "The notifier ObjectType hierarchy exceeds the event discovery depth limit."
                : "The notifier hierarchy exceeds the event discovery depth limit.");
        }
        else
        {
            var events = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                proxy, s_namespaceUris, s_notifier);
            await Assert.That(events.Count).IsEqualTo(1);
            await Assert.That(events[s_registryCreated]).IsEqualTo("io.xregistry.registry.created");
        }
        await Assert.That(proxy.ReadCount).IsEqualTo(typeHierarchy ? 1 : 64);
        await Assert.That(s_namespaceUris.Count).IsEqualTo(3);
    }

    private static ReferenceDescription Declaration(NodeId node, NodeClass nodeClass,
        string browseName = "RegistryCreatedEventType", ushort browseNamespace = 2) => new()
        {
            NodeId = new ExpandedNodeId(node),
            BrowseName = new QualifiedName(browseName, browseNamespace),
            NodeClass = nodeClass
        };

    private sealed class SessionProxy() : TestSessionClient(new NodeId(1u))
    {
        public byte EventNotifier { get; set; } = 1;
        public Variant EventTypeIsAbstract { get; init; } = new(false);
        public List<NodeId> EventTypeReads { get; } = [];
        public NodeId SessionChangedTo { get; set; } = new(2u);
        public NodeId TypeDefinition { get; set; } = NodeId.Null;
        public NodeId CompanionEventBaseType { get; set; } = s_eventBaseType;
        public Dictionary<NodeId, NodeId[]> ParentTypes { get; } = [];
        public Dictionary<NodeId, (ExpandedNodeId NodeId, string BrowseName)[]> GeneratedEvents { get; } = [];
        public Dictionary<NodeId, NodeId> NotifierTypes { get; } = [];
        public Dictionary<NodeId, NodeId[]> NotifierChildren { get; } = [];
        public List<BrowseDescription> BrowseRequests { get; } = [];
        public List<bool> BrowseNextReleaseFlags { get; } = [];
        public bool ReturnContinuationForGeneratedEvents { get; set; }
        public NodeId ContinuationForTypeNode { get; set; } = NodeId.Null;
        public (ExpandedNodeId NodeId, string BrowseName)[] ContinuedEvents { get; set; } = [];
        public CancellationTokenSource? CancellationAfterEventBrowse { get; set; }
        public Action? AfterRead { get; set; }
        public Action? AfterBrowse { get; set; }
        public Action? AfterBrowseNext { get; set; }
        public StatusCode ReadStatus { get; set; }
        public StatusCode BrowseStatus { get; set; }
        public StatusCode NextStatus { get; set; }
        public StatusCode InitialEventBrowseStatus { get; set; }
        public StatusCode ReleaseStatus { get; set; }
        public byte[] NextContinuation { get; set; } = [];
        public List<byte[]> ReleasedContinuations { get; } = [];
        public string? FailOperation { get; set; }
        public ServiceResultException ServiceFailure { get; } = new(StatusCodes.BadUserAccessDenied);
        public ResponseHeader Header { get; } = new();
        public ArrayOf<DiagnosticInfo> Diagnostics { get; } = [new DiagnosticInfo { AdditionalInfo = "native diagnostic" }];
        public Func<BrowseDescription, ReferenceDescription[]?>? ReferenceOverride { get; set; }
        public int ReadCount { get; private set; }
        public int? ContinuedPagesRemaining { get; set; }

        public void ReplaceSession() => SessionId = SessionChangedTo;

        public override ValueTask<ReadResponse> ReadAsync(RequestHeader? requestHeader, double maxAge,
            TimestampsToReturn timestampsToReturn, ArrayOf<ReadValueId> nodesToRead, CancellationToken ct = default)
        {
            if (FailOperation == nameof(ReadAsync))
            {
                return Fail<ReadResponse>(ServiceFailure);
            }
            Variant value;
            if (nodesToRead[0].AttributeId == Attributes.IsAbstract)
            {
                EventTypeReads.Add(nodesToRead[0].NodeId);
                value = EventTypeIsAbstract;
            }
            else
            {
                ReadCount++;
                value = nodesToRead[0].AttributeId == Attributes.EventNotifier ? new Variant(EventNotifier) : default;
            }
            var response = new ReadResponse
            {
                ResponseHeader = Header,
                DiagnosticInfos = Diagnostics,
                Results = [new DataValue(value, ReadStatus)]
            };
            AfterRead?.Invoke();
            AfterRead = null;
            return new(response);
        }

        public override ValueTask<BrowseResponse> BrowseAsync(RequestHeader? requestHeader, ViewDescription? view,
            uint requestedMaxReferencesPerNode, ArrayOf<BrowseDescription> nodesToBrowse, CancellationToken ct = default)
        {
            if (FailOperation == nameof(BrowseAsync))
            {
                return Fail<BrowseResponse>(ServiceFailure);
            }
            var request = nodesToBrowse[0];
            BrowseRequests.Add(request);
            if (request.ReferenceTypeId == ReferenceTypeIds.HasSubtype &&
                request.NodeId == ContinuationForTypeNode)
            {
                ContinuationForTypeNode = NodeId.Null;
                return new(new BrowseResponse
                {
                    ResponseHeader = Header,
                    DiagnosticInfos = Diagnostics,
                    Results = [new BrowseResult
                    {
                        References = new ArrayOf<ReferenceDescription>(),
                        StatusCode = BrowseStatus,
                        ContinuationPoint = new ByteString(s_continuationPoint),
                    }]
                });
            }
            ReferenceDescription[] references;
            if (request.ReferenceTypeId == ReferenceTypeIds.HasTypeDefinition &&
                (request.NodeId == s_notifier || NotifierTypes.ContainsKey(request.NodeId)))
            {
                var type = request.NodeId == s_notifier ? TypeDefinition : NotifierTypes[request.NodeId];
                references = [Reference(new ExpandedNodeId(type), "RegistryType", NodeClass.ObjectType)];
            }
            else if (request.ReferenceTypeId == ReferenceTypeIds.HasNotifier &&
                NotifierChildren.TryGetValue(request.NodeId, out var children))
            {
                references = children.Select(node =>
                    Reference(new ExpandedNodeId(node), "Notifier", NodeClass.Object)).ToArray();
            }
            else if (request.ReferenceTypeId == ReferenceTypeIds.GeneratesEvent)
            {
                if (ReturnContinuationForGeneratedEvents)
                {
                    ReturnContinuationForGeneratedEvents = false;
                    CancellationAfterEventBrowse?.Cancel();
                    var continuationResponse = new BrowseResponse
                    {
                        ResponseHeader = Header,
                        DiagnosticInfos = Diagnostics,
                        Results = [new BrowseResult
                        {
                            References = new ArrayOf<ReferenceDescription>(),
                            StatusCode = InitialEventBrowseStatus,
                            ContinuationPoint = new ByteString(s_continuationPoint),
                        }]
                    };
                    AfterBrowse?.Invoke();
                    AfterBrowse = null;
                    return new(continuationResponse);
                }
                references = GeneratedEvents.TryGetValue(request.NodeId, out var events)
                    ? events.Select(item => Reference(item.NodeId, item.BrowseName, NodeClass.ObjectType)).ToArray()
                    : [];
            }
            else if (request.ReferenceTypeId == ReferenceTypeIds.HasSubtype &&
                request.BrowseDirection == BrowseDirection.Inverse)
            {
                var isGeneratedEvent = GeneratedEvents.Values.SelectMany(static events => events)
                    .Concat(ContinuedEvents)
                    .Any(item => item.NodeId.Equals(new ExpandedNodeId(request.NodeId)));
                var parentTypes = ParentTypes.TryGetValue(request.NodeId, out var configuredParents)
                    ? configuredParents
                    : request.NodeId == CompanionEventBaseType
                        ? [ObjectTypeIds.BaseEventType]
                        : isGeneratedEvent ? [CompanionEventBaseType] : [];
                references = parentTypes.Select(parentType =>
                    Reference(new ExpandedNodeId(parentType),
                        parentType == CompanionEventBaseType ? "XRegistryEventType" :
                        parentType == ObjectTypeIds.BaseEventType ? "BaseEventType" : "BaseType",
                        NodeClass.ObjectType)).ToArray();
            }
            else
            {
                references = [];
            }

            var response = new BrowseResponse
            {
                ResponseHeader = Header,
                DiagnosticInfos = Diagnostics,
                Results = [new BrowseResult
                {
                    References = new ArrayOf<ReferenceDescription>(ReferenceOverride?.Invoke(request) ?? references),
                    StatusCode = BrowseStatus
                }]
            };
            return new(response);
        }

        public override ValueTask<BrowseNextResponse> BrowseNextAsync(RequestHeader? requestHeader,
            bool releaseContinuationPoints, ArrayOf<ByteString> continuationPoints, CancellationToken ct = default)
        {
            if (FailOperation == nameof(BrowseNextAsync) && !releaseContinuationPoints)
            {
                return Fail<BrowseNextResponse>(ServiceFailure);
            }
            BrowseNextReleaseFlags.Add(releaseContinuationPoints);
            if (continuationPoints.Count != 1 ||
                (!continuationPoints[0].ToArray().SequenceEqual(s_continuationPoint) &&
                 !continuationPoints[0].ToArray().SequenceEqual(NextContinuation)))
            {
                throw new InvalidOperationException("The test received an unexpected continuation point.");
            }
            if (releaseContinuationPoints)
            {
                ReleasedContinuations.Add(continuationPoints[0].ToArray());
            }
            var references = releaseContinuationPoints
                ? []
                : ContinuedEvents.Select(item => Reference(item.NodeId, item.BrowseName, NodeClass.ObjectType)).ToArray();
            var continuation = NextContinuation;
            if (!releaseContinuationPoints && ContinuedPagesRemaining is { } remaining)
            {
                ContinuedPagesRemaining = remaining - 1;
                if (remaining <= 0)
                {
                    continuation = [];
                }
            }
            var response = new BrowseNextResponse
            {
                ResponseHeader = Header,
                DiagnosticInfos = Diagnostics,
                Results = [new BrowseResult
                {
                    References = new ArrayOf<ReferenceDescription>(references),
                    StatusCode = releaseContinuationPoints ? ReleaseStatus : NextStatus,
                    ContinuationPoint = releaseContinuationPoints ? default : new ByteString(continuation)
                }]
            };
            AfterBrowseNext?.Invoke();
            AfterBrowseNext = null;
            return new(response);
        }

        private static ReferenceDescription Reference(
            ExpandedNodeId node, string browseName, NodeClass nodeClass) => new()
            {
                NodeId = node,
                BrowseName = new QualifiedName(browseName, node.NamespaceIndex),
                NodeClass = nodeClass,
            };
    }
}
