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
    string? TxId);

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
    /// Changed names. For a `.deprecated` event, select the native deprecated or undeprecated EventType from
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
    private readonly ISystemContext _context;
    private readonly string _eventSourceUrl;
    private readonly IOpcUaRegistryEventRouteResolver _routeResolver;
    private readonly Action<ISystemContext, NodeState, BaseEventState> _report;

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
    public async ValueTask PublishAsync(RegistryEventBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(batch.CorrelationId))
        {
            throw InvalidBatch("The event batch has no correlation identifier.");
        }

        var parsedEvents = ParseBatch(batch);
        var resolved = new List<(OpcUaRegistryEventRoute Route, BaseEventState Event)>(parsedEvents.Count);
        foreach (var parsed in parsedEvents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var route = await _routeResolver.ResolveAsync(parsed.Request, cancellationToken).ConfigureAwait(false);
            if (route is { DisclosedChanged: { } disclosedChanged })
            {
                route = route with { DisclosedChanged = disclosedChanged.ToArray() };
            }
            ValidateRoute(parsed, route);
            resolved.Add((route, CreateEvent(parsed.Request, route, parsed.NativeEventId)));
        }

        foreach (var item in resolved)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _report(_context, item.Route.Notifier, item.Event);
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

    private static void ValidateRoute(ParsedEvent parsed, OpcUaRegistryEventRoute route)
    {
        if (route is null || route.EventType.IsNull || route.SourceNode.IsNull ||
            string.IsNullOrEmpty(route.SourceName) || route.Notifier is null)
        {
            throw InvalidBatch("The event route is missing its EventType, source identity or surviving notifier.");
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
        if (!sourceUrl.IsAbsoluteUri || sourceUrl.UserInfo.Length != 0 || sourceUrl.Query.Length != 0 ||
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
