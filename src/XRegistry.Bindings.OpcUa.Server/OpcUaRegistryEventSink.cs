// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Opc.Ua;
using Opc.Ua.Server;
using XRegistry;
using XRegistry.Server;

namespace XRegistry.Bindings.OpcUa.Server;

/// <summary>Address-space data resolved for one committed xRegistry event.</summary>
/// <param name="Type">The canonical xRegistry CloudEvent type.</param>
/// <param name="Id">The stable xRegistry CloudEvent identifier, encoded as standard Base64.</param>
/// <param name="SourceUrl">The configured absolute xRegistry event source URL.</param>
/// <param name="Subject">The xRegistry subject identifier.</param>
/// <param name="Time">The shared UTC time of the interaction.</param>
/// <param name="Epoch">The final entity epoch, when defined for this event.</param>
/// <param name="MetaEpoch">The final Resource Meta epoch, when defined for this event.</param>
/// <param name="Changed">The source changed-name set, when present.</param>
/// <param name="DeprecationTransition">The commit-time deprecation change, when applicable.</param>
/// <param name="TxId">The interaction's transaction ID, when supplied.</param>
public sealed record OpcUaRegistryEventRouteRequest(
    string Type,
    string Id,
    string SourceUrl,
    string Subject,
    DateTimeOffset Time,
    uint? Epoch,
    uint? MetaEpoch,
    IReadOnlyList<string>? Changed,
    RegistryDeprecationTransition? DeprecationTransition,
    string? TxId)
{
    /// <summary>For a deletion, the nearest surviving ancestor's canonical XID, or null for the Server Object.</summary>
    /// <remarks>Only applies to deleted events. The source identity still names the removed Object.</remarks>
    public string? DeletionNotifierXid { get; internal init; }
}

/// <summary>Native event type, source identity and surviving notifier for one xRegistry event.</summary>
/// <param name="EventType">The concrete companion-model EventType NodeId.</param>
/// <param name="SourceNode">The materialized source NodeId, including retained pre-delete identity.</param>
/// <param name="SourceName">The materialized source name.</param>
/// <param name="Notifier">The event notifier that survives the committed interaction.</param>
/// <param name="DisclosedChanged">The complete changed-name set when safe for every subscriber, or null to omit.</param>
public sealed record OpcUaRegistryEventRoute(
    NodeId EventType,
    NodeId SourceNode,
    string SourceName,
    NodeState Notifier,
    IReadOnlyList<string>? DisclosedChanged = null);

/// <summary>Resolves native OPC UA event identity and routing for committed xRegistry events.</summary>
public interface IOpcUaRegistryEventRouteResolver
{
    /// <summary>
    /// Resolves a concrete EventType, pre-delete source identity where needed, a surviving notifier and safe
    /// Changed names. For a `.deleted` event use the batch's <see cref="OpcUaRegistryEventRouteRequest.DeletionNotifierXid"/>
    /// to select the notifier, not the pre-delete parent. For a `.deprecated` event, select the native deprecated or undeprecated EventType from
    /// the captured transition, not from the entity's state at delivery.
    /// </summary>
    ValueTask<OpcUaRegistryEventRoute> ResolveAsync(
        OpcUaRegistryEventRouteRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Reports committed Core event batches as native OPC UA event notifications.</summary>
/// <remarks>
/// The route resolver owns AddressSpace identity and notifier topology. The sink validates each complete batch
/// before reporting, keeps Core event IDs stable across redelivery and maps the Core transaction ID to TxId.
/// </remarks>
public sealed class OpcUaRegistryEventSink : IRegistryEventSink
{
    private const string CompanionNamespaceUri = "http://opcfoundation.org/UA/xRegistry/";
    private readonly ISystemContext _context;
    private readonly string _eventSourceUrl;
    private readonly IOpcUaRegistryEventRouteResolver _routeResolver;
    private readonly Action<ISystemContext, NodeState, BaseEventState> _report;
    private BaseObjectState? AttachedRegistry { get; init; }

    /// <summary>Installs the read-only EventSourceUrl Property and creates the sink for the same Registry.</summary>
    /// <remarks>Call during AddressSpace construction, before registering the Registry subtree and
    /// root notifier with the NodeManager. Supply the client-facing Registry root, not a UA endpoint.
    /// The caller allocates a unique Property NodeId in a server-owned namespace.</remarks>
    public static OpcUaRegistryEventSink Attach(ISystemContext context, BaseObjectState registry,
        NodeId propertyId, Uri eventSourceUrl, IOpcUaRegistryEventRouteResolver routeResolver)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var sink = new OpcUaRegistryEventSink(context, eventSourceUrl, routeResolver) { AttachedRegistry = registry };
        var namespaces = context.NamespaceUris ??
            throw new ArgumentException("The server NamespaceArray is required.", nameof(context));
        if (registry.NodeId.IsNull || propertyId.IsNull || propertyId == registry.NodeId ||
            propertyId.NamespaceIndex == 0 || string.IsNullOrEmpty(namespaces.GetString(propertyId.NamespaceIndex)))
        {
            throw new ArgumentException("A distinct server-owned EventSourceUrl NodeId is required.", nameof(propertyId));
        }
        var index = namespaces.GetIndex(CompanionNamespaceUri);
        if (index is <= 0 or > ushort.MaxValue)
        {
            throw new ArgumentException("Register the xRegistry companion namespace first.", nameof(context));
        }
        var name = new QualifiedName("EventSourceUrl", (ushort)index);
        var children = new List<BaseInstanceState>();
        registry.GetChildren(context, children);
        if (children.Any(child => child.NodeId == propertyId || child.BrowseName == name))
        {
            throw new ArgumentException("The Registry already has this Property identity.", nameof(registry));
        }
        var property = PropertyState<string>.With<VariantBuilder>(registry, sink._eventSourceUrl);
        property.NodeId = propertyId;
        property.BrowseName = name;
        property.DisplayName = new LocalizedText(name.Name);
        property.ReferenceTypeId = ReferenceTypeIds.HasProperty;
        property.TypeDefinitionId = VariableTypeIds.PropertyType;
        property.DataType = DataTypeIds.String;
        property.ValueRank = ValueRanks.Scalar;
        property.AccessLevel = AccessLevels.CurrentRead;
        property.UserAccessLevel = AccessLevels.CurrentRead;
        registry.AddChild(property);
        registry.EventNotifier |= EventNotifiers.SubscribeToEvents;
        registry.AddReferenceIfMissing(ReferenceTypeIds.HasNotifier, true, ObjectIds.Server);
        return sink;
    }

    /// <summary>Adds a direct HasNotifier edge and enables event monitoring on both Objects.</summary>
    /// <remarks>Call under the NodeManager lock for Registry to Group, Group to logical Resource and
    /// logical Resource to exact Version. Collection folders do not replace these edges.</remarks>
    public static void LinkNotifier(ISystemContext context, BaseObjectState parent, BaseObjectState child)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(child);
        if (parent.NodeId.IsNull || child.NodeId.IsNull)
        {
            throw new ArgumentException("Both event notifiers require assigned NodeIds.");
        }
        var ancestors = new Stack<NodeState>();
        var visited = new HashSet<NodeId>();
        ancestors.Push(parent);
        while (ancestors.TryPop(out var current))
        {
            if (current.NodeId == child.NodeId)
            {
                throw new ArgumentException("A HasNotifier edge cannot introduce a cycle.", nameof(child));
            }
            if (!visited.Add(current.NodeId)) { continue; }
            var links = new List<NodeState.Notifier>();
            current.GetNotifiers(context, links, ReferenceTypeIds.HasNotifier, true);
            foreach (var link in links)
            {
                if (link.Node is { } ancestor) { ancestors.Push(ancestor); }
            }
        }
        parent.EventNotifier |= EventNotifiers.SubscribeToEvents;
        child.EventNotifier |= EventNotifiers.SubscribeToEvents;
        parent.AddNotifier(context, ReferenceTypeIds.HasNotifier, false, child);
        child.AddNotifier(context, ReferenceTypeIds.HasNotifier, true, parent);
    }

    /// <summary>Creates a sink for the exact RegistryType EventSourceUrl and its AddressSpace route resolver.</summary>
    public OpcUaRegistryEventSink(
        ISystemContext context,
        Uri eventSourceUrl,
        IOpcUaRegistryEventRouteResolver routeResolver)
        : this(context, eventSourceUrl, routeResolver, ReportEvent)
    {
    }

    internal OpcUaRegistryEventSink(
        ISystemContext context,
        Uri eventSourceUrl,
        IOpcUaRegistryEventRouteResolver routeResolver,
        Action<ISystemContext, NodeState, BaseEventState> report)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        ArgumentNullException.ThrowIfNull(eventSourceUrl);
        _routeResolver = routeResolver ?? throw new ArgumentNullException(nameof(routeResolver));
        _report = report ?? throw new ArgumentNullException(nameof(report));
        _eventSourceUrl = GetEventSourceUrl(eventSourceUrl);
    }

    /// <inheritdoc />
    public ValueTask PublishAsync(RegistryEventBatch batch, CancellationToken cancellationToken = default) =>
        PublishCoreAsync(batch, null, _report, cancellationToken);

    /// <summary>Queues events for one monitored item without broadcasting them. The host checks
    /// notifier reachability and event access, then authorizes each Changed name, including removed
    /// names. Denying one name omits the entire field, not the notification.</summary>
    /// <remarks>Use instead of broadcast for subscriber-specific disclosure. The host must coordinate
    /// item lifetime and transfers during delivery. The SDK still evaluates the item's filter.</remarks>
    public ValueTask PublishToAsync(RegistryEventBatch batch, IEventMonitoredItem item,
        Func<IUserIdentity, OpcUaRegistryEventRouteRequest, NodeState, bool> canDeliver,
        Func<IUserIdentity, OpcUaRegistryEventRouteRequest, string, bool> canDisclose,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(canDeliver);
        ArgumentNullException.ThrowIfNull(canDisclose);
        cancellationToken.ThrowIfCancellationRequested();
        var session = item.Session ?? throw new InvalidOperationException("The monitored item has no active Session.");
        var identity = item.EffectiveIdentity ?? throw new InvalidOperationException("The monitored item has no effective identity.");
        return PublishCoreAsync(batch, Select, Queue, cancellationToken);

        OpcUaRegistryEventRoute? Select(OpcUaRegistryEventRouteRequest request, OpcUaRegistryEventRoute route)
        {
            if (!canDeliver(identity, request, route.Notifier)) { return null; }
            return route.DisclosedChanged is { } names && !names.All(name => canDisclose(identity, request, name))
                ? route with { DisclosedChanged = null } : route;
        }

        void Queue(ISystemContext context, NodeState notifier, BaseEventState notification)
        {
            if (!ReferenceEquals(item.Session, session) || !ReferenceEquals(item.EffectiveIdentity, identity))
            {
                throw new InvalidOperationException("The monitored item's Session or effective identity changed during delivery.");
            }
            item.QueueEvent(notification);
        }
    }

    private async ValueTask PublishCoreAsync(RegistryEventBatch batch,
        Func<OpcUaRegistryEventRouteRequest, OpcUaRegistryEventRoute, OpcUaRegistryEventRoute?>? select,
        Action<ISystemContext, NodeState, BaseEventState> report,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(batch.CorrelationId))
        {
            throw InvalidBatch("The event batch has no correlation identifier.");
        }

        var parsedEvents = ParseBatch(batch);
        var resolved = new List<OpcUaRegistryEventRoute>(parsedEvents.Count);
        var createdResources = new Dictionary<string, OpcUaRegistryEventRoute>(StringComparer.Ordinal);
        foreach (var parsed in parsedEvents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var route = await _routeResolver.ResolveAsync(parsed.Request, cancellationToken).ConfigureAwait(false);
            if (route is { DisclosedChanged: { } disclosedChanged })
            {
                route = route with { DisclosedChanged = disclosedChanged.ToArray() };
            }
            ValidateRoute(parsed, route);
            if (parsed is { Entity: RegistryEventEntity.Resource, Action: RegistryEventAction.Created })
            {
                createdResources.Add(parsed.CanonicalSubject, route);
            }
            resolved.Add(route);
        }

        if (createdResources.Count != 0)
        {
            for (var index = 0; index < parsedEvents.Count; index++)
            {
                var item = parsedEvents[index];
                if (item is not { Entity: RegistryEventEntity.Version, Action: RegistryEventAction.Created }) { continue; }
                var path = RegistryPath.Parse(item.CanonicalSubject);
                var owner = RegistryPath.ForResource(path.GroupType!, path.GroupId!, path.ResourceType!, path.ResourceId!).ToXid();
                var version = resolved[index];
                if (createdResources.TryGetValue(owner, out var resource) &&
                    (resource.SourceNode == version.SourceNode || resource.SourceName == version.SourceName))
                {
                    throw InvalidBatch("A created Resource and its first Version require distinct SourceNode and SourceName values.");
                }
            }
        }

        var pending = new List<(NodeState Notifier, BaseEventState Event)>(resolved.Count);
        for (var index = 0; index < resolved.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parsed = parsedEvents[index];
            var route = select is null ? resolved[index] : select(parsed.Request, resolved[index]);
            if (route is null) { continue; }
            pending.Add((route.Notifier, CreateEvent(parsed.Request, route, parsed.NativeEventId)));
        }
        foreach (var item in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            report(_context, item.Notifier, item.Event);
        }
    }

    private List<ParsedEvent> ParseBatch(RegistryEventBatch batch)
    {
        var root = batch.Events.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
        {
            throw InvalidBatch("A committed event batch must contain at least one event.");
        }

        var events = new List<ParsedEvent>(root.GetArrayLength());
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var actions = new Dictionary<(string Subject, bool Deprecation), RegistryEventAction>();
        var transient = new HashSet<string>(StringComparer.Ordinal);
        string? payloadTime = null;
        var omittedUpdates = 0;
        foreach (var element in root.EnumerateArray())
        {
            var entry = RegistryChangeEvent.ReadStructuredEvent(element, batch.CorrelationId);
            if (!string.Equals(entry.Source, _eventSourceUrl, StringComparison.Ordinal))
            {
                throw InvalidBatch("The event source must exactly match the configured absolute EventSourceUrl.");
            }
            if (!ids.Add(entry.Id))
            {
                throw InvalidBatch($"The event batch contains duplicate id '{entry.Id}'.");
            }
            var deprecation = entry.Action == RegistryEventAction.Deprecated;
            var key = (entry.CanonicalSubject, deprecation);
            if (!actions.TryAdd(key, entry.Action))
            {
                // Core reports the created/pruned pair. UA reports only final outcomes for surviving subjects.
                if (entry.Entity != RegistryEventEntity.Version || entry.Action != RegistryEventAction.Deleted ||
                    actions[key] != RegistryEventAction.Created || !transient.Add(entry.CanonicalSubject))
                {
                    throw InvalidBatch("An interaction contains conflicting event types for one subject.");
                }
            }
            if (entry.InteractionTime is { } eventPayloadTime)
            {
                if (payloadTime is not null && ScalarValues.CompareTimestamps(eventPayloadTime, payloadTime) != 0)
                {
                    throw InvalidBatch("Events from one interaction disagree on the payload time.");
                }
                payloadTime ??= eventPayloadTime;
            }
            if (!DateTimeOffset.TryParse(entry.InteractionTime ?? entry.Time, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal, out var time))
            {
                throw InvalidBatch("A context or payload timestamp representable as an OPC UA UTC time is required.");
            }
            if (batch.DeprecationTransitions.TryGetValue(entry.Id, out var transition) != deprecation)
            {
                throw InvalidBatch("Deprecation events require a matching commit-time transition.");
            }
            var unavailable = batch.UnavailableDefaultEpochs.Contains(entry.Id);
            if (unavailable)
            {
                if (entry.Entity != RegistryEventEntity.Resource || entry.Action != RegistryEventAction.Updated)
                {
                    throw InvalidBatch("Only a Resource update can lack a default Version epoch.");
                }
                omittedUpdates++;
            }
            var request = new OpcUaRegistryEventRouteRequest(entry.Type, entry.Id, _eventSourceUrl, entry.Subject,
                time, OptionalUInt32(entry.Payload, "epoch"), OptionalUInt32(entry.Payload, "meta.epoch"),
                entry.Changed, deprecation ? transition : null, entry.Transaction);
            events.Add(new(request, entry.Entity, entry.Action, entry.CanonicalSubject, DecodeEventId(entry.Id), unavailable));
        }

        if (omittedUpdates != batch.UnavailableDefaultEpochs.Count ||
            events.Count(static item => item.Request.DeprecationTransition.HasValue) != batch.DeprecationTransitions.Count)
        {
            throw InvalidBatch("The event batch has native event context without matching events.");
        }
        if (events.Any(item => item.Request.Time != events[0].Request.Time))
        {
            throw InvalidBatch("Native events from one interaction must have the same UTC time.");
        }
        events.RemoveAll(item => item.Unavailable || transient.Contains(item.CanonicalSubject));
        if (events.Any(static item => item.Action == RegistryEventAction.Deleted))
        {
            var deleted = events.Where(static item => item.Action == RegistryEventAction.Deleted)
                .Select(static item => item.CanonicalSubject).ToHashSet(StringComparer.Ordinal);
            for (var index = 0; index < events.Count; index++)
            {
                var item = events[index];
                if (item.Action != RegistryEventAction.Deleted) { continue; }
                var survivor = SurvivingNotifier(RegistryPath.Parse(item.CanonicalSubject), deleted);
                events[index] = item with { Request = item.Request with { DeletionNotifierXid = survivor } };
            }
            events = events.OrderByDescending(static item => item.Entity switch
            {
                RegistryEventEntity.Version => 3,
                RegistryEventEntity.Resource => 2,
                RegistryEventEntity.Group => 1,
                _ => 0
            }).ToList();
        }
        return events;
    }

    private static string? SurvivingNotifier(RegistryPath path, HashSet<string> deleted)
    {
        if (deleted.Contains("/")) { return null; }
        if (path.GroupId is null) { return "/"; }
        var group = RegistryPath.ForGroup(path.GroupType!, path.GroupId).ToXid();
        if (deleted.Contains(group)) { return "/"; }
        if (path.ResourceId is null) { return group; }
        var resource = RegistryPath.ForResource(path.GroupType!, path.GroupId, path.ResourceType!, path.ResourceId).ToXid();
        return deleted.Contains(resource) ? group : resource;
    }

    private static byte[] DecodeEventId(string id)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(id);
        }
        catch (FormatException exception)
        {
            throw InvalidBatch("An event id must be canonical standard Base64.", exception);
        }
        if (bytes.Length == 0 || !string.Equals(Convert.ToBase64String(bytes), id, StringComparison.Ordinal))
        {
            throw InvalidBatch("An event id must be nonempty canonical standard Base64.");
        }
        return bytes;
    }

    private static uint? OptionalUInt32(JsonElement data, string name)
    {
        if (!data.TryGetProperty(name, out var value))
        {
            return null;
        }
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetUInt32(out var result))
        {
            throw InvalidBatch($"Event data field '{name}' must be an unsigned 32-bit integer.");
        }
        return result;
    }

    private void ValidateRoute(ParsedEvent parsed, OpcUaRegistryEventRoute route)
    {
        if (route is null || route.EventType.IsNull || route.SourceNode.IsNull ||
            string.IsNullOrEmpty(route.SourceName) || route.Notifier is null)
        {
            throw InvalidBatch("The event route is missing its EventType, source identity or surviving notifier.");
        }
        if (parsed.Action == RegistryEventAction.Deleted && AttachedRegistry is { } registry)
        {
            var valid = parsed.Request.DeletionNotifierXid switch
            {
                null => route.Notifier.NodeId == ObjectIds.Server,
                "/" => ReferenceEquals(route.Notifier, registry),
                _ => route.Notifier.NodeId != ObjectIds.Server && route.Notifier.NodeId != registry.NodeId &&
                    route.Notifier.NodeId != route.SourceNode
            };
            if (!valid) { throw InvalidBatch("The deletion route does not identify the surviving notifier."); }
        }

        var allowedChanged = parsed.Request.Changed;
        if (route.DisclosedChanged is null)
        {
            return;
        }
        if (allowedChanged is null || route.DisclosedChanged.Count != allowedChanged.Count ||
            !route.DisclosedChanged.ToHashSet(StringComparer.Ordinal).SetEquals(allowedChanged))
        {
            throw InvalidBatch("The route must disclose the complete source changed-name set or omit Changed.");
        }
    }

    private BaseEventState CreateEvent(
        OpcUaRegistryEventRouteRequest request,
        OpcUaRegistryEventRoute route,
        byte[] nativeEventId)
    {
        var eventState = new BaseEventState(null);
        eventState.Initialize(_context, route.Notifier, EventSeverity.Low, new LocalizedText(request.Type));
        eventState.NodeId = new NodeId(Guid.NewGuid(), route.EventType.NamespaceIndex);
        if (eventState.EventId is not { } eventId ||
            eventState.EventType is not { } eventType ||
            eventState.SourceNode is not { } sourceNode ||
            eventState.SourceName is not { } sourceName ||
            eventState.Time is not { } time)
        {
            throw new InvalidOperationException("The OPC UA SDK did not initialize the required BaseEventType fields.");
        }

        eventId.Value = new ByteString(nativeEventId);
        eventType.Value = route.EventType;
        sourceNode.Value = route.SourceNode;
        sourceName.Value = route.SourceName;
        time.Value = new DateTimeUtc(request.Time.UtcDateTime);
        AddProperty(eventState, "SourceUrl", new Variant(request.SourceUrl), DataTypeIds.String);
        AddProperty(eventState, "Subject", new Variant(request.Subject), DataTypeIds.String);
        if (request.TxId is { } txId)
        {
            AddProperty(eventState, "TxId", new Variant(txId), DataTypeIds.String);
        }
        if (request.Epoch is { } epoch)
        {
            AddProperty(eventState, "Epoch", new Variant(epoch), DataTypeIds.UInt32);
        }
        if (request.MetaEpoch is { } metaEpoch)
        {
            AddProperty(eventState, "MetaEpoch", new Variant(metaEpoch), DataTypeIds.UInt32);
        }
        if (route.DisclosedChanged is { } changed)
        {
            AddProperty(eventState, "Changed", new Variant(new ArrayOf<string>(changed.ToArray())),
                DataTypeIds.String, ValueRanks.OneDimension);
        }
        return eventState;
    }

    private static void AddProperty(
        BaseEventState parent,
        string name,
        Variant value,
        NodeId dataType,
        int valueRank = ValueRanks.Scalar)
    {
        var property = new BaseDataVariableState(parent)
        {
            NodeId = new NodeId($"{parent.NodeId.IdentifierAsString}.{name}", parent.NodeId.NamespaceIndex),
            BrowseName = new QualifiedName(name, parent.NodeId.NamespaceIndex),
            DisplayName = new LocalizedText(name),
            ReferenceTypeId = ReferenceTypeIds.HasProperty,
            TypeDefinitionId = VariableTypeIds.PropertyType,
            DataType = dataType,
            ValueRank = valueRank,
            Value = value,
        };
        parent.AddChild(property);
    }

    private static string GetEventSourceUrl(Uri sourceUrl)
    {
        if (!sourceUrl.IsAbsoluteUri || sourceUrl.Host.Length == 0 || sourceUrl.UserInfo.Length != 0 || sourceUrl.Query.Length != 0 ||
            sourceUrl.Fragment.Length != 0 || !sourceUrl.IsWellFormedOriginalString())
        {
            throw new ArgumentException("EventSourceUrl must be an absolute credential-free Registry-root URL.",
                nameof(sourceUrl));
        }
        return sourceUrl.OriginalString;
    }

    private static void ReportEvent(ISystemContext context, NodeState notifier, BaseEventState eventState) =>
        notifier.ReportEvent(context, eventState);

    private static InvalidDataException InvalidBatch(string message, Exception? inner = null) =>
        new(message, inner);

    private sealed record ParsedEvent(
        OpcUaRegistryEventRouteRequest Request,
        RegistryEventEntity Entity,
        RegistryEventAction Action,
        string CanonicalSubject,
        byte[] NativeEventId,
        bool Unavailable);
}
