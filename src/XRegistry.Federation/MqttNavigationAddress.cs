// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using XRegistry.Models;

namespace XRegistry.Federation;

internal sealed record MqttNavigationAddress(Uri Broker, string RequestTopic, MqttNativeRequest Read)
{
    // Parse the raw path before System.Uri can normalize dot levels and escapes.
    internal static (Uri Broker, string Topic) DecodeTopic(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        const string prefix = "mqtts://";
        var path = value.IndexOf('/', Math.Min(value.Length, prefix.Length));
        if (value.Length > 3 * ushort.MaxValue + 16_384 || !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            value.AsSpan().ContainsAny('?', '#') || path < 0 ||
            !Uri.TryCreate(value[..path], UriKind.Absolute, out var broker) || !CatalogBindingSyntax.IsMqttTlsEndpoint(broker))
        {
            throw Invalid("Invalid MQTT navigation broker or path.");
        }
        var levels = value[(path + 1)..].Split('/');
        for (var index = 0; index < levels.Length; index++)
        {
            var encoded = levels[index];
            var level = Uri.UnescapeDataString(encoded);
            if (level is "." or ".." || level.Contains('/', StringComparison.Ordinal) ||
                !SameEncoding(encoded, Uri.EscapeDataString(level)))
            {
                throw Invalid("Invalid or noncanonical MQTT topic level.");
            }
            levels[index] = level;
        }
        var topic = string.Join('/', levels);
        if (!CatalogBindingSyntax.IsMqttTopicName(topic)) { throw Invalid("Invalid MQTT navigation topic."); }
        return (broker, topic);
    }

    internal static MqttNavigationAddress Parse(string value, string? topicBase = null)
    {
        var (broker, topic) = DecodeTopic(value);
        // Unconfigured parsing is for checking result URIs only, never for selecting a Registry to contact.
        if (topicBase is null)
        {
            var levels = topic.Split('/');
            // IDs and topic-base levels may themselves be named "read". An XID spans at most six levels.
            for (var action = Math.Max(1, levels.Length - 7); action < levels.Length; action++)
            {
                if (levels[action] != "read") { continue; }
                var service = action == levels.Length - 1 || levels[action - 1] == "document";
                var candidate = string.Join('/', levels, 0, service ? action - 1 : action);
                if (TryRead(candidate, topic) is { } read) { return new(broker, candidate, read); }
            }
            throw Invalid("An MQTT navigation URI needs a read action.");
        }
        return new(broker, topicBase, TryRead(topicBase, topic) ?? throw Invalid("The topic does not identify a read under this base."));
    }

    internal static MqttNativeRequest? TryRead(string candidate, string topic)
    {
        if (!CatalogBindingSyntax.IsMqttTopicBase(candidate) || !topic.StartsWith(candidate + "/", StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            var request = MqttNativeRequest.Decode(candidate, topic, [], new());
            return request.Operation == "read" ? request : null;
        }
        catch (RegistryException) { return null; }
    }

    internal static string Encode(Uri broker, string topicBase, MqttNativeRequest read)
    {
        ArgumentNullException.ThrowIfNull(read);
        if (read.Operation != "read" || read.Flags.ValueKind != System.Text.Json.JsonValueKind.Undefined ||
            read.Page is not null)
        {
            throw Invalid("Only an unadorned MQTT read can form a navigation address.");
        }
        return EncodeRead(broker, topicBase, read.AuthoredTarget, read.Surface, read.DocumentView);
    }

    internal static string EncodeMetadataEntity(Uri broker, string topicBase, RegistryPath entity)
    {
        if (entity.Kind is not (RegistryPathKind.Group or RegistryPathKind.Resource or RegistryPathKind.Meta or RegistryPathKind.Version))
        {
            throw Invalid("The created entity has no native MQTT metadata address.");
        }
        return EncodeMetadataRead(broker, topicBase, entity);
    }

    internal static string EncodeMetadataRead(Uri broker, string topicBase, RegistryPath path) =>
        path.Kind is RegistryPathKind.Registry or RegistryPathKind.Group or RegistryPathKind.Resource or RegistryPathKind.Version or
            RegistryPathKind.Meta or RegistryPathKind.VersionCollection or RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection
            ? EncodeRead(broker, topicBase, path.PathWithoutView, null, false)
            : throw Invalid("The target has no native MQTT metadata address.");

    internal static string EncodeRead(Uri broker, string topicBase, string target, string? surface, bool document)
    {
        if (!CatalogBindingSyntax.IsMqttTlsEndpoint(broker)) { throw Invalid("Invalid MQTT navigation broker."); }
        string topic;
        try { topic = MqttNativeRequest.Topic(topicBase, "read", target, surface, document); }
        catch (RegistryException exception) when (exception.Diagnostic.Code == "bad_request")
        {
            throw new RegistryException(new("unsupported_operation", target,
                "The required read address cannot be represented by an MQTT topic."), exception);
        }
        return broker.OriginalString + "/" + string.Join('/', topic.Split('/').Select(Uri.EscapeDataString));
    }

    private static bool SameEncoding(string actual, string canonical)
    {
        if (actual.Length != canonical.Length) { return false; }
        for (var index = 0; index < canonical.Length; index++)
        {
            if (actual[index] != canonical[index]) { return false; }
            if (canonical[index] == '%')
            {
                if (char.ToUpperInvariant(actual[index + 1]) != canonical[index + 1] ||
                    char.ToUpperInvariant(actual[index + 2]) != canonical[index + 2]) { return false; }
                index += 2;
            }
        }
        return true;
    }

    private static RegistryException Invalid(string message) => new(new("invalid_package", "", message));
}
