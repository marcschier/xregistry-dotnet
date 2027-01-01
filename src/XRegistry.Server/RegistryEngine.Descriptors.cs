// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Models;

namespace XRegistry.Server;

public sealed partial class RegistryEngine
{
    /// <summary>Sets describedby on an otherwise prepared OPC UA CloudEvent using a specific local
    /// Descriptor Version. The caller remains responsible for payload and event profile validation.</summary>
    public async ValueTask<RegistryJson> BindOpcUaStreamDescriptorAsync(RegistryJson cloudEvent,
        RegistryPath descriptorVersion, RegistryOperationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cloudEvent);
        ArgumentNullException.ThrowIfNull(descriptorVersion);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (descriptorVersion.Kind != RegistryPathKind.Version || descriptorVersion.HasView)
        {
            throw new ArgumentException("Supply an exact Descriptor Version without a view suffix.", nameof(descriptorVersion));
        }
        var address = Url(ServerJson.Key(descriptorVersion));
        var envelope = ServerJson.Object(RegistryJson.FromElement(cloudEvent.RootElement, Limits.Json));
        if (envelope.TryGetPropertyValue("describedby", out var existing) &&
            (existing is not JsonValue value || !value.TryGetValue<string>(out var supplied) || supplied != address))
        {
            throw ServerErrors.Create("invalid_attribute", "/describedby",
                "The event already selects a different or unversioned Descriptor.");
        }
        var route = await DescribeAsync(RegistryAction.Read, descriptorVersion, context, cancellationToken).ConfigureAwait(false);
        if (route.ResourceDefinition is not { HasDocument: false } definition ||
            definition.Annotations.ModelCompatibleWith != RegistryDomainRules.DescriptorModelUri)
        {
            throw ServerErrors.Create("invalid_request", descriptorVersion.EscapedPath,
                "The selected Resource is not a Descriptor.");
        }
        var selected = await ExecuteAsync(new(RegistryAction.Read, descriptorVersion)
        {
            ExpectedModelRevision = route.ModelRevision,
            Parameters = [new("doc", null)]
        }, context, cancellationToken).ConfigureAwait(false);
        var metadata = selected.Metadata ?? throw new InvalidDataException("The Descriptor Version has no metadata.");
        RegistryDomainRules.ValidateDescriptorMetadata(metadata.RootElement, cancellationToken);
        envelope["describedby"] = address;
        return ServerJson.Own(envelope, Limits.Json);
    }

    /// <summary>Publishes a new protected Descriptor Version naming an exact retained Thing Description view.</summary>
    /// <remarks>The view and Descriptor can belong to separate Registries. The caller supplies independent
    /// authorization for each. Use the returned Descriptor Version's self URL as the event's describedby URL.
    /// A failed Descriptor write does not remove the already published view.</remarks>
    public async ValueTask<RegistryResult> PublishResolvedWotDescriptorAsync(RegistryPath descriptor,
        RegistryOperationContext publisher, RegistryEngine views, RegistryPath viewVersion,
        RegistryOperationContext reader, string entryName, RegistryJson? metadata = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(publisher);
        ArgumentNullException.ThrowIfNull(views);
        ArgumentNullException.ThrowIfNull(viewVersion);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrEmpty(entryName);
        cancellationToken.ThrowIfCancellationRequested();
        if (descriptor.Kind != RegistryPathKind.Resource || descriptor.HasView || !_options.ProtectPublishedDescriptors)
        {
            throw new ArgumentException("A protected Descriptor Resource is required.", nameof(descriptor));
        }
        var destination = await DescribeAsync(RegistryAction.Post, descriptor, publisher, cancellationToken).ConfigureAwait(false);
        if (destination.ResourceDefinition?.Annotations.ModelCompatibleWith != RegistryDomainRules.DescriptorModelUri ||
            !destination.AllowedActions.Contains(RegistryAction.Post))
        {
            throw ServerErrors.Create("invalid_request", descriptor.EscapedPath, "The destination must accept Descriptor Versions.");
        }
        var input = metadata is null ? new JsonObject() : ServerJson.Object(RegistryJson.FromElement(metadata.RootElement, Limits.Json));
        if (input.ContainsKey("versionid") || input.ContainsKey("thingdescription"))
        {
            throw new ArgumentException("The publication assigns versionid and the thingdescription entry.", nameof(metadata));
        }
        await views.AuthorizeResolvedViewReadAsync(viewVersion, reader, cancellationToken).ConfigureAwait(false);
        var key = ServerJson.Key(viewVersion);
        using (var snapshot = await views._persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!RegistryDeploymentProtection.IsRetainedWotView(snapshot, key) || snapshot.Find(key) is not { HasDocument: true })
            {
                throw ServerErrors.Create("not_found", key, "The exact resolved Thing Description is not retained.");
            }
        }
        input["thingdescription"] = new JsonObject { [entryName] = new JsonObject { ["url"] = views.Url(key) } };
        return await ExecuteAsync(new(RegistryAction.Post, descriptor)
        {
            Metadata = ServerJson.Own(input, Limits.Json),
            ExpectedModelRevision = destination.ModelRevision
        }, publisher, cancellationToken).ConfigureAwait(false);
    }

    private sealed partial class Request
    {
        private const string DescriptorHistoryKey = "$descriptor";
        private readonly Dictionary<string, RegistryJson> _descriptorHistory = new(StringComparer.Ordinal);

        private async ValueTask PreparePublishedDescriptorHistoryAsync()
        {
            if (!_engine._options.ProtectPublishedDescriptors)
            {
                return;
            }

            var validate = _engine._options.DescriptorPublicationValidator;
            var retain = _engine._options.DescriptorRetention;
            List<RegistryDescriptorPublicationCheck>? pending = validate is null && retain is null ? null : [];
            foreach (var entity in _entities.Values)
            {
                if (entity.Deleted || (!entity.Dirty && !entity.StorageDirty))
                {
                    continue;
                }
                var path = RegistryPath.Parse(entity.Key);
                if (path.Kind is not (RegistryPathKind.Resource or RegistryPathKind.Version))
                {
                    continue;
                }
                Work();
                var resourceKey = ResourceKey(path);
                var historyKey = DescriptorHistoryKey + resourceKey;
                var publishedResource = DescriptorHistory(historyKey);
                var publishedReference = publishedResource?.RootElement.TryGetProperty("xref", out var retainedReference) == true
                    ? retainedReference.GetString() : null;
                var definition = ResourceDefinition(path);
                var descriptor = definition.Annotations.ModelCompatibleWith == RegistryDomainRules.DescriptorModelUri;
                if (path.Kind == RegistryPathKind.Resource)
                {
                    var target = ServerJson.Text(entity.Attributes, "xref");
                    if (publishedResource is not null && (!descriptor || target != publishedReference))
                    {
                        throw PublishedDescriptorChange(entity.Key, "entityid",
                            "A published Descriptor Resource URL cannot be assigned to another entity.");
                    }
                    if (descriptor && target is not null && publishedResource is null)
                    {
                        StageDescriptorHistory(historyKey, new() { ["entityid"] = null, ["xref"] = target });
                    }
                    continue;
                }
                if (publishedReference is not null)
                {
                    throw PublishedDescriptorChange(entity.Key, "entityid",
                        "A published Descriptor cross-reference cannot be replaced by a local Version.");
                }
                if (!descriptor)
                {
                    if (publishedResource is not null)
                    {
                        throw PublishedDescriptorChange(entity.Key, "entityid",
                            "A published Descriptor Resource URL cannot be assigned to another entity.");
                    }
                    continue;
                }

                var versionKey = DescriptorHistoryKey + entity.Key;
                var publishedVersion = DescriptorHistory(versionKey);
                var identity = entity.Attributes["entityid"];
                var associationBefore = publishedResource is not null
                    ? SnapshotField(publishedResource, "entityid")
                    : entity.Original["entityid"];
                if ((publishedResource is not null || entity.Stored) && !ServerJson.Equal(associationBefore, identity))
                {
                    throw PublishedDescriptorChange(entity.Key, "entityid",
                        "A published Descriptor Resource URL cannot identify a different entity.");
                }

                var properties = ProcessingProperties(entity.Attributes, definition);
                if (publishedVersion is not null || entity.Stored)
                {
                    var before = publishedVersion is not null ? JsonObject.Create(publishedVersion.RootElement)! :
                        ProcessingProperties(entity.Original, definition);
                    foreach (var attribute in before.Select(static pair => pair.Key)
                        .Union(properties.Select(static pair => pair.Key), StringComparer.Ordinal))
                    {
                        if (!ServerJson.Equal(before[attribute], properties[attribute]))
                        {
                            throw PublishedDescriptorChange(entity.Key, attribute,
                                "Changing processing metadata requires a new Descriptor Version.");
                        }
                    }
                }
                if (publishedResource is null)
                {
                    StageDescriptorHistory(historyKey, new() { ["entityid"] = identity?.DeepClone() });
                }
                if (pending is not null && (publishedVersion is null || entity.IsNew))
                {
                    var metadata = ServerJson.Own(entity.Attributes, _engine.Limits.Json);
                    WorkingBytes(metadata.EncodedByteCount);
                    pending.Add(new(path, metadata, _context.Caller));
                }
                if (publishedVersion is null)
                {
                    StageDescriptorHistory(versionKey, properties);
                }
            }
            if (pending is null) { return; }
            foreach (var input in pending)
            {
                if (validate is not null && !await _engine.ExternalCallAsync(ct => validate(input, ct), input.Version.EscapedPath, _ct)
                    .ConfigureAwait(false))
                {
                    throw PublishedDescriptorChange(input.Version.EscapedPath, "descriptorid",
                        "A required Descriptor publication dependency is unavailable or invalid.");
                }
                if (retain is not null && await _engine.ExternalCallAsync(ct => retain(input, ct),
                    input.Version.EscapedPath, _ct).ConfigureAwait(false) is { } policy)
                {
                    StageDescriptorRetention(input, policy);
                }
            }
        }

        private static JsonObject ProcessingProperties(JsonObject attributes, RegistryResourceDefinition definition)
        {
            var properties = new JsonObject();
            foreach (var (name, value) in attributes)
            {
                if (name != "documentation" && definition.Attributes.TryGetValue(name, out var attribute) &&
                    attribute.IsSystemDefined) { continue; }
                properties[name] = value?.DeepClone();
            }
            return properties;
        }

        private RegistryJson? DescriptorHistory(string key) =>
            _descriptorHistory.TryGetValue(key, out var pending) ? pending : _snapshot.Find(key)?.Metadata;

        private static JsonNode? SnapshotField(RegistryJson history, string attribute)
        {
            if (history.RootElement.ValueKind != JsonValueKind.Object ||
                !history.RootElement.TryGetProperty(attribute, out var value))
            {
                throw new InvalidOperationException("The retained Descriptor history record is invalid.");
            }
            return value.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.Object => JsonObject.Create(value),
                JsonValueKind.Array => JsonArray.Create(value),
                _ => JsonValue.Create(value)
            };
        }

        private void StageDescriptorHistory(string key, JsonObject value)
        {
            var history = ServerJson.Own(value, _engine.Limits.Json);
            WorkingBytes(history.EncodedByteCount);
            _descriptorHistory.Add(key, history);
        }

        private static RegistryException PublishedDescriptorChange(string path, string name, string message) =>
            ServerErrors.With("invalid_attribute", path, message, ("name", name));
    }
}
