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
        var wrapped = request.DocumentView && value.TryGetProperty("document", out _) && value.TryGetProperty("metadata", out _) &&
            !value.TryGetProperty("xid", out _);
        if (request.DocumentView && verifiedAddress is not null && verifiedAddress.IsDocument != wrapped)
        {
            throw Invalid("The native Document reply does not match the applicable Resource type.");
        }
        if (!wrapped)
        {
            if (selectedOrigin is not null) { MqttShortReadReply.ValidateMetadataOrigin(selectedOrigin, request.Target); }
            if (request.Surface is null) { MqttShortReadReply.ValidateMetadataIdentity(value, request.Target); }
            else { MqttShortReadReply.ValidateServiceValue(request.Surface, value); }
            return new(result, default, null);
        }
        var document = ParseDocumentValue(value, verifiedAddress?.Resource, out var metadata);
        MqttShortReadReply.ValidateMetadataIdentity(metadata, request.Target);
        if (selectedOrigin is not null)
        {
            MqttShortReadReply.ValidateDocumentOrigin(selectedOrigin, request.Target.VersionId);
        }
        return new(result, default, document);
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
        if (resource is not null &&
            (metadata.TryGetProperty(resource.Singular, out _) ||
             metadata.TryGetProperty(resource.Singular + "base64", out _) ||
             metadata.TryGetProperty(resource.Singular + "url", out _)))
        {
            throw Invalid("Native Document metadata must not repeat the document representation.");
        }
        var hasBytes = document.TryGetProperty("base64", out var bytes);
        var hasUrl = document.TryGetProperty("url", out var url);
        if (hasBytes == hasUrl || hasBytes && bytes.ValueKind != JsonValueKind.String ||
            hasUrl && (url.ValueKind != JsonValueKind.String || !IsDocumentUrl(url.GetString()!)))
        {
            throw Invalid("The native Document result requires exactly one byte string or external URL.");
        }

        string? contentType = null;
        System.Net.Http.Headers.MediaTypeHeaderValue? actual = null;
        if (document.TryGetProperty("contenttype", out var media))
        {
            if (media.ValueKind != JsonValueKind.String || (contentType = media.GetString()) is null ||
                !MqttShortReadReply.TryParseDocumentMediaType(contentType, out actual))
            {
                throw Invalid("The native Document result contains an invalid media type.");
            }
        }
        if (metadata.TryGetProperty("contenttype", out var metadataMedia))
        {
            if (metadataMedia.ValueKind != JsonValueKind.String ||
                !MqttShortReadReply.TryParseDocumentMediaType(metadataMedia.GetString()!, out var declared))
            {
                throw Invalid("The native Document metadata contains an invalid media type.");
            }
            if (actual is not null && !RegistryDomainRules.SameContentType(declared, actual))
            {
                throw Invalid("The native Document result has conflicting media types.");
            }
            contentType ??= metadataMedia.GetString();
        }
        if (!hasBytes)
        {
            return null;
        }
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
