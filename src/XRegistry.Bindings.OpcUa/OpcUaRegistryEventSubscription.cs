// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;
using Opc.Ua.Client;
using XRegistry.Federation;

namespace XRegistry.Bindings.OpcUa;

/// <summary>Receives one validated xRegistry event from an OPC UA subscription.</summary>
public sealed class OpcUaRegistryEventEventArgs(OpcUaRegistryEvent value) : EventArgs
{
    /// <summary>The decoded event.</summary>
    public OpcUaRegistryEvent Value { get; } = value;
}

/// <summary>Describes a select clause that the Server did not accept.</summary>
public sealed record OpcUaEventFilterFieldIssue(string FieldName, int FieldIndex, ServiceResult Result);

/// <summary>Discovers xRegistry EventTypes and owns an OPC UA event Subscription.</summary>
public sealed class OpcUaRegistryEventSubscription : IAsyncDisposable
{
    private const byte SubscribeToEventsMask = 1;
    private const int MaxTypeDepth = 32;
    private const int MaxNotifierDepth = 64;
    private const uint MaxReferencesPerBrowse = 1000;
    private const string CompanionNamespaceUri = "http://opcfoundation.org/UA/xRegistry/";
    private const string CompanionEventType = "XRegistryEventType";
    private static readonly Lazy<ITelemetryContext> s_telemetry =
        new(() => DefaultTelemetry.Create(static _ => { }));

    private static readonly Dictionary<string, string> s_canonicalTypes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RegistryCreatedEventType"] = "io.xregistry.registry.created",
            ["RegistryUpdatedEventType"] = "io.xregistry.registry.updated",
            ["RegistryDeletedEventType"] = "io.xregistry.registry.deleted",
            ["ModelUpdatedEventType"] = "io.xregistry.model.updated",
            ["ModelSourceUpdatedEventType"] = "io.xregistry.modelsource.updated",
            ["CapabilitiesUpdatedEventType"] = "io.xregistry.capabilities.updated",
            ["GroupCreatedEventType"] = "io.xregistry.group.created",
            ["GroupUpdatedEventType"] = "io.xregistry.group.updated",
            ["GroupDeprecatedEventType"] = "io.xregistry.group.deprecated",
            ["GroupUndeprecatedEventType"] = "io.xregistry.group.deprecated",
            ["GroupDeletedEventType"] = "io.xregistry.group.deleted",
            ["ResourceCreatedEventType"] = "io.xregistry.resource.created",
            ["ResourceUpdatedEventType"] = "io.xregistry.resource.updated",
            ["ResourceDeprecatedEventType"] = "io.xregistry.resource.deprecated",
            ["ResourceUndeprecatedEventType"] = "io.xregistry.resource.deprecated",
            ["ResourceDeletedEventType"] = "io.xregistry.resource.deleted",
            ["VersionCreatedEventType"] = "io.xregistry.version.created",
            ["VersionUpdatedEventType"] = "io.xregistry.version.updated",
            ["VersionDeletedEventType"] = "io.xregistry.version.deleted",
        };

    private readonly ManagedSession session;
    private readonly OpcUaEventSubscriptionEngineFactory eventEngine;
    private readonly Subscription subscription;
    private readonly EventMonitoredItem monitoredItem;
    private readonly OpcUaRegistryEventDecoder decoder;
    private readonly object stopGate = new();
    private Task? stopTask;
    private uint remoteSubscriptionId;
    private SessionOwner? remoteSubscriptionOwner;
    private bool creationCompleted;
    private IReadOnlyList<OpcUaEventFilterFieldIssue> filterIssues = [];

    private sealed record SessionOwner(NodeId SessionId, NodeId AuthenticationToken);

    private sealed class EventMonitoredItem(ITelemetryContext telemetry, MonitoredItemOptions options)
        : MonitoredItem(telemetry, options)
    {
        public void RecordCreation(MonitoredItemCreateRequest request, MonitoredItemCreateResult result,
            ArrayOf<DiagnosticInfo> diagnostics, ResponseHeader responseHeader) =>
            SetCreateResult(request, result, 0, diagnostics, responseHeader);
    }

    private OpcUaRegistryEventSubscription(OpcUaSessionConnection connection, Subscription subscription,
        EventMonitoredItem monitoredItem, OpcUaRegistryEventDecoder decoder)
    {
        session = connection.Session;
        eventEngine = connection.EventSubscriptionEngine;
        this.subscription = subscription;
        this.monitoredItem = monitoredItem;
        this.decoder = decoder;
        monitoredItem.Notification += OnNotification;
    }

    /// <summary>Raised for each recognized, valid xRegistry event.</summary>
    public event EventHandler<OpcUaRegistryEventEventArgs>? EventReceived;

    /// <summary>Raised when a subscription notification cannot be decoded.</summary>
    public event EventHandler<Exception>? NotificationFailed;

    /// <summary>Optional event fields rejected by the Server when the MonitoredItem was created.</summary>
    public IReadOnlyList<OpcUaEventFilterFieldIssue> FilterIssues => filterIssues;

    /// <summary>Discovers declared xRegistry EventTypes across the notifier hierarchy and ObjectType supertypes.</summary>
    public static async ValueTask<IReadOnlyDictionary<NodeId, string>> DiscoverEventTypesAsync(
        ISessionClient session, NamespaceTable namespaceUris, NodeId notifier,
        int maxBrowsePages = 10_000, int maxReferences = 1_000_000, int maxNotifiers = 10_000,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return await DiscoverEventTypesForSessionAsync(session, namespaceUris, notifier, session.SessionId,
            maxBrowsePages, maxReferences, maxNotifiers, cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<IReadOnlyDictionary<NodeId, string>> DiscoverEventTypesForSessionAsync(
        ISessionClient session, NamespaceTable namespaceUris, NodeId notifier, NodeId expectedSession,
        int maxBrowsePages = 10_000, int maxReferences = 1_000_000, int maxNotifiers = 10_000,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(namespaceUris);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBrowsePages);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReferences);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxNotifiers);
        if (notifier.IsNull)
        {
            throw new ArgumentException("A notifier NodeId is required.", nameof(notifier));
        }
        _ = ToLocalNodeId(namespaceUris, new ExpandedNodeId(notifier));
        RequireSession(session, expectedSession);
        var budget = new DiscoveryBudget(maxBrowsePages, maxReferences, maxNotifiers);

        var rootSupportsEvents =
            await SupportsEventSubscriptionsAsync(session, expectedSession, notifier, cancellationToken)
                .ConfigureAwait(false);
        if (!rootSupportsEvents)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The selected OPC UA Object does not support event subscriptions.");
        }

        var discovered = new EventTypeCatalog();
        var scheduled = new HashSet<NodeId> { notifier };
        var heights = new Dictionary<NodeId, int>();
        budget.ChargeNotifier();
        await VisitAsync(notifier, 0).ConfigureAwait(false);
        if (discovered.CanonicalTypes.Count == 0)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The notifier hierarchy declares no recognized xRegistry EventTypes.");
        }
        return discovered.CanonicalTypes;

        async ValueTask<int> VisitAsync(NodeId node, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // An active ancestor is a cycle. A completed subtree may have several parents.
            if (heights.TryGetValue(node, out var height) && height < 0)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage, "The notifier hierarchy contains a cycle.");
            }
            if (depth + height >= MaxNotifierDepth)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The notifier hierarchy exceeds the event discovery depth limit.");
            }
            if (!heights.TryAdd(node, -1)) { return height; }

            var supportsEvents = node == notifier ||
                await SupportsEventSubscriptionsAsync(session, expectedSession, node, cancellationToken)
                    .ConfigureAwait(false);
            if (supportsEvents)
            {
                var typeDefinitions = await BrowseAllAsync(session, node, BrowseDirection.Forward,
                    ReferenceTypeIds.HasTypeDefinition, expectedSession, budget, cancellationToken)
                    .ConfigureAwait(false);
                if (typeDefinitions.Count != 1 || typeDefinitions[0].NodeClass != NodeClass.ObjectType)
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        "An event notifier must have exactly one ObjectType definition.");
                }
                await AddEventTypesForTypeHierarchyAsync(session, namespaceUris,
                    ToLocalNodeId(namespaceUris, typeDefinitions[0].NodeId), discovered,
                    expectedSession, budget, cancellationToken).ConfigureAwait(false);
            }

            var children = await BrowseAllAsync(session, node, BrowseDirection.Forward,
                ReferenceTypeIds.HasNotifier, expectedSession, budget, cancellationToken).ConfigureAwait(false);
            var targets = new List<NodeId>();
            foreach (var child in children)
            {
                if (child.NodeClass != NodeClass.Object)
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        "A HasNotifier reference must identify an Object.");
                }
                var childNode = ToLocalNodeId(namespaceUris, child.NodeId);
                if (scheduled.Add(childNode)) { budget.ChargeNotifier(); }
                targets.Add(childNode);
            }
            foreach (var child in targets)
            {
                height = Math.Max(height, 1 + await VisitAsync(child, depth + 1).ConfigureAwait(false));
            }
            heights[node] = height;
            return height;
        }
    }

    private sealed class EventTypeCatalog
    {
        public Dictionary<NodeId, string> CanonicalTypes { get; } = [];
        public Dictionary<NodeId, string> NamesByNode { get; } = [];
        public Dictionary<string, NodeId> NodesByName { get; } = new(StringComparer.Ordinal);
        public NodeId BaseType { get; set; } = NodeId.Null;
    }

    private sealed class DiscoveryBudget(int pages, int references, int notifiers)
    {
        private int remainingPages = pages;
        private int remainingReferences = references;
        private int remainingNotifiers = notifiers;

        public void ChargePage() => Charge(ref remainingPages, 1, "page");
        public void ChargeReferences(int count) => Charge(ref remainingReferences, count, "reference");
        public void ChargeNotifier() => Charge(ref remainingNotifiers, 1, "notifier");

        private static void Charge(ref int remaining, int count, string kind)
        {
            if (count > remaining)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    $"The event discovery {kind} budget is exhausted.");
            }
            remaining -= count;
        }
    }

    private static async ValueTask AddEventTypesForTypeHierarchyAsync(ISessionClient session,
        NamespaceTable namespaceUris, NodeId typeDefinition, EventTypeCatalog discovered,
        NodeId expectedSession, DiscoveryBudget budget, CancellationToken cancellationToken)
    {
        var visited = new HashSet<NodeId>();
        var current = typeDefinition;
        for (var depth = 0; !current.IsNull; depth++)
        {
            if (depth >= MaxTypeDepth)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The notifier ObjectType hierarchy exceeds the event discovery depth limit.");
            }
            if (!visited.Add(current))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The notifier ObjectType hierarchy contains a cycle.");
            }

            var eventReferences = await BrowseAllAsync(session, current, BrowseDirection.Forward,
                ReferenceTypeIds.GeneratesEvent, expectedSession, budget, cancellationToken).ConfigureAwait(false);
            foreach (var reference in eventReferences)
            {
                if (reference.BrowseName.Name is { } browseName &&
                    s_canonicalTypes.TryGetValue(browseName, out var canonicalType))
                {
                    if (reference.BrowseName.NamespaceIndex >= namespaceUris.Count)
                    {
                        throw new FederationException(FederationErrorCode.InvalidPackage,
                            "An event BrowseName refers to an unknown namespace.");
                    }
                    if (!IsCompanionNamespace(namespaceUris, reference.BrowseName.NamespaceIndex))
                    {
                        continue;
                    }
                    if (reference.NodeClass != NodeClass.ObjectType)
                    {
                        throw new FederationException(FederationErrorCode.InvalidPackage,
                            "A recognized GeneratesEvent declaration must identify an ObjectType.");
                    }
                    var eventTypeNode = ToLocalNodeId(namespaceUris, reference.NodeId);
                    if (!IsCompanionNamespace(namespaceUris, eventTypeNode.NamespaceIndex))
                    {
                        throw new FederationException(FederationErrorCode.InvalidPackage,
                            "A companion EventType must have a NodeId in the companion namespace.");
                    }
                    if (discovered.NamesByNode.TryGetValue(eventTypeNode, out var existingName))
                    {
                        if (!string.Equals(existingName, browseName, StringComparison.Ordinal))
                        {
                            throw new FederationException(FederationErrorCode.InvalidPackage,
                                "One OPC UA EventType NodeId has multiple companion BrowseNames.");
                        }
                        continue;
                    }
                    if (discovered.NodesByName.TryGetValue(browseName, out var existingNode) &&
                        existingNode != eventTypeNode)
                    {
                        throw new FederationException(FederationErrorCode.InvalidPackage,
                            "A companion EventType BrowseName identifies multiple NodeIds.");
                    }
                    await ValidateCompanionEventTypeAsync(session, namespaceUris, eventTypeNode,
                        discovered, expectedSession, budget, cancellationToken).ConfigureAwait(false);
                    discovered.NamesByNode.Add(eventTypeNode, browseName);
                    discovered.NodesByName.Add(browseName, eventTypeNode);
                    discovered.CanonicalTypes.Add(eventTypeNode, canonicalType);
                }
            }

            var parents = await BrowseAllAsync(session, current, BrowseDirection.Inverse,
                ReferenceTypeIds.HasSubtype, expectedSession, budget, cancellationToken).ConfigureAwait(false);
            if (parents.Count > 1)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The notifier ObjectType has competing supertypes.");
            }
            if (parents.Count == 1 && parents[0].NodeClass != NodeClass.ObjectType)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The notifier ObjectType hierarchy contains a non-ObjectType supertype.");
            }
            current = parents.Count == 0 ? NodeId.Null : ToLocalNodeId(namespaceUris, parents[0].NodeId);
        }
    }

    private static async ValueTask ValidateCompanionEventTypeAsync(ISessionClient session,
        NamespaceTable namespaceUris, NodeId eventType, EventTypeCatalog discovered, NodeId expectedSession,
        DiscoveryBudget budget, CancellationToken cancellationToken)
    {
        var isAbstract = await ReadValueAsync(session, expectedSession, eventType,
            Attributes.IsAbstract, cancellationToken).ConfigureAwait(false);
        if (isAbstract.AsBoxedObject() is not false)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "A recognized xRegistry event must have a concrete EventType.");
        }
        var parents = await BrowseAllAsync(session, eventType, BrowseDirection.Inverse,
            ReferenceTypeIds.HasSubtype, expectedSession, budget, cancellationToken).ConfigureAwait(false);
        if (parents.Count != 1 || parents[0].NodeClass != NodeClass.ObjectType ||
            !string.Equals(parents[0].BrowseName.Name, CompanionEventType, StringComparison.Ordinal) ||
            !IsCompanionNamespace(namespaceUris, parents[0].BrowseName.NamespaceIndex))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "A companion EventType must have exactly one XRegistryEventType supertype.");
        }
        var baseType = ToLocalNodeId(namespaceUris, parents[0].NodeId);
        if (!IsCompanionNamespace(namespaceUris, baseType.NamespaceIndex))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "XRegistryEventType must have a NodeId in the companion namespace.");
        }
        if (!discovered.BaseType.IsNull)
        {
            if (discovered.BaseType != baseType)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "Companion EventTypes identify different XRegistryEventType supertypes.");
            }
            return;
        }

        var baseParents = await BrowseAllAsync(session, baseType, BrowseDirection.Inverse,
            ReferenceTypeIds.HasSubtype, expectedSession, budget, cancellationToken).ConfigureAwait(false);
        if (baseParents.Count != 1 || baseParents[0].NodeClass != NodeClass.ObjectType ||
            ToLocalNodeId(namespaceUris, baseParents[0].NodeId) != ObjectTypeIds.BaseEventType)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "XRegistryEventType must have exactly one BaseEventType supertype.");
        }
        discovered.BaseType = baseType;
    }

    private static bool IsCompanionNamespace(NamespaceTable namespaceUris, ushort index) =>
        index < namespaceUris.Count &&
        string.Equals(namespaceUris.GetString(index), CompanionNamespaceUri, StringComparison.Ordinal);

    /// <summary>Discovers EventTypes, creates a Reporting event MonitoredItem, and starts publishing.</summary>
    public static async ValueTask<OpcUaRegistryEventSubscription> CreateAsync(
        OpcUaSessionConnection connection, NodeId notifier, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var expectedSession = connection.Session.SessionId;
        var namespaceUris = await connection.Adapter.ReadNamespaceArrayAsync(cancellationToken)
            .ConfigureAwait(false);
        RequireSession(connection.Session, expectedSession);
        var eventTypes = await DiscoverEventTypesForSessionAsync(connection.Session, namespaceUris, notifier,
            expectedSession, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        RequireSession(connection.Session, expectedSession);
        var decoder = new OpcUaRegistryEventDecoder(eventTypes);
        var eventNamespace = eventTypes.Keys.Select(static node => node.NamespaceIndex).Distinct().ToArray();
        if (eventNamespace.Length != 1)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "Discovered xRegistry EventTypes do not share one namespace index.");
        }

        using var idReservation = connection.EventSubscriptionEngine.Reserve();
        var subscription = new Subscription(s_telemetry.Value, new SubscriptionOptions { PublishingEnabled = false });
        var monitoredItem = new EventMonitoredItem(s_telemetry.Value, new MonitoredItemOptions
        {
            StartNodeId = notifier,
            AttributeId = Attributes.EventNotifier,
            MonitoringMode = MonitoringMode.Reporting,
            Filter = CreateEventFilter(eventNamespace[0]),
        });
        var result = new OpcUaRegistryEventSubscription(connection, subscription, monitoredItem, decoder);
        try
        {
            var owner = CaptureSessionOwner(connection.Session);
            if (owner.SessionId != expectedSession)
            {
                throw new FederationException(FederationErrorCode.Unavailable,
                    "The OPC UA Session changed before creating the event Subscription.");
            }
            result.remoteSubscriptionOwner = owner;
        }
        catch
        {
            monitoredItem.Notification -= result.OnNotification;
            subscription.Dispose();
            throw;
        }
        if (!connection.Session.AddSubscription(subscription))
        {
            monitoredItem.Notification -= result.OnNotification;
            subscription.Dispose();
            throw new FederationException(FederationErrorCode.Unavailable,
                "The OPC UA Session rejected the event Subscription.");
        }

        var creationAttempted = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            creationAttempted = true;
            await subscription.CreateAsync(cancellationToken).ConfigureAwait(false);
            result.remoteSubscriptionId = subscription.Id;
            idReservation.Remember(result.remoteSubscriptionId);
            result.RequireNotificationIdentity();
            subscription.AddItem(monitoredItem);
            await result.CreateMonitoredItemAsync(cancellationToken).ConfigureAwait(false);
            result.RequireNotificationIdentity();
            result.eventEngine.Track(result.remoteSubscriptionId, expectedSession, subscription);
            _ = await OpcUaSessionAdapter.InvokeAsync(async () =>
            {
                await subscription.SetPublishingModeAsync(true, cancellationToken).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
            result.RequireNotificationIdentity();
            var owner = result.RequireSubscriptionOwner();
            // The SDK updates its local publishing state but does not expose an Uncertain result.
            var confirmation = await OpcUaSessionAdapter.InvokeAsync(() => connection.Session.SetPublishingModeAsync(
                new RequestHeader { AuthenticationToken = owner.AuthenticationToken }, true,
                [result.remoteSubscriptionId], cancellationToken)).ConfigureAwait(false);
            _ = OpcUaSessionAdapter.Single(confirmation.Results, static status => status,
                confirmation.DiagnosticInfos, confirmation.ResponseHeader);
            result.RequireNotificationIdentity();
            Volatile.Write(ref result.creationCompleted, true);
            return result;
        }
        catch (Exception createFailure)
        {
            monitoredItem.Notification -= result.OnNotification;
            var reusedId = createFailure.Data["OpcUa.SubscriptionIdReused"] is true;
            if (result.remoteSubscriptionId == 0 && subscription.Created)
            {
                result.remoteSubscriptionId = subscription.Id;
            }
            if (result.remoteSubscriptionId != 0 && idReservation.IsPending)
            {
                idReservation.Remember(result.remoteSubscriptionId);
            }
            if (creationAttempted && result.remoteSubscriptionId == 0)
            {
                createFailure.Data["OpcUa.SubscriptionCreationOutcomeUnknown"] = true;
            }
            Exception reportedFailure = createFailure;
            var native = createFailure switch
            {
                ServiceResultException direct => direct,
                FederationException { InnerException: ServiceResultException mapped } => mapped,
                _ => null,
            };
            if (cancellationToken.IsCancellationRequested &&
                native?.StatusCode.CodeBits == StatusCodes.BadRequestInterrupted.CodeBits)
            {
                reportedFailure = new OperationCanceledException(
                    "The Subscription creation request was cancelled.", createFailure, cancellationToken);
                if (creationAttempted && result.remoteSubscriptionId == 0)
                {
                    reportedFailure.Data["OpcUa.SubscriptionCreationOutcomeUnknown"] = true;
                }
            }
            try
            {
                if (reusedId)
                {
                    // The returned ID may still belong to another Subscription.
                    result.DetachSubscription();
                    subscription.Dispose();
                }
                else if (result.remoteSubscriptionId != 0)
                {
                    await result.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    result.DetachSubscription();
                    subscription.Dispose();
                }
            }
            catch (Exception cleanupFailure)
            {
                if (reportedFailure is OperationCanceledException)
                {
                    reportedFailure.Data["OpcUa.SubscriptionCleanupFailure"] = cleanupFailure;
                }
                else
                {
                    reportedFailure = new AggregateException(
                        "Creating the OPC UA event Subscription failed and cleanup also failed.",
                        reportedFailure, cleanupFailure);
                }
                if (result.remoteSubscriptionId != 0 && !reusedId)
                {
                    reportedFailure.Data["OpcUa.SubscriptionId"] = result.remoteSubscriptionId;
                    reportedFailure.Data["OpcUa.PendingSubscription"] = result;
                }
            }
            if (reusedId)
            {
                reportedFailure.Data["OpcUa.SubscriptionId"] = result.remoteSubscriptionId;
                reportedFailure.Data["OpcUa.SubscriptionIdReused"] = true;
                reportedFailure.Data["OpcUa.SubscriptionCreationOutcomeUnknown"] = true;
            }
            if (creationAttempted && result.remoteSubscriptionId == 0 &&
                createFailure.Data.Contains("OpcUa.SubscriptionCreationOutcomeUnknown"))
            {
                reportedFailure.Data["OpcUa.SubscriptionCreationOutcomeUnknown"] = true;
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(reportedFailure).Throw();
            throw;
        }
    }

    private async ValueTask CreateMonitoredItemAsync(CancellationToken cancellationToken)
    {
        var owner = RequireSubscriptionOwner();
        var filter = monitoredItem.Filter ?? throw new FederationException(FederationErrorCode.InvalidPackage,
            "The OPC UA event MonitoredItem has no event filter.");
        var request = new MonitoredItemCreateRequest
        {
            ItemToMonitor = new ReadValueId
            {
                NodeId = monitoredItem.ResolvedNodeId,
                AttributeId = monitoredItem.AttributeId,
                IndexRange = monitoredItem.IndexRange,
                DataEncoding = monitoredItem.Encoding,
            },
            MonitoringMode = monitoredItem.MonitoringMode,
            RequestedParameters = new MonitoringParameters
            {
                ClientHandle = monitoredItem.ClientHandle,
                SamplingInterval = monitoredItem.SamplingInterval,
                QueueSize = monitoredItem.QueueSize,
                DiscardOldest = monitoredItem.DiscardOldest,
                Filter = new ExtensionObject(filter),
            },
        };
        var response = await OpcUaSessionAdapter.InvokeAsync(() => session.CreateMonitoredItemsAsync(
            new RequestHeader { AuthenticationToken = owner.AuthenticationToken }, remoteSubscriptionId,
            subscription.TimestampsToReturn, [request], cancellationToken)).ConfigureAwait(false);
        var created = OpcUaSessionAdapter.Single(response.Results, static item => item.StatusCode,
            response.DiagnosticInfos, response.ResponseHeader);
        RequireNotificationIdentity();
        filterIssues = ValidateFilterResult(created.FilterResult, decoder, session.MessageContext,
            response.ResponseHeader);
        monitoredItem.RecordCreation(request, created, response.DiagnosticInfos, response.ResponseHeader);
        if (!monitoredItem.Status.Created)
        {
            throw new FederationException(FederationErrorCode.Unavailable,
                "The OPC UA event MonitoredItem was not created.");
        }
    }

    internal static IReadOnlyList<OpcUaEventFilterFieldIssue> ValidateFilterResult(
        ExtensionObject result, OpcUaRegistryEventDecoder decoder, IServiceMessageContext messageContext,
        ResponseHeader? responseHeader)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(messageContext);
        if (result.IsNull)
        {
            return [];
        }
        if (!result.TryGetValue<EventFilterResult>(out var eventResult, messageContext) ||
            !MatchesFilterResultType(result.TypeId, eventResult, messageContext.NamespaceUris))
        {
            var failure = new FederationException(FederationErrorCode.InvalidPackage,
                "The OPC UA event MonitoredItem returned an unexpected filter result type.");
            failure.Data["OpcUa.EventFilterResult"] = result;
            if (responseHeader is not null)
            {
                failure.Data["OpcUa.ResponseHeader"] = responseHeader;
            }
            throw failure;
        }
        var diagnostics = eventResult.SelectClauseDiagnosticInfos;
        var where = eventResult.WhereClauseResult;
        if (eventResult.SelectClauseResults.Count != OpcUaRegistryEventDecoder.EventFields.Length ||
            (diagnostics.Count != 0 && diagnostics.Count != OpcUaRegistryEventDecoder.EventFields.Length) ||
            where is null || where.ElementResults.Count != 0 || where.ElementDiagnosticInfos.Count != 0)
        {
            var failure = new FederationException(FederationErrorCode.InvalidPackage,
                "The OPC UA event MonitoredItem returned a malformed filter result.");
            failure.Data["OpcUa.EventFilterResult"] = eventResult;
            if (responseHeader is not null)
            {
                failure.Data["OpcUa.ResponseHeader"] = responseHeader;
            }
            throw failure;
        }

        var issues = new List<OpcUaEventFilterFieldIssue>();
        for (var index = 0; index < OpcUaRegistryEventDecoder.EventFields.Length; index++)
        {
            var status = eventResult.SelectClauseResults[index];
            if (StatusCode.IsGood(status))
            {
                continue;
            }
            var detail = new ServiceResult(status, index, diagnostics, responseHeader?.StringTable ?? default);
            var required = index < 7 || (index == 7 && decoder.RequiresEpoch) ||
                (index == 8 && decoder.RequiresMetaEpoch);
            if (required)
            {
                var failure = OpcUaSessionAdapter.StatusFailure(status, diagnostics, responseHeader,
                    new ServiceResultException(detail));
                failure.Data["OpcUa.EventFilterField"] = OpcUaRegistryEventDecoder.EventFields[index];
                failure.Data["OpcUa.EventFilterFieldIndex"] = index;
                failure.Data["OpcUa.EventFilterResult"] = eventResult;
                throw failure;
            }
            issues.Add(new(OpcUaRegistryEventDecoder.EventFields[index], index, detail));
        }
        return issues.AsReadOnly();
    }

    private static bool MatchesFilterResultType(ExpandedNodeId actual, EventFilterResult expected,
        NamespaceTable namespaceUris) =>
        MatchesTypeId(actual, expected.TypeId, namespaceUris) ||
        MatchesTypeId(actual, expected.BinaryEncodingId, namespaceUris) ||
        MatchesTypeId(actual, expected.XmlEncodingId, namespaceUris);

    private static bool MatchesTypeId(ExpandedNodeId actual, ExpandedNodeId expected, NamespaceTable namespaceUris)
    {
        if (actual.IsNull || expected.IsNull || actual.ServerIndex != 0 || expected.ServerIndex != 0)
        {
            return false;
        }
        if (actual == expected)
        {
            return true;
        }
        var actualLocal = ExpandedNodeId.ToNodeId(actual, namespaceUris, updateNamespaceTable: false);
        var expectedLocal = ExpandedNodeId.ToNodeId(expected, namespaceUris, updateNamespaceTable: false);
        return actualLocal is { IsNull: false } && expectedLocal is { IsNull: false } &&
            actualLocal == expectedLocal;
    }

    /// <summary>Deletes the monitored item and Subscription from the Server.</summary>
    public ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        lock (stopGate)
        {
            if (stopTask is null || stopTask.IsFaulted || stopTask.IsCanceled)
            {
                stopTask = StopCoreAsync(cancellationToken);
            }
            return new ValueTask(stopTask.WaitAsync(cancellationToken));
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        monitoredItem.Notification -= OnNotification;
        try
        {
            var owner = RequireSubscriptionOwner();
            if (subscription.Created)
            {
                if (subscription.Id != remoteSubscriptionId)
                {
                    throw new FederationException(FederationErrorCode.Unavailable,
                        "The OPC UA Subscription was recreated before its original deletion was confirmed.");
                }
            }
            if (remoteSubscriptionId != 0)
            {
                var response = await OpcUaSessionAdapter.InvokeAsync(() => session.DeleteSubscriptionsAsync(
                    new RequestHeader { AuthenticationToken = owner.AuthenticationToken },
                    [remoteSubscriptionId], cancellationToken)).ConfigureAwait(false);
                _ = RequireSubscriptionOwner();
                _ = OpcUaSessionAdapter.Single(response.Results,
                    static status => status.CodeBits == StatusCodes.BadSubscriptionIdInvalid.CodeBits
                        ? StatusCodes.Good : status,
                    response.DiagnosticInfos, response.ResponseHeader);
                if (subscription.Created && subscription.Id != remoteSubscriptionId)
                {
                    throw new FederationException(FederationErrorCode.Unavailable,
                        "The OPC UA Subscription was recreated during deletion.");
                }
            }
            DetachSubscription();
            _ = RequireSubscriptionOwner();
            remoteSubscriptionId = 0;
            remoteSubscriptionOwner = null;
        }
        catch (FederationException failure) when (cancellationToken.IsCancellationRequested &&
            failure.InnerException is ServiceResultException native &&
            native.StatusCode.CodeBits == StatusCodes.BadRequestInterrupted.CodeBits)
        {
            if (Volatile.Read(ref creationCompleted))
            {
                monitoredItem.Notification += OnNotification;
            }
            throw new OperationCanceledException("The Subscription deletion request was cancelled.",
                failure, cancellationToken);
        }
        catch
        {
            if (Volatile.Read(ref creationCompleted))
            {
                monitoredItem.Notification += OnNotification;
            }
            throw;
        }
        subscription.Dispose();
    }

    private void DetachSubscription()
    {
        eventEngine.Untrack(remoteSubscriptionId, subscription);
        // Avoid an SDK deletion under a potentially different Session.
        if (!session.RemoveTransferredSubscription(subscription))
        {
            throw new FederationException(FederationErrorCode.Unavailable,
                "The OPC UA Subscription could not be removed from its Session.");
        }
    }

    private SessionOwner RequireSubscriptionOwner()
    {
        var owner = remoteSubscriptionOwner;
        if (owner is null || owner != CaptureSessionOwner(session))
        {
            throw new FederationException(FederationErrorCode.Unavailable,
                "The OPC UA Session changed before Subscription deletion could be confirmed.");
        }
        return owner;
    }

    private static SessionOwner CaptureSessionOwner(ManagedSession session)
    {
        try
        {
            var first = session.SaveSessionConfiguration();
            var second = session.SaveSessionConfiguration();
            if (first.SessionId.IsNull || first.AuthenticationToken.IsNull ||
                first.SessionId != second.SessionId || first.AuthenticationToken != second.AuthenticationToken)
            {
                throw new FederationException(FederationErrorCode.Unavailable,
                    "The OPC UA Session identity is unavailable or changing.");
            }
            return new(first.SessionId, first.AuthenticationToken);
        }
        catch (ServiceResultException failure)
        {
            throw new FederationException(FederationErrorCode.Unavailable,
                "The OPC UA Session identity is unavailable.", innerException: failure);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => StopAsync(CancellationToken.None);

    private void OnNotification(MonitoredItem item, MonitoredItemNotificationEventArgs args)
    {
        if (!Volatile.Read(ref creationCompleted))
        {
            return;
        }
        if (args.NotificationValue is not EventFieldList fields)
        {
            NotificationFailed?.Invoke(this, new InvalidOperationException(
                "The OPC UA event MonitoredItem returned a non-event notification."));
            return;
        }

        OpcUaRegistryEvent? decoded;
        bool recognized;
        try
        {
            RequireNotificationIdentity();
            recognized = decoder.TryDecode(fields, out decoded);
            if (recognized && decoded is not null)
            {
                RequireNotificationIdentity();
            }
        }
        catch (FederationException exception)
        {
            NotificationFailed?.Invoke(this, exception);
            return;
        }

        if (recognized && decoded is not null)
        {
            EventReceived?.Invoke(this, new OpcUaRegistryEventEventArgs(decoded));
        }
    }

    private void RequireNotificationIdentity()
    {
        if (remoteSubscriptionOwner is not { } owner || owner != CaptureSessionOwner(session) ||
            !subscription.Created || subscription.Id != remoteSubscriptionId)
        {
            throw new FederationException(FederationErrorCode.Unavailable,
                "The OPC UA Session or Subscription changed after event discovery.");
        }
    }

    private static EventFilter CreateEventFilter(ushort eventNamespace)
    {
        var selectClauses = OpcUaRegistryEventDecoder.EventFields.Select(name => new SimpleAttributeOperand(
            ObjectTypeIds.BaseEventType,
            new QualifiedName(name, name is "EventId" or "EventType" or "SourceNode" or "SourceName" or "Time"
                ? (ushort)0
                : eventNamespace))).ToArray();
        return new EventFilter
        {
            SelectClauses = new ArrayOf<SimpleAttributeOperand>(selectClauses),
            WhereClause = new ContentFilter(),
        };
    }

    private static async ValueTask<Variant> ReadValueAsync(ISessionClient session, NodeId expectedSession,
        NodeId node, uint attributeId, CancellationToken cancellationToken)
    {
        RequireSession(session, expectedSession);
        var response = await OpcUaSessionAdapter.InvokeAsync(() => session.ReadAsync(
            new RequestHeader(), 0, TimestampsToReturn.Neither,
            [new ReadValueId { NodeId = node, AttributeId = attributeId }], cancellationToken))
            .ConfigureAwait(false);
        var value = OpcUaSessionAdapter.Single(response.Results, static result => result.StatusCode,
            response.DiagnosticInfos, response.ResponseHeader).WrappedValue;
        RequireSession(session, expectedSession);
        return value;
    }

    private static async ValueTask<bool> SupportsEventSubscriptionsAsync(ISessionClient session,
        NodeId expectedSession, NodeId notifier, CancellationToken cancellationToken)
    {
        var notifierValue = await ReadValueAsync(session, expectedSession, notifier,
            Attributes.EventNotifier, cancellationToken).ConfigureAwait(false);
        if (notifierValue.AsBoxedObject() is not byte eventNotifier)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The notifier's EventNotifier Attribute is not a Byte.");
        }
        return (eventNotifier & SubscribeToEventsMask) != 0;
    }

    private static async ValueTask<IReadOnlyList<ReferenceDescription>> BrowseAllAsync(ISessionClient session,
        NodeId node, BrowseDirection direction, NodeId referenceType, NodeId expectedSession,
        DiscoveryBudget budget, CancellationToken cancellationToken)
    {
        var references = new List<ReferenceDescription>();
        budget.ChargePage();
        var outstanding = new List<byte[]>();
        try
        {
            RequireSession(session, expectedSession);
            var response = await OpcUaSessionAdapter.InvokeAsync(() => session.BrowseAsync(
                new RequestHeader(), new ViewDescription(), MaxReferencesPerBrowse,
                [new BrowseDescription
                {
                    NodeId = node,
                    BrowseDirection = direction,
                    ReferenceTypeId = referenceType,
                    IncludeSubtypes = true,
                    NodeClassMask = (uint)NodeClass.ObjectType | (uint)NodeClass.Object,
                    ResultMask = (uint)BrowseResultMask.All,
                }], cancellationToken)).ConfigureAwait(false);
            TrackContinuation(response.Results, outstanding);
            var result = OpcUaSessionAdapter.Single(response.Results, static result => result.StatusCode,
                response.DiagnosticInfos, response.ResponseHeader);
            RequireSession(session, expectedSession);
            var continuation = result.ContinuationPoint.ToArray();
            budget.ChargeReferences(result.References.Count);
            references.AddRange(result.References.ToArray() ?? []);
            while (continuation.Length > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequireSession(session, expectedSession);
                budget.ChargePage();
                var next = await OpcUaSessionAdapter.InvokeAsync(() => session.BrowseNextAsync(
                    new RequestHeader(), false, [new ByteString(continuation)], cancellationToken)).ConfigureAwait(false);
                TrackContinuation(next.Results, outstanding);
                result = OpcUaSessionAdapter.Single(next.Results, static result => result.StatusCode,
                    next.DiagnosticInfos, next.ResponseHeader);
                RequireSession(session, expectedSession);
                continuation = result.ContinuationPoint.ToArray();
                outstanding.Clear();
                TrackContinuation(next.Results, outstanding);
                budget.ChargeReferences(result.References.Count);
                references.AddRange(result.References.ToArray() ?? []);
            }
        }
        catch (Exception failure) when (outstanding.Count > 0)
        {
            if (session.SessionId != expectedSession)
            {
                failure.Data["OpcUa.ContinuationReleaseFailure"] =
                    new FederationException(FederationErrorCode.Unavailable,
                        "The OPC UA Session changed; its Browse continuation cannot be released on the replacement Session.");
                throw;
            }
            foreach (var continuation in outstanding)
            {
                try
                {
                    RequireSession(session, expectedSession);
                    var release = await OpcUaSessionAdapter.InvokeAsync(() => session.BrowseNextAsync(
                        new RequestHeader(), true, [new ByteString(continuation)], CancellationToken.None))
                        .ConfigureAwait(false);
                    RequireSession(session, expectedSession);
                    _ = OpcUaSessionAdapter.Single(release.Results, static result => result.StatusCode,
                        release.DiagnosticInfos, release.ResponseHeader);
                }
                catch (Exception releaseFailure)
                {
                    failure.Data["OpcUa.ContinuationReleaseFailure"] =
                        failure.Data["OpcUa.ContinuationReleaseFailure"] is Exception previousFailure
                            ? new AggregateException("Multiple OPC UA continuation releases failed.",
                                previousFailure, releaseFailure)
                            : releaseFailure;
                }
            }
            throw;
        }
        return references;
    }

    private static void RequireSession(ISessionClient session, NodeId expectedSession)
    {
        if (session.SessionId != expectedSession)
        {
            throw new FederationException(FederationErrorCode.Unavailable,
                "The OPC UA Session changed during event-type discovery.");
        }
    }

    private static void TrackContinuation(ArrayOf<BrowseResult> results, List<byte[]> outstanding)
    {
        foreach (var result in results)
        {
            var continuation = result.ContinuationPoint.ToArray();
            if (continuation.Length > 0 &&
                !outstanding.Any(previous => previous.AsSpan().SequenceEqual(continuation)))
            {
                outstanding.Add(continuation);
            }
        }
    }

    private static NodeId ToLocalNodeId(NamespaceTable namespaceUris, ExpandedNodeId expandedNodeId)
    {
        var node = ExpandedNodeId.ToNodeId(expandedNodeId, namespaceUris, updateNamespaceTable: false);
        return node is { IsNull: false } && node.NamespaceIndex < namespaceUris.Count &&
            expandedNodeId.ServerIndex == 0
            ? node
            : throw new FederationException(FederationErrorCode.InvalidPackage,
                "The event declaration refers to a NodeId outside the connected Server AddressSpace.");
    }
}
