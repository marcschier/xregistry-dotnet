// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

internal sealed record MqttNavigationAddress(Uri Broker, string RequestTopic, MqttNativeRequest Read)
{
    // Parse the broker separately: normal URI path canonicalization can change the target or topic.
    internal static MqttNavigationAddress Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        const string prefix = "mqtts://";
        if (value.Length > 3 * ushort.MaxValue + 16_384 || !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            value.Contains('#', StringComparison.Ordinal))
        {
            throw Invalid("Expected a bounded, fragment-free MQTT TLS navigation address.");
        }
        var path = value.IndexOf('/', prefix.Length);
        if (path < 0 || !Uri.TryCreate(value[..path], UriKind.Absolute, out var broker) ||
            !CatalogBindingSyntax.IsMqttTlsEndpoint(broker))
        {
            throw Invalid("Invalid MQTT navigation broker authority.");
        }
        var separator = value.IndexOf('/', path + 1);
        if (separator <= path + 1)
        {
            throw Invalid("An MQTT navigation address needs a topic segment and target path.");
        }
        var encoded = value[(path + 1)..separator];
        var topic = encoded switch
        {
            "!." => ".",
            "!.." => "..",
            _ => Uri.UnescapeDataString(encoded)
        };
        if (!CatalogBindingSyntax.IsMqttTopicName(topic) || !SameEncodedTopic(encoded, EncodeTopic(topic)))
        {
            throw Invalid("Invalid or noncanonical MQTT navigation topic segment.");
        }
        var queryAt = value.IndexOf('?', separator);
        var target = queryAt < 0 ? value[separator..] : value[separator..queryAt];
        var query = queryAt < 0 ? "" : value[queryAt..];
        string? qualifier = query switch
        {
            "" => null,
            "?view=document" => "document",
            "?surface=capabilities" or "?surface=capabilitiesoffered" or "?surface=model" or
                "?surface=modelsource" or "?surface=export" or "?surface=discovery" => query["?surface=".Length..],
            _ => throw Invalid("Invalid native MQTT navigation query.")
        };
        var body = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("operation", "read");
            writer.WriteString("target", target);
            if (qualifier is not null)
            {
                writer.WriteString(qualifier == "document" ? "view" : "surface", qualifier);
            }
            writer.WriteEndObject();
        });
        var read = MqttNativeRequest.Parse(Encoding.UTF8.GetBytes(body.RootElement.GetRawText()), new());
        return new(broker, topic, read);
    }

    internal static string Encode(Uri broker, string requestTopic, MqttNativeRequest read)
    {
        ArgumentNullException.ThrowIfNull(broker);
        ArgumentNullException.ThrowIfNull(requestTopic);
        ArgumentNullException.ThrowIfNull(read);
        if (!CatalogBindingSyntax.IsMqttTlsEndpoint(broker) || !CatalogBindingSyntax.IsMqttTopicName(requestTopic) ||
            read.Operation != "read" || read.Flags.ValueKind != JsonValueKind.Undefined ||
            read.Page is not null)
        {
            throw Invalid("Only an explicit MQTT broker, literal topic and unadorned native read can form a navigation address.");
        }
        var query = read.Surface is { } surface ? "?surface=" + surface : read.DocumentView ? "?view=document" : "";
        return broker.OriginalString + "/" + EncodeTopic(requestTopic) + read.AuthoredTarget + query;
    }

    internal static string EncodeMetadataEntity(Uri broker, string requestTopic, RegistryPath entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (entity.Kind is not (RegistryPathKind.Group or RegistryPathKind.Resource or RegistryPathKind.Meta or RegistryPathKind.Version))
        {
            throw Invalid("The created entity has no native MQTT metadata address.");
        }
        return EncodeMetadataRead(broker, requestTopic, entity);
    }

    internal static string EncodeMetadataRead(Uri broker, string requestTopic, RegistryPath path)
    {
        ArgumentNullException.ThrowIfNull(broker);
        ArgumentNullException.ThrowIfNull(requestTopic);
        ArgumentNullException.ThrowIfNull(path);
        if (!CatalogBindingSyntax.IsMqttTlsEndpoint(broker) || !CatalogBindingSyntax.IsMqttTopicName(requestTopic) ||
            path.Kind is not (RegistryPathKind.Registry or RegistryPathKind.Group or RegistryPathKind.Resource or RegistryPathKind.Version or
                RegistryPathKind.Meta or RegistryPathKind.VersionCollection or RegistryPathKind.GroupCollection or
                RegistryPathKind.ResourceCollection))
        {
            throw Invalid("The target has no native MQTT metadata address.");
        }
        return broker.OriginalString + "/" + EncodeTopic(requestTopic) +
            (path.IsDetails ? path.ToXid() : path.EscapedPath);
    }

    private static string EncodeTopic(string topic) => topic is "." or ".." ? "!" + topic : Uri.EscapeDataString(topic);

    private static bool SameEncodedTopic(string actual, string canonical)
    {
        if (actual.Length != canonical.Length) { return false; }
        for (var index = 0; index < canonical.Length; index++)
        {
            if (actual[index] != canonical[index]) { return false; }
            if (canonical[index] == '%')
            {
                if (char.ToUpperInvariant(actual[index + 1]) != canonical[index + 1] ||
                    char.ToUpperInvariant(actual[index + 2]) != canonical[index + 2])
                {
                    return false;
                }
                index += 2;
            }
        }
        return true;
    }

    private static RegistryException Invalid(string message) => new(new("invalid_package", "", message));
}
