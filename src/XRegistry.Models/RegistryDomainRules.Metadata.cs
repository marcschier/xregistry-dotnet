// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;

namespace XRegistry.Models;

public static partial class RegistryDomainRules
{
    /// <summary>The model-compatible-with identity of the Web of Things Registry draft.</summary>
    public const string WotModelUri = "https://xregistry.io/xreg/domains/wot/specs/model.json";

    internal static bool HasWotTd11Context(JsonElement document)
    {
        const string required = "https://www.w3.org/2022/wot/td/v1.1";
        if (document.ValueKind != JsonValueKind.Object || !document.TryGetProperty("@context", out var context))
        {
            return false;
        }
        return context.ValueKind == JsonValueKind.String ? context.ValueEquals(required) :
            context.ValueKind == JsonValueKind.Array &&
            context.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.ValueEquals(required));
    }

    /// <summary>Checks the common selectors of completed Message Group metadata.</summary>
    public static void ValidateMessageGroupMetadata(JsonElement group, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireMetadataObject(group);
        ValidateSelector(group, "envelope", true);
        ValidateMessageProtocolSelector(group);
    }

    /// <summary>Checks common Endpoint rules and authored option shapes/templates without consumer protocol checks or acquisition.</summary>
    public static void ValidateEndpointMetadata(JsonElement endpoint, CancellationToken cancellationToken = default)
    {
        try
        {
            EndpointDefinition.ValidateAuthoredElement(endpoint, null, cancellationToken);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code != "invalid_attribute")
        {
            throw new RegistryException(exception.Diagnostic with { Code = "invalid_attribute" }, exception);
        }
    }

    /// <summary>Checks an Endpoint explicitly used for media, including protocol-specific direction and input rules.</summary>
    public static void ValidateMediaEndpointMetadata(JsonElement endpoint, CancellationToken cancellationToken = default)
    {
        try
        {
            EndpointDefinition.ValidateMediaAuthored(RegistryJson.FromElement(endpoint), cancellationToken: cancellationToken);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code != "invalid_attribute")
        {
            throw new RegistryException(exception.Diagnostic with { Code = "invalid_attribute" }, exception);
        }
    }

    internal static void ValidateEndpointCommonMetadata(JsonElement endpoint, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateEndpointUsage(endpoint);
        ValidateSelector(endpoint, "envelope", false);
        ValidateSelector(endpoint, "protocol", false);
        _ = OptionalText(endpoint, "channel", "/channel");
        ValidateEndpointDeprecation(endpoint, cancellationToken);
        if (SelectorIs(endpoint, "envelope", "CloudEvents/1.0") &&
            TryObject(endpoint, "envelopeoptions", out var envelopeOptions) &&
            envelopeOptions.TryGetProperty("mode", out var mode) && mode.ValueKind == JsonValueKind.String &&
            mode.GetString() == "binary" && Present(envelopeOptions, "format"))
        {
            throw Invalid("A binary CloudEvents Endpoint must not declare an envelope format.", "/envelopeoptions/format");
        }
        if (!TryObject(endpoint, "protocoloptions", out var options) || !Present(options, "authorization"))
        {
            return;
        }

        var authorization = options.GetProperty("authorization");
        if (authorization.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("Authorization metadata must be an array of objects.", "/protocoloptions/authorization");
        }
        var index = 0;
        foreach (var entry in authorization.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = "/protocoloptions/authorization/" + index.ToString(CultureInfo.InvariantCulture);
            index++;
            if (entry.ValueKind != JsonValueKind.Object)
            {
                throw Invalid("Authorization metadata must contain objects.", path);
            }
            foreach (var name in new[] { "type", "mechanism", "resourceuri", "authorityuri" })
            {
                _ = OptionalText(entry, name, At(path, name));
            }
        }
    }

    private static void ValidateEndpointDeprecation(JsonElement endpoint, CancellationToken cancellationToken)
    {
        if (!Present(endpoint, "deprecated"))
        {
            return;
        }
        var deprecated = endpoint.GetProperty("deprecated");
        if (deprecated.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("Endpoint deprecation metadata must be an object.", "/deprecated");
        }
        foreach (var member in deprecated.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (member.Value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }
            if (member.Name is "effective" or "removal")
            {
                Scalar("timestamp", member.Value, At("/deprecated", member.Name), cancellationToken);
            }
            else if (member.Name is "alternative" or "docs" or "documentation")
            {
                Scalar("uri", member.Value, At("/deprecated", member.Name), cancellationToken);
            }
        }

        if (deprecated.TryGetProperty("effective", out var effective) && effective.ValueKind == JsonValueKind.String &&
            deprecated.TryGetProperty("removal", out var removal) && removal.ValueKind == JsonValueKind.String)
        {
            RegistryMetadataValidator.ValidateSystemDeprecationRange(
                effective.GetString()!, removal.GetString()!, cancellationToken: cancellationToken);
        }
    }

    private static void ValidateMessageStrings(JsonElement message, CancellationToken cancellationToken)
    {
        ValidateSelector(message, "envelope", true);
        ValidateMessageProtocolSelector(message);
        ValidateSelector(message, "dataschemaformat", true);
        if (SelectorIs(message, "envelope", "CloudEvents/1.0") && Present(message, "envelopeoptions"))
        {
            var options = message.GetProperty("envelopeoptions");
            if (options.ValueKind != JsonValueKind.Object)
            {
                throw Invalid("CloudEvents envelope options must be an object.", "/envelopeoptions");
            }
            var mode = OptionalText(options, "mode", "/envelopeoptions/mode");
            if (mode is not null and not ("binary" or "structured"))
            {
                throw Invalid("CloudEvents mode must be binary or structured.", "/envelopeoptions/mode");
            }
            _ = OptionalText(options, "format", "/envelopeoptions/format", nonempty: false);
        }
        if (OptionalText(message, "dataschemauri", "/dataschemauri", nonempty: false) is not null)
        {
            Scalar("uri", message.GetProperty("dataschemauri"), "/dataschemauri", cancellationToken);
        }
        foreach (var (declaration, path) in MessageDeclarations(message))
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = OptionalText(declaration, "description", At(path, "description"));
            if (declaration.TryGetProperty("specurl", out var specification))
            {
                Scalar("uri", specification, At(path, "specurl"), cancellationToken);
            }
        }
    }

    private static IEnumerable<(JsonElement Declaration, string Path)> MessageDeclarations(JsonElement message)
    {
        if (SelectorIs(message, "envelope", "CloudEvents/1.0") && TryObject(message, "envelopemetadata", out var envelope))
        {
            foreach (var property in envelope.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Object)
                {
                    yield return (property.Value, At("/envelopemetadata", property.Name));
                }
            }
        }
        if (!TryObject(message, "protocoloptions", out var options))
        {
            yield break;
        }

        if (SelectorIs(message, "protocol", "AMQP/1.0"))
        {
            foreach (var name in new[] { "properties", "application-properties", "message-annotations", "delivery-annotations", "footer" })
            {
                if (TryObject(options, name, out var properties))
                {
                    foreach (var property in properties.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.Object)
                        {
                            yield return (property.Value, At("/protocoloptions/" + name, property.Name));
                        }
                    }
                }
            }
        }
        else if (SelectorIs(message, "protocol", "KAFKA") && TryObject(options, "headers", out var headers))
        {
            foreach (var property in headers.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Object)
                {
                    yield return (property.Value, At("/protocoloptions/headers", property.Name));
                }
            }
        }
        else
        {
            string[] names = SelectorIs(message, "protocol", "HTTP") ? ["headers"] :
                SelectorIs(message, "protocol", "MQTT/5.0") ? ["user_properties"] :
                SelectorIs(message, "protocol", "NATS") ? ["headers"] : [];
            foreach (var name in names)
            {
                if (!options.TryGetProperty(name, out var items) || items.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }
                var index = 0;
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        yield return (item, "/protocoloptions/" + name + "/" + index.ToString(CultureInfo.InvariantCulture));
                    }
                    index++;
                }
            }
        }
    }

    private static void ValidateMessageProtocolSelector(JsonElement metadata)
    {
        ValidateSelector(metadata, "protocol", false);
        if (SelectorIs(metadata, "protocol", "MQTT"))
        {
            throw Invalid("The MQTT Message protocol selector requires a version.", "/protocol");
        }
    }

    private static void ValidateSelector(JsonElement metadata, string name, bool versionRequired)
    {
        var value = OptionalText(metadata, name, "/" + name);
        if (value is null)
        {
            return;
        }
        var separator = value.IndexOf('/', StringComparison.Ordinal);
        if (separator == 0 || separator == value.Length - 1 || versionRequired && separator < 0)
        {
            throw Invalid("The selector must contain a nonempty specification name and the required version.", "/" + name);
        }
    }

    private static string? OptionalText(JsonElement metadata, string name, string path, bool nonempty = true)
    {
        if (!metadata.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (value.ValueKind != JsonValueKind.String || nonempty && value.GetString()!.Length == 0)
        {
            throw Invalid("The domain attribute must be a nonempty string when supplied.", path);
        }
        return value.GetString();
    }

    private static bool SelectorIs(JsonElement metadata, string name, string expected)
    {
        if (!metadata.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        return string.Equals(value.GetString(), expected, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryObject(JsonElement metadata, string name, out JsonElement value) =>
        metadata.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;

    private static void RequireMetadataObject(JsonElement metadata)
    {
        if (metadata.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("Domain metadata must be an object.", "");
        }
    }

    private static string At(string path, string name) =>
        path + "/" + name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
