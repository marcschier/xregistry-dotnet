// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

internal sealed record MqttNativeReadReply(JsonElement Result, JsonElement Error, FederationDocument? Document)
{
    internal static RegistryJson CreateOptions(IReadOnlyList<string> operations, RegistryJsonLimits limits) =>
        RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("result");
            writer.WriteStartObject("value");
            writer.WriteStartArray("operations");
            foreach (var operation in operations)
            {
                writer.WriteStringValue(operation);
            }
            writer.WriteStringValue("options");
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, limits);

    internal static MqttNativeReadReply Parse(ReadOnlySpan<byte> payload, MqttNativeRequest request,
        RegistryJsonLimits limits, MqttNativeAddress? verifiedAddress = null)
    {
        RequireRead(request);
        var root = RegistryJson.Parse(payload, limits).RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1)
        {
            throw Invalid("A native MQTT reply must contain just one result or error.");
        }
        if (root.TryGetProperty("error", out var error))
        {
            MqttShortReadReply.ValidateError(error);
            return new(default, error, null);
        }
        if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object ||
            result.EnumerateObject().Any(static item => item.Name is not ("value" or "origin")) ||
            !result.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("A native read or options result must return an object without mutation or pagination members.");
        }
        var selectedOrigin = result.TryGetProperty("origin", out var origin) ? MqttShortReadReply.Origin(origin) : null;
        if (request.Operation == "options")
        {
            ValidateOptions(value, request);
            return new(result, default, null);
        }
        // A complete wrapper is distinguishable without guessing a model. A lone document
        // extension can be metadata on a type the caller has independently verified.
        var wrapped = request.DocumentView && IsWrapper(value);
        if (verifiedAddress is not null && request.Surface is null or "export")
        {
            ValidateKnownModel(value, request, verifiedAddress);
        }
        if (!wrapped)
        {
            if (selectedOrigin is not null) { MqttShortReadReply.ValidateMetadataOrigin(selectedOrigin, request.Target); }
            if (request.Surface is null) { MqttShortReadReply.ValidateMetadataIdentity(value, request.Target); }
            else if (request.Surface == "export") { ValidateExport(value, request); }
            else { MqttShortReadReply.ValidateServiceValue(request.Surface, value); }
            return new(result, default, null);
        }
        var document = ParseDocumentValue(value, null, out var metadata);
        MqttShortReadReply.ValidateMetadataIdentity(metadata, request.Target);
        if (selectedOrigin is not null)
        {
            MqttShortReadReply.ValidateDocumentOrigin(selectedOrigin, request.Target.VersionId);
        }
        return new(result, default, document);
    }

    internal static bool IsWrapper(JsonElement value) => value.TryGetProperty("document", out _) &&
        value.TryGetProperty("metadata", out _) && !value.TryGetProperty("xid", out _);

    internal static void ValidateKnownModel(JsonElement value, MqttNativeRequest request, MqttNativeAddress address)
    {
        if (request.DocumentView && address.IsDocument != IsWrapper(value))
        {
            throw Invalid("The native Document reply does not match the applicable Resource type.");
        }
        var metadata = address.IsDocument ? value.GetProperty("metadata") : value;
        if (address.IsDocument) { ValidateMetadataFields(metadata, address.Resource!); }
        ValidateKnownEntity(metadata, request.Target, request, address);
    }

    internal static void ValidateKnownEntity(JsonElement metadata, RegistryPath path, MqttNativeRequest request,
        MqttNativeAddress address, string pointer = "")
    {
        var collectionsOnly = request.UsesCollectionsProjection && path == request.Target;
        var projection = request.UsesDocumentProjection || request.Surface == "export";
        if (!collectionsOnly && metadata.TryGetProperty("self", out var self))
        {
            if (self.ValueKind != JsonValueKind.String) { throw Invalid("The entity self must be a string."); }
            var text = self.GetString()!;
            if (projection)
            {
                if (!text.StartsWith('#') || !UriSyntax.IsReference(text, out _) ||
                    Uri.UnescapeDataString(text[1..]) != pointer)
                {
                    throw Invalid("A document-view self must identify the returned entity.");
                }
            }
            else { CheckNavigation(text, document: false); }
        }
        if (path.Kind == RegistryPathKind.Registry && address.Model is { } model)
        {
            foreach (var member in metadata.EnumerateObject())
            {
                if (model.Groups.ContainsKey(member.Name)) { CheckCollection(member, address); }
                else if (collectionsOnly) { throw Invalid("The Registry projection includes an unknown collection."); }
            }
            return;
        }
        if (path.Kind == RegistryPathKind.Group && address.Model is { } groupModel)
        {
            var group = groupModel.Groups[path.GroupType!];
            if (!collectionsOnly) { CheckId(group.Singular, path.GroupId!); }
            foreach (var member in metadata.EnumerateObject())
            {
                if (group.Resources.TryGetValue(member.Name, out var type))
                {
                    CheckCollection(member, address with { Resource = type });
                }
                else if (collectionsOnly) { throw Invalid("The Group projection includes an unknown collection."); }
            }
            return;
        }
        if (address.Resource is not { } resource || path.ResourceId is null) { return; }
        CheckId(resource.Singular, path.ResourceId);
        if (path.Kind is not (RegistryPathKind.Resource or RegistryPathKind.Version)) { return; }
        if (path.Kind == RegistryPathKind.Resource)
        {
            if (metadata.TryGetProperty("meta", out var meta))
            {
                if (meta.ValueKind != JsonValueKind.Object) { throw Invalid("An inlined Meta must be an object."); }
                var metaPath = RegistryPath.Parse(path.ToXid() + "/meta");
                MqttShortReadReply.ValidateMetadataIdentity(meta, metaPath);
                ValidateKnownEntity(meta, metaPath, request, address, pointer + "/meta");
            }
            foreach (var member in metadata.EnumerateObject())
            {
                if (member.NameEquals("versions")) { CheckCollection(member, address); }
            }
        }
        if (metadata.TryGetProperty("documenturl", out var navigation) &&
            (!resource.HasDocument || projection ||
                navigation.ValueKind != JsonValueKind.String ||
                !IsDocumentUrl(navigation.GetString()!)))
        {
            throw Invalid("The returned documenturl is not valid for this view.");
        }
        if (!resource.HasDocument) { return; }
        var inline = metadata.TryGetProperty(resource.Singular, out var plain);
        var binary = metadata.TryGetProperty(resource.Singular + "base64", out var encoded);
        var external = metadata.TryGetProperty(resource.Singular + "url", out var url);
        if (!external && navigation.ValueKind == JsonValueKind.String && !address.IsDocument)
        {
            CheckNavigation(navigation.GetString()!, document: true);
        }
        if (inline && (binary || external || plain.ValueKind == JsonValueKind.Null ||
                request.Flags.ValueKind == JsonValueKind.Object && request.Flags.TryGetProperty("binary", out _)) ||
            binary && (external || encoded.ValueKind != JsonValueKind.String ||
                !MqttShortReadReply.IsCanonicalBase64(encoded.GetString()!)) ||
            external && (url.ValueKind != JsonValueKind.String || !IsDocumentUrl(url.GetString()!) ||
                navigation.ValueKind == JsonValueKind.String && !navigation.ValueEquals(url.GetString())))
        {
            throw Invalid("The inlined document representation contradicts the request or model.");
        }

        void CheckId(string singular, RegistryId expected)
        {
            if (metadata.TryGetProperty(singular + "id", out var id) &&
                (id.ValueKind != JsonValueKind.String || !id.ValueEquals(expected.Value)))
            {
                throw Invalid("The model-defined identifier contradicts the selected MQTT entity.");
            }
        }

        void CheckNavigation(string text, bool document)
        {
            if (!IsDocumentUrl(text)) { throw Invalid("Expected an absolute API-view address."); }
            if (!text.StartsWith("mqtts://", StringComparison.OrdinalIgnoreCase)) { return; }
            var (_, topic) = MqttNavigationAddress.DecodeTopic(text);
            var read = request.TopicBase is { } topicBase && topic.StartsWith(topicBase + "/", StringComparison.Ordinal)
                ? MqttNavigationAddress.TryRead(topicBase, topic) ?? throw Invalid("Invalid MQTT navigation action.")
                : MqttNavigationAddress.Parse(text).Read;
            if (read.Surface is not null || read.DocumentView != document || read.Target.Kind != path.Kind ||
                !FederationSyntax.SameXid(read.Target.ToXid(), path.ToXid()))
            {
                throw Invalid("The MQTT read address does not identify the returned entity and view.");
            }
        }

        void CheckCollection(JsonProperty member, MqttNativeAddress childAddress)
        {
            if (member.Value.ValueKind != JsonValueKind.Object) { throw Invalid("An inlined collection must be a map."); }
            var collection = RegistryPath.Parse(path.ToXid().TrimEnd('/') + "/" + member.Name);
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var child in member.Value.EnumerateObject())
            {
                if (!RegistryId.IsValid(child.Name) || !ids.Add(child.Name) || child.Value.ValueKind != JsonValueKind.Object)
                {
                    throw Invalid("An inlined collection has invalid or competing member IDs.");
                }
                var target = MqttShortReadReply.ValidateCollectionMemberIdentity(child, collection);
                ValidateKnownEntity(child.Value, target, request, childAddress,
                    pointer + "/" + member.Name + "/" + DocumentViewNavigation.PointerToken(child.Name));
            }
        }
    }

    private static void ValidateMetadataFields(JsonElement metadata, RegistryResourceDefinition resource)
    {
        if (metadata.ValueKind != JsonValueKind.Object || metadata.TryGetProperty(resource.Singular, out _) ||
            metadata.TryGetProperty(resource.Singular + "base64", out _) ||
            metadata.TryGetProperty(resource.Singular + "url", out _))
        {
            throw Invalid("Native Document metadata must not repeat the document representation.");
        }
    }

    internal static FederationDocument? ParseDocumentValue(JsonElement value, RegistryResourceDefinition? resource,
        out JsonElement metadata)
    {
        if (value.EnumerateObject().Count() != 2 ||
            !value.TryGetProperty("metadata", out metadata) || metadata.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("document", out var document) || document.ValueKind != JsonValueKind.Object ||
            document.EnumerateObject().Any(static item => item.Name is not ("base64" or "url" or "contenttype")))
        {
            throw Invalid("A native Document reply requires exactly a document and metadata wrapper.");
        }
        if (resource is not null) { ValidateMetadataFields(metadata, resource); }
        var hasBytes = document.TryGetProperty("base64", out var bytes);
        var hasUrl = document.TryGetProperty("url", out var url);
        if (hasBytes == hasUrl || hasBytes && bytes.ValueKind != JsonValueKind.String ||
            hasUrl && (url.ValueKind != JsonValueKind.String || !IsDocumentUrl(url.GetString()!)))
        {
            throw Invalid("The native Document result requires exactly one byte string or external URL.");
        }

        var contentType = MqttShortReadReply.DocumentContentType(document);
        var metadataType = MqttShortReadReply.DocumentContentType(metadata);
        if (!hasBytes)
        {
            return null;
        }
        if (!MqttShortReadReply.CompatibleDocumentTypes(contentType, metadataType))
        {
            throw Invalid("The native Document result has invalid or conflicting media types.");
        }
        contentType ??= metadataType;
        var encoded = bytes.GetString()!;
        if (!MqttShortReadReply.IsCanonicalBase64(encoded))
        {
            throw Invalid("Native MQTT Document bytes must use canonical Base64.");
        }
        return new FederationDocument(Convert.FromBase64String(encoded), contentType);
    }

    internal static bool IsDocumentUrl(string value) => UriSyntax.IsReference(value, out var absolute) && absolute;

    internal static void RequireRead(MqttNativeRequest request)
    {
        if (request.Operation is not ("options" or "read") ||
            request.Operation == "read" && request.Target.Kind is RegistryPathKind.GroupCollection or
                RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection)
        {
            throw new ArgumentException("Expected a native options or noncollection read request.", nameof(request));
        }
    }

    private static void ValidateExport(JsonElement value, MqttNativeRequest request)
    {
        if (request.UsesCollectionsProjection)
        {
            if (value.EnumerateObject().Any(static member => member.Value.ValueKind != JsonValueKind.Object))
            {
                throw Invalid("A collections-only MQTT export must contain collection maps.");
            }
            return;
        }
        if (!value.TryGetProperty("self", out var self) || self.ValueKind != JsonValueKind.String || !self.ValueEquals("#") ||
            !value.TryGetProperty("xid", out var xid) || xid.ValueKind != JsonValueKind.String || !xid.ValueEquals("/") ||
            !value.TryGetProperty("registryid", out var id) || id.ValueKind != JsonValueKind.String || !RegistryId.IsValid(id.GetString()) ||
            !value.TryGetProperty("specversion", out var version) || version.ValueKind != JsonValueKind.String || version.ValueEquals("") ||
            !value.TryGetProperty("epoch", out var epoch) || !ScalarValues.Matches(RegistryValueType.UInteger, epoch) ||
            !value.TryGetProperty("createdat", out var created) || !ScalarValues.Matches(RegistryValueType.Timestamp, created) ||
            !value.TryGetProperty("modifiedat", out var modified) || !ScalarValues.Matches(RegistryValueType.Timestamp, modified))
        {
            throw Invalid("An MQTT export requires a complete document-view Registry root.");
        }
        JsonElement inline = default;
        if (request.Flags.ValueKind == JsonValueKind.Object) { request.Flags.TryGetProperty("inline", out inline); }
        foreach (var name in new[] { "capabilities", "modelsource", "model" })
        {
            var expected = inline.ValueKind == JsonValueKind.Undefined
                ? name != "model" : inline.EnumerateArray().Any(item => item.ValueEquals(name));
            if (value.TryGetProperty(name, out var configuration) != expected)
            {
                throw Invalid("The MQTT export configuration does not match the requested inline paths.");
            }
            if (expected) { MqttShortReadReply.ValidateServiceValue(name, configuration); }
        }
    }

    private static void ValidateOptions(JsonElement value, MqttNativeRequest request)
    {
        if (value.EnumerateObject().Count() != 1 || !value.TryGetProperty("operations", out var operations) ||
            operations.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("Native options must return exactly the operations array.");
        }
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in operations.EnumerateArray())
        {
            if (operation.ValueKind != JsonValueKind.String || operation.GetString() is not { } name ||
                !MqttNativeRequest.AppliesToAddress(name, request.Target, request.Surface, request.DocumentView) ||
                !unique.Add(name))
            {
                throw Invalid("Native options must list distinct operations applicable to the exact address.");
            }
        }
        if (unique.Count < 2 || !unique.Contains("options"))
        {
            throw Invalid("Native options requires options and at least one other supported operation.");
        }
    }

    private static RegistryException Invalid(string message) => new(new("invalid_package", "", message));
}
