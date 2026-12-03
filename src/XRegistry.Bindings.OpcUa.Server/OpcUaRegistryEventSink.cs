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
public sealed record OpcUaRegistryEventRouteRequest(
    string Type,
    string Id,
    string SourceUrl,
    string Subject,
    DateTimeOffset Time,
    uint? Epoch,
    uint? MetaEpoch,
    IReadOnlyList<string>? Changed,
    RegistryDeprecationTransition? DeprecationTransition);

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
/// before reporting, keeps Core event IDs stable across redelivery, and omits CorrelationId because the base
/// operation response does not return it.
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
        var typeSubjects = new HashSet<(string Type, string Subject)>();
        var lifecycleSubjects = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset? legacyInteractionTime = null;
        string? payloadTime = null;
        var index = 0;
        foreach (var element in root.EnumerateArray())
        {
            var parsed = ParseEvent(element, batch.CorrelationId, batch.DeprecationTransitions);
            if (!ids.Add(parsed.Request.Id))
            {
                throw InvalidBatch($"The event batch contains duplicate id '{parsed.Request.Id}'.");
            }
            if (parsed.UsesLegacyContextTime)
            {
                if (legacyInteractionTime is { } time && parsed.Request.Time != time)
                {
                    throw InvalidBatch("Legacy events from one interaction must have the same UTC time.");
                }
                legacyInteractionTime ??= parsed.Request.Time;
            }
            if (parsed.PayloadTime is { } eventPayloadTime)
            {
                if (payloadTime is not null && ScalarValues.CompareTimestamps(eventPayloadTime, payloadTime) != 0)
                {
                    throw InvalidBatch("Events from one interaction disagree on the payload time.");
                }
                payloadTime ??= eventPayloadTime;
            }

            var subject = CanonicalSubject(parsed.Path);
            if (!typeSubjects.Add((parsed.Request.Type, subject)))
            {
                throw InvalidBatch("An interaction cannot contain duplicate event types for one subject.");
            }
            if (parsed.Type.Action is "created" or "updated" or "deleted" &&
                !lifecycleSubjects.Add(subject))
            {
                throw InvalidBatch("An interaction cannot contain multiple lifecycle events for one subject.");
            }
            events.Add(parsed with { OriginalIndex = index++ });
        }

        if (events.Count(static item => item.Request.DeprecationTransition.HasValue) !=
            batch.DeprecationTransitions.Count)
        {
            throw InvalidBatch("The event batch has deprecation transitions without matching events.");
        }
        if (events.Any(static item => item.Type.Action == "deleted"))
        {
            events = events.OrderByDescending(static item => item.DependencyDepth)
                .ThenBy(static item => item.OriginalIndex).ToList();
        }
        return events;
    }

    private static string CanonicalSubject(RegistryPath path) => path.Kind switch
    {
        RegistryPathKind.Group => RegistryPath.ForGroup(path.GroupType!, path.GroupId!).ToXid(),
        RegistryPathKind.Resource => RegistryPath.ForResource(
            path.GroupType!, path.GroupId!, path.ResourceType!, path.ResourceId!).ToXid(),
        RegistryPathKind.Version => RegistryPath.ForVersion(
            path.GroupType!, path.GroupId!, path.ResourceType!, path.ResourceId!, path.VersionId!).ToXid(),
        RegistryPathKind.Registry => "/",
        RegistryPathKind.Model => "/model",
        RegistryPathKind.ModelSource => "/modelsource",
        RegistryPathKind.Capabilities => "/capabilities",
        _ => throw InvalidBatch("The event subject does not have a canonical identity.")
    };

    private ParsedEvent ParseEvent(JsonElement element, string correlationId,
        IReadOnlyDictionary<string, RegistryDeprecationTransition> deprecationTransitions)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw InvalidBatch("Each event must be a JSON object.");
        }
        if (RequiredString(element, "specversion") != "1.0")
        {
            throw InvalidBatch("The OPC UA event sink requires CloudEvents 1.0.");
        }
        _ = RegistryChangeEvent.ReadStructuredDataContentType(element);

        var typeName = RequiredString(element, "type");
        var type = ParseType(typeName);
        var id = RequiredString(element, "id");
        if (id.Length == 0)
        {
            throw InvalidBatch("An event id must not be empty.");
        }
        var nativeEventId = DecodeEventId(id);

        var sourceUrl = RequiredString(element, "source");
        if (!IsValidSourceUrl(sourceUrl) ||
            !string.Equals(sourceUrl, _eventSourceUrl, StringComparison.Ordinal))
        {
            throw InvalidBatch("The event source must exactly match the configured absolute EventSourceUrl.");
        }

        var subject = RequiredString(element, "subject");
        var path = ParseSubject(type, subject);
        string? normalizedContextTime = null;
        if (RegistryChangeEvent.HasCloudEventAttribute(element, "time") &&
            !ScalarValues.TryTimestamp(RequiredString(element, "time"), out normalizedContextTime))
        {
            throw InvalidBatch("The CloudEvent context time is not a valid timestamp.");
        }

        var hasTransaction = RegistryChangeEvent.HasCloudEventAttribute(element, "xregtxid");
        var hasLegacyCorrelation = RegistryChangeEvent.HasCloudEventAttribute(element, "xregcorrelationid");
        if (hasTransaction && RequiredString(element, "xregtxid") != correlationId ||
            hasLegacyCorrelation && RequiredString(element, "xregcorrelationid") != correlationId)
        {
            throw InvalidBatch("Every event correlation identifier must match its committed batch.");
        }

        uint? epoch = null;
        uint? metaEpoch = null;
        string[]? changed = null;
        string? payloadTime = null;
        var hasStructuredIdentity = false;
        if (element.TryGetProperty("data", out var data))
        {
            if (data.ValueKind != JsonValueKind.Object)
            {
                throw InvalidBatch("Event data must be a JSON object.");
            }
            hasStructuredIdentity = hasTransaction || !hasLegacyCorrelation ||
                data.TryGetProperty("action", out _) || data.TryGetProperty("registry", out _) ||
                data.TryGetProperty("xid", out _);
            if (hasStructuredIdentity)
            {
                CheckIdentity("action", typeName);
                CheckIdentity("registry", sourceUrl);
                CheckIdentity("xid", subject);
            }

            if (data.TryGetProperty("txid", out _) != hasTransaction ||
                hasTransaction && RequiredString(data, "txid") != correlationId)
            {
                throw InvalidBatch("Event data field 'txid' disagrees with the committed event context.");
            }

            if (data.TryGetProperty("time", out _) &&
                !ScalarValues.TryTimestamp(RequiredString(data, "time"), out payloadTime))
            {
                throw InvalidBatch("Event data field 'time' is not a valid xRegistry timestamp.");
            }

            epoch = OptionalUInt32(data, "epoch");
            metaEpoch = OptionalUInt32(data, "meta.epoch");
            changed = ReadChangedNames(data, type.Entity == "resource");
        }
        else if (hasTransaction || !hasLegacyCorrelation)
        {
            throw InvalidBatch("A structured xRegistry event requires its payload.");
        }

        if (!DateTimeOffset.TryParse(normalizedContextTime ?? payloadTime, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var time))
        {
            throw InvalidBatch("A context or payload timestamp representable as an OPC UA UTC time is required.");
        }
        ValidateOptionalFields(type, epoch, metaEpoch, changed);
        var hasTransition = deprecationTransitions.TryGetValue(id, out var transition);
        if ((type.Action == "deprecated") != hasTransition)
        {
            throw InvalidBatch("Deprecation events require a matching commit-time transition.");
        }
        return new(new(typeName, id, _eventSourceUrl, subject, time, epoch, metaEpoch,
            changed is null ? null : Array.AsReadOnly(changed), hasTransition ? transition : null),
            type, path, DependencyDepth(path), 0, nativeEventId, payloadTime, !hasStructuredIdentity);

        void CheckIdentity(string name, string expected)
        {
            if (RequiredString(data, name) != expected)
            {
                throw InvalidBatch($"Event data field '{name}' disagrees with the committed event context.");
            }
        }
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

    private static void ValidateOptionalFields(EventType type, uint? epoch, uint? metaEpoch, string[]? changed)
    {
        var hasEpoch = (type.Entity is "registry" or "group" or "resource" or "version") &&
            (type.Action is "created" or "updated");
        var hasMetaEpoch = type.Entity == "resource" && (type.Action is "created" or "updated");
        if (epoch.HasValue != hasEpoch || metaEpoch.HasValue != hasMetaEpoch)
        {
            throw InvalidBatch("The event has missing or forbidden Epoch fields.");
        }
        if (changed is not null &&
            (type.Action != "updated" || type.Entity is "model" or "modelsource"))
        {
            throw InvalidBatch("Changed is only defined on eligible updated events.");
        }
    }

    private static RegistryPath ParseSubject(EventType type, string subject)
    {
        RegistryPath path;
        try
        {
            path = RegistryPath.Parse(subject);
        }
        catch (RegistryException exception)
        {
            throw InvalidBatch("The event subject is not a valid xRegistry xid.", exception);
        }

        var expected = type.Entity switch
        {
            "registry" => RegistryPathKind.Registry,
            "model" => RegistryPathKind.Model,
            "modelsource" => RegistryPathKind.ModelSource,
            "capabilities" => RegistryPathKind.Capabilities,
            "group" => RegistryPathKind.Group,
            "resource" => RegistryPathKind.Resource,
            "version" => RegistryPathKind.Version,
            _ => throw InvalidBatch("The event type has no xRegistry subject kind.")
        };
        if (path.Kind != expected || path.IsDetails)
        {
            throw InvalidBatch("The event subject does not match its canonical type.");
        }
        return path;
    }

    private static EventType ParseType(string type)
    {
        const string prefix = "io.xregistry.";
        if (!type.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw InvalidBatch("The event type is not a canonical xRegistry event type.");
        }
        var parts = type[prefix.Length..].Split('.');
        if (parts.Length != 2)
        {
            throw InvalidBatch("The event type is not a canonical xRegistry event type.");
        }
        var valid = (parts[0], parts[1]) switch
        {
            ("registry", "created" or "updated" or "deleted") => true,
            ("model", "updated") => true,
            ("modelsource", "updated") => true,
            ("capabilities", "updated") => true,
            ("group", "created" or "updated" or "deprecated" or "deleted") => true,
            ("resource", "created" or "updated" or "deprecated" or "deleted") => true,
            ("version", "created" or "updated" or "deleted") => true,
            _ => false
        };
        return valid ? new(parts[0], parts[1]) :
            throw InvalidBatch("The event type is not a canonical xRegistry event type.");
    }

    private static string RequiredString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { } text)
        {
            throw InvalidBatch($"The event field '{name}' must be a string.");
        }
        return text;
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

    private static string[]? ReadChangedNames(JsonElement data, bool resource)
    {
        const string name = "changed";
        if (!data.TryGetProperty(name, out var value))
        {
            return null;
        }
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw InvalidBatch($"Event data field '{name}' must be a string array.");
        }
        var result = new List<string>();
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } text ||
                !RegistryInteractionEvents.IsChangedAttributeName(text, resource) || !distinct.Add(text))
            {
                throw InvalidBatch($"Event data field '{name}' contains an invalid or duplicate name.");
            }
            result.Add(text);
        }
        return result.ToArray();
    }

    private static int DependencyDepth(RegistryPath path) => path.Kind switch
    {
        RegistryPathKind.Version => 3,
        RegistryPathKind.Resource => 2,
        RegistryPathKind.Group => 1,
        _ => 0
    };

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

    private static bool IsValidSourceUrl(string sourceUrl) =>
        Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri) &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        uri.IsWellFormedOriginalString();

    private static void ReportEvent(ISystemContext context, NodeState notifier, BaseEventState eventState) =>
        notifier.ReportEvent(context, eventState);

    private static InvalidDataException InvalidBatch(string message, Exception? inner = null) =>
        new(message, inner);

    private sealed record EventType(string Entity, string Action);

    private sealed record ParsedEvent(
        OpcUaRegistryEventRouteRequest Request,
        EventType Type,
        RegistryPath Path,
        int DependencyDepth,
        int OriginalIndex,
        byte[] NativeEventId,
        string? PayloadTime,
        bool UsesLegacyContextTime);
}
