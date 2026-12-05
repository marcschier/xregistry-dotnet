// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

internal sealed record MqttShortReadRequest(string Operation, RegistryPath Target, string? Label, string? Value)
{
    internal static MqttShortReadRequest Parse(ReadOnlyMemory<byte> utf8, RegistryJsonLimits limits)
    {
        return ParseForDispatch(utf8, limits, out _) ??
            throw Error("unsupported_operation", "This reader accepts only MQTT short reads.");
    }

    internal static MqttShortReadRequest? ParseForDispatch(ReadOnlyMemory<byte> utf8, RegistryJsonLimits limits,
        out MqttNativeRequest? native)
    {
        native = null;
        limits.Validate();
        if (utf8.Length > limits.MaxBytes)
        {
            throw Error("limit_exceeded", "The MQTT request exceeds the payload limit.");
        }

        // The short/native distinction is established by the unique operation before duplicate checks.
        string operation;
        try
        {
            var syntax = new Utf8JsonReader(utf8.Span, new JsonReaderOptions { MaxDepth = limits.MaxDepth + 1 });
            if (!syntax.Read() || syntax.TokenType != JsonTokenType.StartObject)
            {
                throw Error("bad_request", "The MQTT request must be an object.");
            }
            string? name = null;
            var operationValue = false;
            var nodes = 1;
            while (syntax.Read())
            {
                var type = syntax.TokenType;
                if (syntax.CurrentDepth >= limits.MaxDepth &&
                    type is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    throw Error("limit_exceeded", "The MQTT request exceeds the JSON nesting budget.");
                }
                if (type is not (JsonTokenType.PropertyName or JsonTokenType.EndObject or JsonTokenType.EndArray) &&
                    ++nodes > limits.MaxNodes)
                {
                    throw Error("limit_exceeded", "The MQTT request exceeds the JSON value count budget.");
                }
                if (operationValue &&
                    (name is not null || type != JsonTokenType.String || string.IsNullOrEmpty(name = syntax.GetString())))
                {
                    throw Error("bad_request", "The MQTT request needs exactly one nonempty operation.");
                }
                operationValue = syntax.CurrentDepth == 1 && type == JsonTokenType.PropertyName &&
                    syntax.ValueTextEquals("operation"u8);
            }
            operation = name ?? throw Error("bad_request", "The MQTT request needs an operation.");
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw Error("bad_request", "The MQTT request is not valid JSON.", exception);
        }

        var shortRead = operation is "model" or "capabilities" or "collection" or "entity" or "document";
        var malformed = shortRead ? "invalid_package" : "bad_request";
        JsonElement request;
        try
        {
            request = RegistryJson.Parse(utf8.Span, limits).RootElement;
        }
        catch (RegistryException exception)
        {
            var code = exception.Diagnostic.Code is "byte_limit" or "node_limit" or "depth_limit" or "number_limit"
                ? "limit_exceeded" : malformed;
            throw Error(code, "The MQTT request JSON is invalid or exceeds a configured limit.", exception);
        }

        if (!request.TryGetProperty("target", out var targetValue) || targetValue.ValueKind != JsonValueKind.String)
        {
            throw Error(malformed, "The MQTT request needs a string target.");
        }
        if (!shortRead)
        {
            if (operation is "read" or "replace" or "update" or "process" or "delete" or "options")
            {
                native = MqttNativeRequest.ParseRecord(request, limits);
                return null;
            }
            throw Error("unsupported_operation", "This reader accepts only MQTT short reads.");
        }
        RegistryPath target;
        try
        {
            target = RegistryPath.Parse(targetValue.GetString()!);
        }
        catch (RegistryException exception)
        {
            throw Error(malformed, "The MQTT short read target is not a Registry-relative path.", exception);
        }
        if (target.IsDetails || !AcceptsTarget(operation, target.Kind))
        {
            throw Error(malformed, "The MQTT short read target has the wrong kind.");
        }

        string? label = null;
        string? value = null;
        foreach (var member in request.EnumerateObject())
        {
            if (member.Name is "operation" or "target")
            {
                continue;
            }
            if (member.Name != "selector" || operation != "collection" ||
                member.Value.ValueKind != JsonValueKind.Object ||
                !member.Value.TryGetProperty("label", out var labelValue) || labelValue.ValueKind != JsonValueKind.String ||
                !member.Value.TryGetProperty("value", out var comparison) || comparison.ValueKind != JsonValueKind.String ||
                member.Value.EnumerateObject().Count() != 2)
            {
                throw Error(malformed, "The MQTT short read contains an invalid member or selector.");
            }
            label = labelValue.GetString()!;
            if (!FederationSyntax.MapKey(label))
            {
                throw Error(malformed, "The MQTT selector does not name a Core label key.");
            }
            value = comparison.GetString();
        }
        return new(operation, target, label, value);
    }

    private static bool AcceptsTarget(string operation, RegistryPathKind kind) => operation switch
    {
        "model" or "capabilities" => kind == RegistryPathKind.Registry,
        "collection" => kind is RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection,
        "entity" => kind is RegistryPathKind.Registry or RegistryPathKind.Group or RegistryPathKind.Resource or
            RegistryPathKind.Meta or RegistryPathKind.Version,
        "document" => kind is RegistryPathKind.Resource or RegistryPathKind.Version,
        _ => false
    };

    private static RegistryException Error(string code, string message, Exception? cause = null) =>
        new(new(code, "", message), cause);
}
