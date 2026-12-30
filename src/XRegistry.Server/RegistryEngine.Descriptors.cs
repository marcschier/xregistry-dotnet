// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Models;

namespace XRegistry.Server;

public sealed partial class RegistryEngine
{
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
            List<RegistryDescriptorPublicationCheck>? pending = validate is null ? null : [];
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
            if (pending is null || validate is null) { return; }
            foreach (var input in pending)
            {
                if (!await _engine.ExternalCallAsync(ct => validate(input, ct), input.Version.EscapedPath, _ct)
                    .ConfigureAwait(false))
                {
                    throw PublishedDescriptorChange(input.Version.EscapedPath, "descriptorid",
                        "A required Descriptor publication dependency is unavailable or invalid.");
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
