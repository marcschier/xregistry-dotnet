// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Server;

/// <summary>The committed change to a Group or Resource deprecation object.</summary>
public enum RegistryDeprecationTransition
{
    /// <summary>The deprecation object was set or changed.</summary>
    SetOrChanged,
    /// <summary>The deprecation object was removed.</summary>
    Removed
}

/// <summary>An owned array of committed CloudEvents from one atomic Registry interaction.</summary>
public sealed record RegistryEventBatch
{
    private static readonly IReadOnlyDictionary<string, RegistryDeprecationTransition> s_noTransitions =
        new ReadOnlyDictionary<string, RegistryDeprecationTransition>(
            new Dictionary<string, RegistryDeprecationTransition>(StringComparer.Ordinal));

    /// <summary>Creates a batch with optional commit-time native event context keyed by event ID.</summary>
    public RegistryEventBatch(string correlationId, RegistryJson events,
        IEnumerable<KeyValuePair<string, RegistryDeprecationTransition>>? deprecationTransitions = null,
        IEnumerable<string>? unavailableDefaultEpochs = null)
    {
        ArgumentNullException.ThrowIfNull(correlationId);
        ArgumentNullException.ThrowIfNull(events);
        CorrelationId = correlationId;
        Events = events;
        UnavailableDefaultEpochs = unavailableDefaultEpochs?.ToFrozenSet(StringComparer.Ordinal) ?? FrozenSet<string>.Empty;
        if (deprecationTransitions is null)
        {
            DeprecationTransitions = s_noTransitions;
            return;
        }

        var transitions = new Dictionary<string, RegistryDeprecationTransition>(StringComparer.Ordinal);
        foreach (var (eventId, transition) in deprecationTransitions)
        {
            ArgumentException.ThrowIfNullOrEmpty(eventId);
            if (!Enum.IsDefined(transition) || !transitions.TryAdd(eventId, transition))
            {
                throw new ArgumentException("Deprecation transitions must have unique event IDs and defined values.",
                    nameof(deprecationTransitions));
            }
        }
        DeprecationTransitions = transitions.Count == 0 ? s_noTransitions :
            new ReadOnlyDictionary<string, RegistryDeprecationTransition>(transitions);
    }

    /// <summary>Gets the interaction identifier.</summary>
    public string CorrelationId { get; }
    /// <summary>Gets the structured CloudEvents.</summary>
    public RegistryJson Events { get; }
    /// <summary>Gets the commit-time deprecation transition for each applicable event ID.</summary>
    public IReadOnlyDictionary<string, RegistryDeprecationTransition> DeprecationTransitions { get; }
    /// <summary>Resource update event IDs without a committed default Version epoch, e.g. dangling aliases.</summary>
    public IReadOnlySet<string> UnavailableDefaultEpochs { get; }

    /// <summary>Prepares one committed event as an unsent binary CloudEvents HTTP POST.</summary>
    /// <remarks>The caller owns the request. This does not deliver or acknowledge the batch.</remarks>
    public HttpRequestMessage CreateBinaryHttpRequest(int eventIndex, Uri receiver)
    {
        var events = Events.RootElement;
        if (events.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The committed event batch must contain an array of structured CloudEvents.");
        }
        ArgumentOutOfRangeException.ThrowIfNegative(eventIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(eventIndex, events.GetArrayLength());
        return RegistryChangeEvent.CreateBinaryHttpRequest(receiver, events[eventIndex], CorrelationId);
    }
}

/// <summary>A host-defined event delivery boundary. There is no standardized HTTP watch/SSE endpoint.</summary>
public interface IRegistryEventSink
{
    /// <summary>Delivers a committed batch. Consumers must deduplicate event IDs because acknowledgement can fail.</summary>
    ValueTask PublishAsync(RegistryEventBatch batch, CancellationToken cancellationToken = default);
}

public sealed partial class RegistryEngine
{
    private const string EventsKey = "$events";
    private const string CorrelationsKey = "$correlations";

    /// <summary>Reads at most limit pending atomic batches. This is an authenticated host API, not a core HTTP route.</summary>
    public async ValueTask<IReadOnlyList<RegistryEventBatch>> ReadEventBatchesAsync(RegistryOperationContext context,
        int limit = 100, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, Limits.MaxEntityOperations);
        await AuthorizeAsync(context, RegistryPath.Parse("/"), RegistryAccess.ReadEvents, cancellationToken).ConfigureAwait(false);
        using var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<RegistryEventBatch>();
        long bytes = 0;
        foreach (var record in snapshot.GetChildren(EventsKey).Take(limit))
        {
            cancellationToken.ThrowIfCancellationRequested();
            bytes += record.Metadata.EncodedByteCount;
            if (bytes > Limits.MaxResponseBytes)
            {
                throw ServerErrors.Create("too_large", "/", "The pending event batch response exceeds its byte budget.");
            }

            var metadata = record.Metadata.RootElement;
            result.Add(new(metadata.GetProperty("correlationid").GetString()!,
                RegistryJson.FromElement(metadata.GetProperty("events"), Limits.Json with { MaxBytes = Limits.MaxResponseBytes }),
                ReadDeprecationTransitions(metadata),
                metadata.TryGetProperty("unavailabledefaultepochs", out var ids)
                    ? ids.EnumerateArray().Select(static value => value.GetString()!)
                    : null));
        }

        return result.AsReadOnly();
    }

    private static Dictionary<string, RegistryDeprecationTransition>? ReadDeprecationTransitions(
        JsonElement metadata)
    {
        if (!metadata.TryGetProperty("deprecationtransitions", out var value))
        {
            return null;
        }
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("The event batch deprecation transitions must be an object.");
        }

        var transitions = new Dictionary<string, RegistryDeprecationTransition>(StringComparer.Ordinal);
        foreach (var entry in value.EnumerateObject())
        {
            var transition = entry.Value.ValueKind == JsonValueKind.String ? entry.Value.GetString() switch
            {
                "set" => RegistryDeprecationTransition.SetOrChanged,
                "removed" => RegistryDeprecationTransition.Removed,
                _ => throw new InvalidDataException("The event batch has an invalid deprecation transition.")
            } : throw new InvalidDataException("The event batch has an invalid deprecation transition.");
            if (string.IsNullOrEmpty(entry.Name) || !transitions.TryAdd(entry.Name, transition))
            {
                throw new InvalidDataException("The event batch has an invalid deprecation transition event ID.");
            }
        }
        return transitions;
    }

    /// <summary>Atomically acknowledges one delivered batch without changing any entity Epoch.</summary>
    public async ValueTask AcknowledgeEventBatchAsync(string correlationId, RegistryOperationContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(correlationId);
        if (!Guid.TryParseExact(correlationId, "N", out var parsedId))
        {
            throw new ArgumentException("A correlation ID must be a compact GUID returned by the engine.", nameof(correlationId));
        }

        if (IsReadOnly)
        {
            throw ServerErrors.Create("readonly", "/", "The event outbox is read-only.");
        }

        await AuthorizeAsync(context, RegistryPath.Parse("/"), RegistryAccess.AcknowledgeEvents, cancellationToken).ConfigureAwait(false);
        var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The registry persistence returned no snapshot.");
        Exception? snapshotFailure = null;
        var committed = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = await _persistence.PrepareAsync(snapshot.Generation,
                [RegistryMutation.Delete(EventsKey + "/" + parsedId.ToString("N"))], cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The registry persistence returned no commit candidate.");
            Exception? commitFailure = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await candidate.CommitAsync(cancellationToken).ConfigureAwait(false);
                committed = true;
            }
            catch (Exception exception)
            {
                commitFailure = exception;
                throw;
            }
            finally
            {
                DisposeAfterOperation(candidate, commitFailure, committed, "Registry.CommitDisposeFailure");
            }
        }
        catch (Exception exception)
        {
            snapshotFailure = exception;
            throw;
        }
        finally
        {
            DisposeAfterOperation(snapshot, snapshotFailure, committed, "Registry.SnapshotDisposeFailure");
        }
    }

    /// <summary>Delivers then acknowledges committed batches. A failure leaves unacknowledged batches eligible for redelivery.</summary>
    public async ValueTask<int> DeliverEventBatchesAsync(IRegistryEventSink sink, RegistryOperationContext context,
        int limit = 100, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sink);
        await AuthorizeAsync(context, RegistryPath.Parse("/"), RegistryAccess.AcknowledgeEvents, cancellationToken).ConfigureAwait(false);
        var batches = await ReadEventBatchesAsync(context, limit, cancellationToken).ConfigureAwait(false);
        foreach (var batch in batches)
        {
            await sink.PublishAsync(batch, cancellationToken).ConfigureAwait(false);
            await AcknowledgeEventBatchAsync(batch.CorrelationId, context, cancellationToken).ConfigureAwait(false);
        }

        return batches.Count;
    }

    private sealed partial class Request
    {
        private string NewCorrelationId()
        {
            string id;
            do
            {
                Work();
                id = Guid.NewGuid().ToString("N");
            }
            while (_snapshot.Find(CorrelationsKey + "/" + id) is not null || _snapshot.Find(EventsKey + "/" + id) is not null);
            return id;
        }

        private RegistryMutation? EventMutation(string correlationId)
        {
            var interaction = new RegistryInteractionEvents(_engine.PublicRoot, correlationId,
                DateTimeOffset.Parse(_now, CultureInfo.InvariantCulture), new()
                {
                    MaxEvents = Math.Min(_engine.Limits.MaxEntityOperations, 65536),
                    MaxObservations = (int)Math.Min((long)_engine.Limits.MaxEntityOperations * 8, int.MaxValue),
                    MaxChangedAttributes = Math.Min(_engine.Limits.Json.MaxNodes, 65536),
                    MaxTotalChangedNameBytes = Math.Min(_engine.Limits.MaxResponseBytes, 8 * 1024 * 1024)
                });
            var dirty = _entities.Values.Where(static entity => entity.Dirty).ToArray();
            var projections = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entity in dirty)
            {
                Work();
                if (!entity.Deleted && RegistryPath.Parse(entity.Key).Kind == RegistryPathKind.Resource &&
                    !ServerJson.Equal(entity.Original["xref"], entity.Attributes["xref"]))
                {
                    projections.Add(entity.Key);
                }
            }
            foreach (var entity in dirty)
            {
                Work();
                var path = RegistryPath.Parse(entity.Key);
                var prunedCreation = path.Kind == RegistryPathKind.Version && entity.IsNew && entity.Deleted;
                if (prunedCreation)
                {
                    // Retention can prune a Version during the write that created it.
                    interaction.Record(RegistryEventEntity.Version, RegistryEventAction.Created, entity.Key,
                        epoch: ServerJson.Unsigned(entity.Attributes["epoch"]!, entity.Key));
                }
                else if (path.Kind == RegistryPathKind.Version && projections.Contains(ResourceKey(path)))
                {
                    // Physical changes during conversion are replaced by the visible Version delta.
                    continue;
                }
                var kind = path.Kind switch
                {
                    RegistryPathKind.Registry => RegistryEventEntity.Registry,
                    RegistryPathKind.Group => RegistryEventEntity.Group,
                    RegistryPathKind.Resource => RegistryEventEntity.Resource,
                    RegistryPathKind.Version => RegistryEventEntity.Version,
                    _ => throw new InvalidOperationException("An event was requested for a non-entity.")
                };
                var action = entity.Deleted ? RegistryEventAction.Deleted :
                    entity.IsNew ? RegistryEventAction.Created : RegistryEventAction.Updated;
                var changed = Changed(entity.Original, entity.Attributes);
                if (path.Kind == RegistryPathKind.Resource)
                {
                    changed = changed.Select(static name => "meta." + name).ToHashSet(StringComparer.Ordinal);
                }

                if (path.Kind == RegistryPathKind.Version &&
                    (entity.DocumentAction == RegistryDocumentAction.Replace ||
                     entity.DocumentAction == RegistryDocumentAction.Remove && entity.HadDocument))
                {
                    changed.Add(ResourceDefinition(path).Singular);
                }

                RecordEvent(interaction, kind, action, entity.Key,
                    action == RegistryEventAction.Updated && !projections.Contains(entity.Key) ? changed : null);
                if (projections.Contains(entity.Key))
                {
                    RecordCrossReferenceDelta(interaction, entity, ServerJson.Text(entity.Original, "xref"),
                        ServerJson.Text(entity.Attributes, "xref"));
                }
                else if (path.Kind == RegistryPathKind.Resource && entity.Deleted &&
                    ServerJson.Text(entity.Original, "xref") is { } deletedReference)
                {
                    RecordCrossReferenceDelta(interaction, entity, deletedReference, nextReference: null);
                }
                if (path.Kind == RegistryPathKind.Group && (entity.IsNew || entity.Deleted))
                {
                    RecordEvent(interaction, RegistryEventEntity.Registry, RegistryEventAction.Updated, "/",
                        [path.GroupType!, path.GroupType + "count", "epoch", "modifiedat"]);
                }
                else if (path.Kind == RegistryPathKind.Resource && (entity.IsNew || entity.Deleted))
                {
                    var groupKey = ServerJson.Key(RegistryPath.ForGroup(path.GroupType!, path.GroupId!));
                    var group = _entities.GetValueOrDefault(groupKey) ?? Find(groupKey);
                    if (group is null)
                    {
                        throw new InvalidOperationException($"Cannot prepare the collection event without Group '{groupKey}'.");
                    }

                    if (!group.Deleted)
                    {
                        RecordEvent(interaction, RegistryEventEntity.Group, RegistryEventAction.Updated,
                            groupKey, [path.ResourceType!, path.ResourceType + "count", "epoch", "modifiedat"]);
                    }
                }
                else if (path.Kind == RegistryPathKind.Version)
                {
                    var resourceKey = ResourceKey(path);
                    _entities.TryGetValue(resourceKey, out var resource);
                    resource ??= Find(resourceKey);
                    if (resource is null)
                    {
                        throw new InvalidOperationException($"Cannot prepare the collection event without Resource '{resourceKey}'.");
                    }

                    if (resource is { Deleted: false } && (entity.IsNew || entity.Deleted))
                    {
                        RecordEvent(interaction, RegistryEventEntity.Resource, RegistryEventAction.Updated, resourceKey,
                            ["versions", "versionscount", "meta.epoch", "meta.modifiedat"]);
                    }

                    if (resource is { Deleted: false } && (Id(entity) == ServerJson.Text(resource.Attributes, "defaultversionid") ||
                        Id(entity) == ServerJson.Text(resource.Original, "defaultversionid")))
                    {
                        RecordEvent(interaction, RegistryEventEntity.Resource, RegistryEventAction.Updated, resourceKey, changed);
                    }
                }

                if (path.Kind == RegistryPathKind.Resource &&
                    !ServerJson.Equal(entity.Original["defaultversionid"], entity.Attributes["defaultversionid"]))
                {
                    var previous = DefaultVersionState(entity, previous: true);
                    var next = DefaultVersionState(entity, previous: false);
                    if (previous.Metadata.HasValue && next.Metadata.HasValue)
                    {
                        if (CurrentDefaultVersionEpoch(entity) is { } epoch)
                        {
                            interaction.RecordDefaultVersionChange(entity.Key, previous.Metadata.Value, next.Metadata.Value,
                                epoch, ServerJson.Unsigned(entity.Attributes["epoch"]!, entity.Key + "/meta"));
                        }
                        else
                        {
                            RecordEvent(interaction, RegistryEventEntity.Resource, RegistryEventAction.Updated,
                                entity.Key);
                        }

                        if (previous.HasDocument || next.HasDocument)
                        {
                            // Stored Documents are Version attributes even though their bytes are separate from metadata.
                            RecordEvent(interaction, RegistryEventEntity.Resource, RegistryEventAction.Updated, entity.Key,
                                [ResourceDefinition(path).Singular]);
                        }
                    }
                    else
                    {
                        RecordEvent(interaction, RegistryEventEntity.Resource, RegistryEventAction.Updated, entity.Key);
                    }
                }

                if (!entity.Deleted && !projections.Contains(entity.Key) &&
                    kind is RegistryEventEntity.Group or RegistryEventEntity.Resource &&
                    !ServerJson.Equal(entity.Original["deprecated"], entity.Attributes["deprecated"]))
                {
                    interaction.Record(kind, RegistryEventAction.Deprecated, entity.Key);
                }
            }

            ProjectTargetEvents(interaction, dirty, projections);
            if (_modelChanged)
            {
                var previous = _initialModel.EffectiveModel;
                var current = _model.EffectiveModel;
                var effectiveChanged = !ServerJson.Equal(ServerJson.Object(previous), ServerJson.Object(current));
                var sourceChanged = !ServerJson.Equal(ServerJson.Object(_initialModelSource), ServerJson.Object(_modelSource));
                if (effectiveChanged)
                {
                    RecordEvent(interaction, RegistryEventEntity.Registry, RegistryEventAction.Updated, "/", ["model"]);
                    interaction.Record(RegistryEventEntity.Model, RegistryEventAction.Updated, "/model");
                }
                if (sourceChanged)
                {
                    RecordEvent(interaction, RegistryEventEntity.Registry, RegistryEventAction.Updated, "/", ["modelsource"]);
                    interaction.Record(RegistryEventEntity.ModelSource, RegistryEventAction.Updated, "/modelsource");
                }
            }

            if (_capabilitiesChanged)
            {
                var changed = Changed(ServerJson.Object(_previousCapabilities.Metadata), ServerJson.Object(_capabilities.Metadata));
                if (changed.Count != 0)
                {
                    RecordEvent(interaction, RegistryEventEntity.Registry, RegistryEventAction.Updated, "/", ["capabilities"]);
                    interaction.Record(RegistryEventEntity.Capabilities, RegistryEventAction.Updated, "/capabilities", changed);
                }
            }

            var events = new JsonArray();
            var deprecationTransitions = new JsonObject();
            var unavailableDefaultEpochs = new JsonArray();
            foreach (var change in interaction.Seal())
            {
                _ct.ThrowIfCancellationRequested();
                events.Add(JsonNode.Parse(change.ToJson().RootElement.GetRawText()));
                if (change.Entity == RegistryEventEntity.Resource && change.Action == RegistryEventAction.Updated &&
                    CurrentDefaultVersionEpoch(_entities[change.Subject]) is null)
                {
                    unavailableDefaultEpochs.Add((JsonNode?)JsonValue.Create(change.Id));
                }
                if (change.Action == RegistryEventAction.Deprecated)
                {
                    if (!_entities.TryGetValue(change.Subject, out var entity) || entity.Deleted)
                    {
                        throw new InvalidOperationException("The deprecation event has no committed subject state.");
                    }
                    var targetKey = ServerJson.Text(entity.Attributes, "xref");
                    var deprecated = targetKey is null ? entity.Attributes["deprecated"] : EventProjectionTarget(targetKey)?.Attributes["deprecated"];
                    deprecationTransitions[change.Id] = deprecated is null ? "removed" : "set";
                }
            }

            if (events.Count == 0)
            {
                return null;
            }

            var batch = new JsonObject
            {
                ["correlationid"] = correlationId,
                ["events"] = events
            };
            if (deprecationTransitions.Count != 0)
            {
                batch["deprecationtransitions"] = deprecationTransitions;
            }
            if (unavailableDefaultEpochs.Count != 0)
            {
                batch["unavailabledefaultepochs"] = unavailableDefaultEpochs;
            }
            return RegistryMutation.Put(EventsKey + "/" + correlationId,
                ServerJson.Own(batch, _engine.Limits.Json with { MaxBytes = _engine.Limits.MaxResponseBytes }));
        }

        private void ProjectTargetEvents(RegistryInteractionEvents interaction, Entity[] dirty, HashSet<string> conversions)
        {
            var targets = new Dictionary<string, (bool Before, bool After)>(StringComparer.Ordinal);
            var targetTypes = new HashSet<RegistryResourceDefinition>(ReferenceEqualityComparer.Instance);
            foreach (var entity in dirty)
            {
                var path = RegistryPath.Parse(entity.Key);
                if (path.Kind is not (RegistryPathKind.Resource or RegistryPathKind.Version))
                {
                    continue;
                }
                Work();
                var key = ResourceKey(path);
                if (targets.ContainsKey(key))
                {
                    continue;
                }
                var target = _entities.GetValueOrDefault(key) ?? Find(key);
                var before = target is { IsNew: false } && target.Original["xref"] is null;
                var after = target is { Deleted: false } && target.Attributes["xref"] is null;
                if (before || after)
                {
                    targets.Add(key, (before, after));
                    targetTypes.Add(ResourceDefinition(path));
                }
            }
            if (targets.Count == 0) { return; }

            var stable = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var groupType in _model.Groups.Values)
            {
                foreach (var resourceType in groupType.Resources.Values)
                {
                    Work();
                    if (!targetTypes.Contains(resourceType))
                    {
                        continue;
                    }
                    foreach (var group in Collection("/" + groupType.Plural).Keys)
                    {
                        Work();
                        foreach (var key in Collection(group + "/" + resourceType.Plural).Keys)
                        {
                            Work();
                            if (!_collectionRecords.TryGetValue(key, out var record) ||
                                !record.Metadata.RootElement.GetProperty("attributes").TryGetProperty("xref", out var xref) ||
                                xref.ValueKind != JsonValueKind.String || xref.GetString() is not { } target ||
                                !targets.TryGetValue(target, out var state) || conversions.Contains(record.Key) ||
                                Find(record.Key) is not { IsNew: false } source)
                            {
                                continue;
                            }
                            if (state.Before && state.After)
                            {
                                if (!stable.TryGetValue(target, out var sources))
                                {
                                    stable.Add(target, sources = []);
                                }
                                sources.Add(source.Key);
                            }
                            else
                            {
                                RecordEvent(interaction, RegistryEventEntity.Resource, RegistryEventAction.Updated, source.Key);
                                RecordCrossReferenceDelta(interaction, source, target, target);
                            }
                        }
                    }
                }
            }
            interaction.ProjectResourceEvents(stable.ToDictionary(static item => item.Key,
                static item => (IReadOnlyList<string>)item.Value, StringComparer.Ordinal), Work);
        }

        private void RecordCrossReferenceDelta(RegistryInteractionEvents interaction, Entity resource,
            string? previousReference, string? nextReference)
        {
            var previousTarget = previousReference ?? resource.Key;
            var next = resource.Deleted ? null : nextReference is null ? resource : EventProjectionTarget(nextReference);
            JsonNode? previousDeprecation = resource.Original["deprecated"];
            var previousVisible = true;
            if (previousReference is not null)
            {
                Work();
                var previous = _snapshot.Find(previousTarget);
                if (previous is not null)
                {
                    WorkingBytes(previous.Metadata.EncodedByteCount);
                }
                var attributes = previous is null ? null : ServerJson.Object(previous.Metadata)["attributes"];
                previousVisible = attributes is JsonObject && attributes["xref"] is null;
                previousDeprecation = previousVisible ? attributes!["deprecated"] : null;
            }

            var before = new HashSet<string>(StringComparer.Ordinal);
            if (previousVisible)
            {
                var previousVersions = Collection(previousTarget + "/versions");
                foreach (var key in previousVersions.Keys.Concat(previousVersions.Deleted))
                {
                    Work();
                    if (_collectionRecords.ContainsKey(key))
                    {
                        before.Add(key[(previousTarget.Length + "/versions/".Length)..]);
                    }
                }
            }

            if (next is not null)
            {
                foreach (var version in Children(next.Key + "/versions"))
                {
                    Work();
                    var id = version.Key[(next.Key.Length + "/versions/".Length)..];
                    var existed = before.Remove(id);
                    interaction.Record(RegistryEventEntity.Version,
                        existed ? RegistryEventAction.Updated : RegistryEventAction.Created,
                        resource.Key + "/versions/" + id, epoch: ServerJson.Unsigned(version.Attributes["epoch"]!, version.Key));
                }
            }
            foreach (var id in before.Order(StringComparer.Ordinal))
            {
                Work();
                interaction.Record(RegistryEventEntity.Version, RegistryEventAction.Deleted, resource.Key + "/versions/" + id);
            }
            var deprecation = next?.Attributes["deprecated"];
            if (!resource.Deleted && (nextReference is not null && deprecation is not null ||
                !ServerJson.Equal(previousDeprecation, deprecation)))
            {
                interaction.Record(RegistryEventEntity.Resource, RegistryEventAction.Deprecated, resource.Key);
            }
        }

        private Entity? EventProjectionTarget(string targetKey) =>
            Find(targetKey) is { } target && target.Attributes["xref"] is null ? target : null;

        private void RecordEvent(RegistryInteractionEvents interaction, RegistryEventEntity kind,
            RegistryEventAction action, string subject, IEnumerable<string>? changed = null)
        {
            if (action is not (RegistryEventAction.Created or RegistryEventAction.Updated))
            {
                interaction.Record(kind, action, subject, changed);
                return;
            }

            var entity = _entities.GetValueOrDefault(subject) ?? Find(subject);
            if (entity is null || entity.Deleted)
            {
                throw new InvalidOperationException($"Cannot prepare the final epoch for event subject '{subject}'.");
            }

            if (kind == RegistryEventEntity.Resource)
            {
                var (epoch, metaEpoch) = CurrentResourceEventEpochs(entity);
                interaction.Record(kind, action, subject, changed, epoch, metaEpoch);
                return;
            }

            if (kind is RegistryEventEntity.Registry or RegistryEventEntity.Group or RegistryEventEntity.Version)
            {
                interaction.Record(kind, action, subject, changed,
                    ServerJson.Unsigned(entity.Attributes["epoch"]!, subject));
                return;
            }

            interaction.Record(kind, action, subject, changed);
        }

        private BigInteger? CurrentDefaultVersionEpoch(Entity resource)
        {
            var target = resource.Attributes["xref"] is JsonValue reference &&
                reference.TryGetValue<string>(out var targetKey)
                ? _entities.GetValueOrDefault(targetKey) ?? Find(targetKey)
                : resource;
            if (target is null || target.Deleted || target.Attributes["xref"] is not null)
            {
                return null;
            }

            var defaultId = ServerJson.Text(target.Attributes, "defaultversionid");
            if (defaultId is null)
            {
                return null;
            }

            var key = target.Key + "/versions/" + Uri.EscapeDataString(defaultId);
            var version = _entities.GetValueOrDefault(key) ?? Find(key);
            return version is null || version.Deleted ? null : ServerJson.Unsigned(version.Attributes["epoch"]!, key);
        }

        private (BigInteger Epoch, BigInteger MetaEpoch) CurrentResourceEventEpochs(Entity resource)
        {
            var target = resource.Attributes["xref"] is JsonValue reference &&
                reference.TryGetValue<string>(out var targetKey)
                ? _entities.GetValueOrDefault(targetKey) ?? Find(targetKey)
                : resource;
            if (target is not null && !target.Deleted && target.Attributes["xref"] is null)
            {
                var defaultId = ServerJson.Text(target.Attributes, "defaultversionid");
                if (defaultId is not null)
                {
                    var versionKey = target.Key + "/versions/" + Uri.EscapeDataString(defaultId);
                    var version = _entities.GetValueOrDefault(versionKey) ?? Find(versionKey);
                    if (version is not null && !version.Deleted)
                    {
                        return (ServerJson.Unsigned(version.Attributes["epoch"]!, versionKey),
                            ServerJson.Unsigned(target.Attributes["epoch"]!, target.Key + "/meta"));
                    }
                }
            }

            var localMetaEpoch = ServerJson.Unsigned(resource.Attributes["epoch"]!, resource.Key + "/meta");
            return (localMetaEpoch, localMetaEpoch);
        }

        private (JsonElement? Metadata, bool HasDocument) DefaultVersionState(Entity resource, bool previous)
        {
            var metadata = previous ? resource.Original : resource.Attributes;
            if (metadata["xref"] is not null)
            {
                return default;
            }

            var id = ServerJson.Text(metadata, "defaultversionid");
            if (id is null)
            {
                return (RegistryJson.Parse("{}").RootElement, false);
            }

            var key = resource.Key + "/versions/" + Uri.EscapeDataString(id);
            var version = _entities.GetValueOrDefault(key) ?? Find(key);
            if (version is null)
            {
                return default;
            }

            var hasDocument = previous ? version.HadDocument :
                version.DocumentAction == RegistryDocumentAction.Replace ||
                version.DocumentAction == RegistryDocumentAction.Preserve && version.HadDocument;
            return (ServerJson.Own(previous ? version.Original : version.Attributes, _engine.Limits.Json).RootElement, hasDocument);
        }

        private static HashSet<string> Changed(JsonObject before, JsonObject after) =>
            before.Select(static property => property.Key).Concat(after.Select(static property => property.Key))
                .Where(name => !ServerJson.Equal(before[name], after[name])).ToHashSet(StringComparer.Ordinal);
    }
}
