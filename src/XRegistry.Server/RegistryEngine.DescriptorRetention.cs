// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json.Nodes;
using XRegistry.Models;

namespace XRegistry.Server;

public sealed partial class RegistryEngine
{
    private sealed partial class Request
    {
        private const string DescriptorRetentionKey = "$descriptor-retention";
        private const string DescriptorPinKey = "$descriptor-pin";

        private bool HasDescriptorRetention(string markerKey) =>
            _snapshot.Find(markerKey) is { } marker && ServerJson.CompareTimestamps(_now, RetentionEnd(marker.Metadata)) < 0;

        private void CheckDescriptorRetention(Entity entity)
        {
            if ((entity.Deleted || !_engine._options.ProtectPublishedDescriptors) &&
                HasDescriptorRetention(DescriptorRetentionKey + entity.Key))
            {
                throw ServerErrors.Create("policy_denied", _operation.Path.EscapedPath,
                    "The operation would invalidate a retained Descriptor.");
            }
        }

        private static string RetentionEnd(RegistryJson marker) =>
            marker.RootElement.GetProperty("until").GetString() ??
            throw new InvalidDataException("Missing Descriptor retention deadline.");

        private void StageDescriptorRetention(RegistryDescriptorPublicationCheck input, RegistryDescriptorRetention policy)
        {
            var descriptor = ServerJson.Key(input.Version);
            var until = policy.Until.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            if (ServerJson.CompareTimestamps(_now, until) >= 0 || policy.PinnedThingModels is null)
            {
                throw PublishedDescriptorChange(descriptor, "descriptorid", "Retention requires a future deadline and explicit dependency inventory.");
            }
            var root = _engine.PublicRoot;
            var prefix = root.AbsolutePath.TrimEnd('/') + "/";
            var pins = new HashSet<string>(StringComparer.Ordinal);
            var metadata = input.Metadata.RootElement;
            RegistryDomainRules.ValidateDescriptorBundleMetadata(metadata, _ct);
            foreach (var map in new[] { "thingdescription", "thingmodel", "entries" })
            {
                if (!metadata.TryGetProperty(map, out var entries)) { continue; }
                foreach (var entry in entries.EnumerateObject())
                {
                    Work();
                    var kind = map == "entries" ? entry.Value.GetProperty("class").GetString() : map;
                    if (kind is not ("thingdescription" or "thingmodel")) { continue; }
                    var url = entry.Value.GetProperty("url").GetString()!;
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var address) ||
                        address.Scheme != root.Scheme || address.Authority != root.Authority ||
                        !address.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)) { continue; }
                    if (address.Query.Length != 0 || DocumentUriReference.HasAuthoredUserInfo(url) ||
                        DocumentUriReference.ReinterpretsIpv4Host(url, address))
                    {
                        throw PublishedDescriptorChange(descriptor, kind, "A local WoT document pin requires an unqualified Version URL.");
                    }
                    var path = RegistryPath.Parse(address.AbsolutePath[(prefix.Length - 1)..]);
                    if (path.Kind == RegistryPathKind.Resource && !path.HasView) { continue; }
                    Pin(path, kind);
                }
            }
            foreach (var dependency in policy.PinnedThingModels)
            {
                Work();
                Pin(dependency, "thingmodel");
            }

            var inventory = new JsonArray();
            foreach (var key in pins.Order(StringComparer.Ordinal))
            {
                inventory.Add((JsonNode)key);
                var marker = DescriptorPinKey + key;
                var previous = DescriptorHistory(marker);
                if (previous is not null && ServerJson.CompareTimestamps(RetentionEnd(previous), until) >= 0) { continue; }
                var deadline = RegistryJson.Create(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("until", until);
                    writer.WriteEndObject();
                });
                WorkingBytes(deadline.EncodedByteCount);
                _descriptorHistory[marker] = deadline;
            }
            StageDescriptorHistory(DescriptorRetentionKey + descriptor, new()
            {
                ["registry"] = root.AbsoluteUri.TrimEnd('/'),
                ["until"] = until,
                ["versions"] = inventory
            });

            void Pin(RegistryPath path, string kind)
            {
                if (path is not { Kind: RegistryPathKind.Version, HasView: false } ||
                    !_model.Groups.TryGetValue(path.GroupType!, out var group) ||
                    !group.Resources.TryGetValue(path.ResourceType!, out var definition) ||
                    !IsWotResource(definition) || definition.Singular != kind)
                {
                    throw PublishedDescriptorChange(descriptor, kind, "An in-scope pin must name an exact local WoT Version of the selected kind.");
                }
                var key = ServerJson.Key(path);
                if (!pins.Add(key)) { return; }
                WorkingBytes(2L * key.Length);
                var target = Find(key);
                if (target is null || target.DocumentAction == RegistryDocumentAction.Remove ||
                    target.DocumentAction == RegistryDocumentAction.Preserve && !target.HadDocument ||
                    target.Attributes[kind + "url"] is not null)
                {
                    throw PublishedDescriptorChange(descriptor, kind, "The pinned WoT Version has no retained local document.");
                }
            }
        }
    }
}
